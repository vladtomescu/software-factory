using System.IO.Enumeration;
using System.Text;

namespace Factory.Engine.Runs;

/// <summary>The permission rules of one agy run, in agy's rule text: <c>read_file(path)</c>, <c>write_file(path)</c>, <c>command(regex:pattern)</c> and <c>mcp(server/tool)</c>.</summary>
public sealed record AntigravityPermissions(IReadOnlyList<string> Allow, IReadOnlyList<string> Deny);

/// <summary>Turns the factory's rules into agy permission rules. It starts no process and reads the file system only to expand folder wildcards.</summary>
/// <remarks>
/// A path rule names a file, or a folder tree with a trailing <c>/**</c>, because agy path rules know only files and whole folder trees. A relative path starts at the client root. A <c>*</c> or <c>?</c> in a folder segment of an allow rule expands against the folders that exist at run start, one rule per match. A deny path takes no such wildcard, because a folder made during the run would escape it.
/// agy anchors a <c>command(regex:...)</c> rule to the whole command line but does not split chained commands, so a <c>*</c> in a <c>Bash</c> allow rule becomes <see cref="SafeArguments"/> and never <c>.*</c>. In a deny rule a <c>*</c> becomes <c>.*</c>, so the deny covers every argument. Plain <c>Read</c> also allows three read-only commands with <see cref="FileArguments"/>, where <c>Select-String</c> takes <see cref="SearchArguments"/>, and none of them when a deny rule names a read path.
/// Every run also denies writes to its start folder. A rule agy cannot enforce throws <see cref="ArgumentException"/> with a message that names the rule.
/// </remarks>
public static class AntigravityRules
{
    /// <summary>Arguments without chain, pipe, redirect, substitution or line break characters, so an allowed prefix cannot carry a second command.</summary>
    private const string SafeArguments = @"[^;&|<>`$(){}\r\n]*";

    /// <summary>Any arguments, so a denied prefix covers every form of the command.</summary>
    private const string AnyArguments = ".*";

    /// <summary>ASCII punctuation that cannot quote, chain, substitute, splat, stop parsing or name a provider. The <c>-</c> stays last, so it reads as itself in a class.</summary>
    private const string FileNamePunctuation = @"._+,=~!#*?\[\]-";

    /// <summary>A character of a file argument without quotes.</summary>
    private const string FileNameCharacter = $"[A-Za-z0-9{FileNamePunctuation}]";

    /// <summary>A character of a file argument inside one pair of quotes, where a space joins the argument instead of ending it.</summary>
    private const string QuotedFileNameCharacter = $"[A-Za-z0-9 {FileNamePunctuation}]";

    /// <summary>Space-separated file arguments for the read-only commands of plain <c>Read</c>. They stay inside <see cref="SafeArguments"/>, so they carry no second command either.</summary>
    private static readonly string FileArguments = ToFileArguments();

    /// <summary>The text of a search pattern inside single quotes: no quote of any kind, no backtick and no line break. PowerShell expands nothing inside single quotes, so the text stays one literal argument.</summary>
    private const string PatternText = "[^'\"‘-‟`\\r\\n]*";

    /// <summary>The arguments of <c>Select-String</c>: file arguments, or <c>-Pattern</c> with its text in single quotes as the first argument and file arguments after it. The free text stands only there, so <c>--</c> cannot turn it into a path.</summary>
    private static readonly string SearchArguments = $"(-Pattern '{PatternText}'( {FileArguments})?|{FileArguments})";

    private const string Re2Metacharacters = @"\.+*?()|[]{}^$";
    private const string FolderTree = "/**";
    private const string PrefixMarker = ":*";
    private const string McpPrefix = "mcp__";
    private const string ReadAction = "read_file";
    private const string WriteAction = "write_file";
    private const string SearchCommand = "Select-String";

    /// <summary>The read-only commands plain <c>Read</c> allows, because the agent has no list or search tool.</summary>
    private static readonly string[] ReadCommands = ["Get-ChildItem", "Get-Content", SearchCommand];

    /// <summary>Factory tools agy cannot enforce a rule for, and why.</summary>
    private static readonly Dictionary<string, string> RefusedTools = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PowerShell"] = "agy runs every command in PowerShell 7 through one tool. Write the command as a Bash rule.",
        ["Glob"] = "agy has no file search tool. Plain Read allows Get-ChildItem and Select-String.",
        ["Grep"] = "agy has no file search tool. Plain Read allows Get-ChildItem and Select-String.",
        ["WebFetch"] = "The Antigravity runner gives a run no web access.",
        ["WebSearch"] = "The Antigravity runner gives a run no web access.",
        ["Skill"] = "The Antigravity runner loads no skills.",
    };

    /// <summary>Translates the role's allow rules and the client's deny rules into agy rules, and adds a deny of writes to the start folder. Throws <see cref="ArgumentException"/> for a rule that <see cref="AllowListGuard"/> refuses or that agy cannot enforce.</summary>
    /// <param name="request">The run, with real paths (see <see cref="CodexRunner.ToRealPaths"/>).</param>
    /// <param name="startFolder">The folder agy starts in, as a real path.</param>
    /// <param name="driveTarget">Returns the device target of a drive such as <c>W:</c>. Null asks Windows.</param>
    public static AntigravityPermissions Build(AgentRunRequest request, string startFolder, Func<string, string?>? driveTarget = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(startFolder);
        string clientRoot = RunRules.ToForwardSlashes(request.ClientRoot);
        IReadOnlyList<string> allowRules = RunRules.ResolveAllowList(request);
        IReadOnlyList<string> denyRules = RunRules.CheckDenyRules(request, FindDenyProblem);
        bool deniesAReadPath = denyRules.Any(IsReadPathRule);
        List<string> allow = [];
        foreach (string rule in allowRules)
        {
            allow.AddRange(TranslateAllow(rule, clientRoot, deniesAReadPath, driveTarget));
        }

        List<string> deny = [$"{WriteAction}({RunRules.ToForwardSlashes(startFolder)})"];
        foreach (string rule in denyRules)
        {
            deny.AddRange(TranslateDeny(rule, clientRoot, driveTarget));
        }

        return new AntigravityPermissions([.. allow.Distinct(StringComparer.Ordinal)], [.. deny.Distinct(StringComparer.Ordinal)]);
    }

    /// <summary>Returns why agy cannot enforce a deny rule, or null. It checks the rule's shape only, so it works at load on the rule text of the client config. A malformed rule gets the problem text of <see cref="AllowListGuard.FindDenyProblem"/>.</summary>
    public static string? FindDenyProblem(string rule)
    {
        string? shapeProblem = AllowListGuard.FindDenyProblem(rule);
        if (shapeProblem is not null)
        {
            return shapeProblem;
        }

        Split(rule.Trim(), out string tool, out string argument);
        if (tool.StartsWith(McpPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return FindMcpProblem(tool, argument);
        }

        return tool.ToUpperInvariant() switch
        {
            "READ" or "WRITE" or "EDIT" when argument.Length == 0 => null,
            "READ" or "WRITE" or "EDIT" => FindDenyPathProblem(argument.Replace('\\', '/')),
            "BASH" => null,
            _ => DescribeToolProblem(tool),
        };
    }

    /// <summary>Returns why agy cannot enforce an allow rule, or null. It checks the rule's shape only, so it works at load on the rule text of the client config. A malformed rule gets the problem text of <see cref="AllowListGuard.FindProblem(string)"/>.</summary>
    public static string? FindAllowProblem(string rule)
    {
        string? shapeProblem = AllowListGuard.FindProblem(rule);
        if (shapeProblem is not null)
        {
            return shapeProblem;
        }

        Split(rule.Trim(), out string tool, out string argument);
        if (tool.StartsWith(McpPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return FindMcpProblem(tool, argument);
        }

        return tool.ToUpperInvariant() switch
        {
            "READ" when argument.Length == 0 => null,
            "READ" or "WRITE" or "EDIT" => FindAllowPathProblem(argument.Replace('\\', '/')),
            "BASH" => null,
            _ => DescribeToolProblem(tool),
        };
    }

    /// <summary>Plain <c>Read</c> also allows the read-only commands with <see cref="FileArguments"/>, unless a deny rule names a read path: agy cannot tie a command to a path.</summary>
    private static IEnumerable<string> TranslateAllow(string rule, string clientRoot, bool deniesAReadPath, Func<string, string?>? driveTarget)
    {
        Split(rule, out string tool, out string argument);
        if (tool.StartsWith(McpPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string? problem = FindMcpProblem(tool, argument);

            return problem is null ? [ToMcpRule(tool)] : throw Refused(rule, problem);
        }

        return tool.ToUpperInvariant() switch
        {
            "READ" when argument.Length == 0 && deniesAReadPath => [$"{ReadAction}(*)"],
            "READ" when argument.Length == 0 => [$"{ReadAction}(*)", .. ReadCommands.Select(command => ToCommandRule(command + PrefixMarker, command == SearchCommand ? SearchArguments : FileArguments))],
            "READ" => ToPathRules(ReadAction, rule, argument, clientRoot, driveTarget),
            "WRITE" or "EDIT" => ToPathRules(WriteAction, rule, argument, clientRoot, driveTarget),
            "BASH" => [ToCommandRule(argument, SafeArguments)],
            _ => throw Refused(rule, DescribeToolProblem(tool)),
        };
    }

    /// <summary>Translates a deny rule that <see cref="FindDenyProblem"/> accepted. Plain <c>Read</c> also denies the read-only commands that plain <c>Read</c> allows.</summary>
    private static IEnumerable<string> TranslateDeny(string rule, string clientRoot, Func<string, string?>? driveTarget)
    {
        Split(rule, out string tool, out string argument);
        if (tool.StartsWith(McpPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return [ToMcpRule(tool)];
        }

        return tool.ToUpperInvariant() switch
        {
            "READ" when argument.Length == 0 => [$"{ReadAction}(*)", .. ToReadCommandRules(AnyArguments)],
            "WRITE" or "EDIT" when argument.Length == 0 => [$"{WriteAction}(*)"],
            "READ" => [$"{ReadAction}({ToRuleTarget(ToRealPath(argument, clientRoot, driveTarget))})"],
            "WRITE" or "EDIT" => [$"{WriteAction}({ToRuleTarget(ToRealPath(argument, clientRoot, driveTarget))})"],
            "BASH" when argument.Length == 0 => ["command(*)"],
            "BASH" => [ToCommandRule(argument, AnyArguments)],
            _ => throw new ArgumentException($"Deny rule '{rule}' is refused. {DescribeToolProblem(tool)}"),
        };
    }

    private static IEnumerable<string> ToPathRules(string action, string rule, string argument, string clientRoot, Func<string, string?>? driveTarget)
    {
        string? problem = FindAllowPathProblem(argument.Replace('\\', '/'));
        if (problem is not null)
        {
            throw Refused(rule, problem);
        }

        return ExpandFolders(ToRealPath(argument, clientRoot, driveTarget), rule).Select(match => $"{action}({ToRuleTarget(match)})");
    }

    /// <summary>Returns the real path of a rule path: absolute, in forward slashes, without its trailing <c>/**</c> and without <c>.</c> segments.</summary>
    private static string ToRealPath(string argument, string clientRoot, Func<string, string?>? driveTarget)
    {
        string path = argument.Replace('\\', '/');
        string target = path.EndsWith(FolderTree, StringComparison.Ordinal) ? path[..^FolderTree.Length] : path;
        string absolute = IsAbsolute(path) ? target : clientRoot + "/" + target;

        return DropCurrentFolderSegments(RunRules.ToForwardSlashes(CodexRunner.ToRealPath(absolute, driveTarget)));
    }

    /// <summary>Returns why agy cannot enforce an allow rule for this path, or null.</summary>
    private static string? FindAllowPathProblem(string path)
    {
        string? problem = FindPathProblem(path);
        if (problem is not null)
        {
            return problem;
        }

        if (path.EndsWith("/*", StringComparison.Ordinal))
        {
            return "agy path rules know files and whole folder trees. Use '/**' for a folder tree.";
        }

        string[] segments = path.Split('/');
        bool isTree = path.EndsWith(FolderTree, StringComparison.Ordinal);
        if (!isTree && HasWildcard(segments[^1]))
        {
            return "agy path rules cannot match a wildcard in a file name. Name each file.";
        }

        return segments[..^1].Any(segment => segment.Contains("**", StringComparison.Ordinal))
            ? "agy path rules cannot match '**' inside a path. Use it only as the last segment."
            : null;
    }

    /// <summary>Returns why agy cannot enforce a deny rule for this path, or null. A wildcard would expand against the folders at run start, and a folder made later would escape the deny.</summary>
    private static string? FindDenyPathProblem(string path)
    {
        string? problem = FindPathProblem(path);
        if (problem is not null)
        {
            return problem;
        }

        string target = path.EndsWith(FolderTree, StringComparison.Ordinal) ? path[..^FolderTree.Length] : path;

        return HasWildcard(target)
            ? "A deny path takes a trailing '/**' and no other wildcard. A folder made during the run would escape a wildcard."
            : null;
    }

    /// <summary>Returns why agy cannot match this path in any rule, or null.</summary>
    private static string? FindPathProblem(string path)
    {
        if (path.Length == 0)
        {
            return "It needs a path.";
        }

        if (path.StartsWith('~'))
        {
            return "agy does not expand '~'. Write the full path.";
        }

        bool startsWithDrive = path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';
        if (startsWithDrive && !path[2..].StartsWith('/'))
        {
            return "A drive letter needs a '/' after the colon. agy cannot match a path from a drive's current folder.";
        }

        if (path.IndexOf(':', startsWithDrive ? 2 : 0) >= 0)
        {
            return "A colon stands only after a drive letter. agy cannot match a file stream or a provider path.";
        }

        if (path.StartsWith("//", StringComparison.Ordinal))
        {
            return "A path that starts with '//' is a network path. agy rules cannot match it.";
        }

        return path.Split('/').Contains("..") ? "Its path climbs out of a folder with '..'." : null;
    }

    /// <summary>Returns the path once for each folder that matches its wildcard segments now. A path without a wildcard comes back as it is; a wildcard that matches no folder gives nothing.</summary>
    private static IEnumerable<string> ExpandFolders(string path, string rule)
    {
        string[] segments = path.Split('/');
        int wildcard = Array.FindIndex(segments, HasWildcard);
        if (wildcard < 0)
        {
            return [path];
        }

        string parent = string.Join('/', segments[..wildcard]);
        string pattern = segments[wildcard];
        string rest = string.Join('/', segments[(wildcard + 1)..]);
        string searchFolder = ToRuleTarget(parent);
        if (!Directory.Exists(searchFolder))
        {
            return [];
        }

        return ListFolderNames(searchFolder, rule)
            .Where(name => FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true))
            .Order(StringComparer.Ordinal)
            .SelectMany(name => ExpandFolders(rest.Length == 0 ? $"{parent}/{name}" : $"{parent}/{name}/{rest}", rule));
    }

    /// <summary>Lists the folder names at once, so a folder the engine cannot list refuses the rule instead of failing later.</summary>
    private static string[] ListFolderNames(string folder, string rule)
    {
        try
        {
            return [.. Directory.EnumerateDirectories(folder).Select(path => Path.GetFileName(path))];
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            throw Refused(rule, $"Its folder wildcard cannot list '{folder}'. {exception.Message}");
        }
    }

    /// <summary>An argument is bare, or wraps its path in one pair of the same ASCII quote with no quote inside. So PowerShell cannot join quoted pieces into a network path such as <c>/"/host/x"</c>.</summary>
    private static string ToFileArguments()
    {
        string barePath = ToFilePath(FileNameCharacter);
        string quotedPath = ToFilePath(QuotedFileNameCharacter);
        string fileArgument = $"({barePath}|'{quotedPath}'|\"{quotedPath}\")";

        return $"{fileArgument}( {fileArgument})*";
    }

    /// <summary>A path that can name a file only: a colon stands only after a single drive letter at its start and before a slash, and no <c>//</c> stands anywhere. So no provider path such as <c>Env:</c> or <c>HKLM:/x</c> and no network path matches.</summary>
    private static string ToFilePath(string character)
    {
        string relativePath = $"({character}+(/{character}+)*/?)?";

        return $"([A-Za-z]:/{relativePath}|/?{relativePath})";
    }

    private static IEnumerable<string> ToReadCommandRules(string wildcard)
    {
        return ReadCommands.Select(command => ToCommandRule(command + PrefixMarker, wildcard));
    }

    /// <summary>Claude's trailing <c>:*</c> becomes an optional group of one space and <paramref name="wildcard"/>; every other <c>*</c> becomes <paramref name="wildcard"/>. The rest is literal text.</summary>
    private static string ToCommandRule(string command, string wildcard)
    {
        bool takesArguments = command.EndsWith(PrefixMarker, StringComparison.Ordinal);
        string literal = takesArguments ? command[..^PrefixMarker.Length] : command;
        StringBuilder pattern = new(string.Join(wildcard, literal.Split('*').Select(EscapeRe2)));
        if (takesArguments)
        {
            pattern.Append("( ").Append(wildcard).Append(")?");
        }

        return $"command(regex:{pattern})";
    }

    /// <summary>Returns text that RE2 matches literally.</summary>
    private static string EscapeRe2(string literal)
    {
        StringBuilder escaped = new(literal.Length);
        foreach (char character in literal)
        {
            if (Re2Metacharacters.Contains(character))
            {
                escaped.Append('\\');
            }

            escaped.Append(character);
        }

        return escaped.ToString();
    }

    /// <summary>Returns why agy cannot enforce a rule for this MCP tool, or null.</summary>
    private static string? FindMcpProblem(string tool, string argument)
    {
        if (argument.Length > 0)
        {
            return "agy cannot limit an MCP tool by its arguments.";
        }

        string[] parts = tool[McpPrefix.Length..].Split("__", 2);

        return parts[0].Length == 0 || (parts.Length == 2 && parts[1].Length == 0)
            ? "It must name a server, and a tool when it has a second '__'."
            : null;
    }

    /// <summary>An MCP tool <c>mcp__server__tool</c> is <c>mcp(server/tool)</c>; <c>mcp__server</c> covers every tool of the server.</summary>
    private static string ToMcpRule(string tool)
    {
        string[] parts = tool[McpPrefix.Length..].Split("__", 2);

        return parts.Length == 2 ? $"mcp({parts[0]}/{parts[1]})" : $"mcp({parts[0]}/*)";
    }

    /// <summary>Returns why agy cannot enforce any rule for a tool other than <c>Read</c>, <c>Write</c>, <c>Edit</c>, <c>Bash</c> or an MCP tool.</summary>
    private static string DescribeToolProblem(string tool)
    {
        return RefusedTools.TryGetValue(tool, out string? reason) ? $"agy cannot enforce a '{tool}' rule. {reason}" : $"agy has no tool for '{tool}'.";
    }

    private static string DropCurrentFolderSegments(string path)
    {
        string[] segments = path.Split('/');

        return string.Join('/', segments.Where((segment, index) => index == 0 || segment is not "." and not ""));
    }

    /// <summary>A drive or the root keeps its slash, so it does not read as the drive's current folder.</summary>
    private static string ToRuleTarget(string path)
    {
        return path.Length == 0 || path.EndsWith(':') ? path + "/" : path;
    }

    private static bool IsAbsolute(string path)
    {
        return path.StartsWith('/') || (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':');
    }

    private static bool IsReadPathRule(string rule)
    {
        Split(rule, out string tool, out string argument);

        return tool.Equals("Read", StringComparison.OrdinalIgnoreCase) && argument.Length > 0;
    }

    private static bool HasWildcard(string segment)
    {
        return segment.Contains('*') || segment.Contains('?');
    }

    private static void Split(string rule, out string tool, out string argument)
    {
        int open = rule.IndexOf('(');
        tool = open < 0 ? rule : rule[..open];
        argument = open < 0 ? string.Empty : rule[(open + 1)..rule.LastIndexOf(')')].Trim();
    }

    private static ArgumentException Refused(string rule, string problem)
    {
        return new ArgumentException($"Allow rule '{rule}' is refused. {problem}");
    }
}
