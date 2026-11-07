using System.Text;
using System.Text.RegularExpressions;

namespace Factory.Engine.Runs;

/// <summary>Refuses allow rules that would give an unattended run too much, and deny rules that would block nothing. The client config checks them at load and the runner checks them again before each start.</summary>
public static class AllowListGuard
{
    private const string JobFileName = "job.json";
    private const string JobFileTempName = "job.json.tmp";

    /// <summary>Returns why a rule from the client config is refused, or null when it is accepted.</summary>
    public static string? FindProblem(string rule)
    {
        return FindProblem(rule, ClaudeRunner.JobFolderPlaceholder, null);
    }

    /// <summary>Returns why a rule is refused, or null when it is accepted.</summary>
    /// <param name="rule">The rule, with or without its placeholders replaced.</param>
    /// <param name="jobFolder">The job folder with forward slashes, or its placeholder.</param>
    /// <param name="startFolder">The folder a relative path starts from, with forward slashes, when it is known.</param>
    public static string? FindProblem(string rule, string jobFolder, string? startFolder)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (!TryParse(rule.Trim(), out string tool, out string argument))
        {
            return "It must be one tool name, with at most one argument in brackets.";
        }

        return tool.ToUpperInvariant() switch
        {
            "BASH" => argument.Length == 0 || argument[0] is '*' or '?' or ':' ? "It would allow every shell command. Start it with the command it allows." : null,
            "POWERSHELL" => argument.Length == 0 || argument.Contains('*') ? "It would allow every PowerShell command or match none. Use one exact command." : null,
            "WRITE" or "EDIT" => FindPathProblem(argument, jobFolder, startFolder),
            _ => null,
        };
    }

    /// <summary>Returns why a deny rule is refused, or null when it is accepted. A deny rule may name any tool or path, because it only takes access away. The check refuses a rule that would silently block nothing.</summary>
    public static string? FindDenyProblem(string rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        string trimmed = rule.Trim();
        if (!TryParse(trimmed, out string tool, out _))
        {
            return "It must be one tool name, with at most one argument in brackets.";
        }

        if (trimmed.Contains(ClaudeRunner.WorktreePlaceholder, StringComparison.Ordinal) || trimmed.Contains(ClaudeRunner.JobFolderPlaceholder, StringComparison.Ordinal))
        {
            return "Deny rules are the same for every job, so a placeholder would stay as plain text and match nothing.";
        }

        bool isWritePathRule = tool.Equals("Write", StringComparison.OrdinalIgnoreCase) && trimmed.Contains('(');

        return isWritePathRule ? "Claude did not match a Write rule with a path when measured. Use Edit(path)." : null;
    }

    private static bool TryParse(string rule, out string tool, out string argument)
    {
        int open = rule.IndexOf('(');
        tool = open < 0 ? rule : rule[..open];
        argument = string.Empty;
        if (tool.Length == 0 || !tool.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-'))
        {
            return false;
        }

        if (open < 0)
        {
            return true;
        }

        int depth = 0;
        for (int index = open; index < rule.Length; index++)
        {
            depth += rule[index] switch
            {
                '(' => 1,
                ')' => -1,
                _ => 0,
            };
            if (depth == 0)
            {
                argument = rule[(open + 1)..index].Trim();

                return index == rule.Length - 1;
            }
        }

        return false;
    }

    private static string? FindPathProblem(string argument, string jobFolder, string? startFolder)
    {
        string path = argument.Replace('\\', '/');
        string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Contains(".."))
        {
            return "Its path climbs out of a folder with '..'.";
        }

        string? firstNamed = segments.FirstOrDefault(segment => segment is not "." and not "~" && !IsDriveRoot(segment));
        if (firstNamed is null || HasWildcard(firstNamed))
        {
            return "It must name a path before any wildcard.";
        }

        bool isRelative = startFolder is not null && path[0] is not '/' and not '~' && !IsDriveRoot(segments[0]);
        Regex glob = BuildGlob((isRelative ? startFolder + "/" + path : path).TrimEnd('/'));
        bool reachesJobFile = glob.IsMatch(jobFolder) || glob.IsMatch(jobFolder + "/" + JobFileName) || glob.IsMatch(jobFolder + "/" + JobFileTempName);

        return reachesJobFile ? $"It reaches {JobFileName}. Name the role's own output files instead." : null;
    }

    private static bool IsDriveRoot(string segment)
    {
        return segment.Length == 2 && char.IsAsciiLetter(segment[0]) && segment[1] == ':';
    }

    private static bool HasWildcard(string segment)
    {
        return segment.Contains('*') || segment.Contains('?');
    }

    private static Regex BuildGlob(string pattern)
    {
        StringBuilder regex = new("^");
        for (int index = 0; index < pattern.Length; index++)
        {
            if (string.CompareOrdinal(pattern, index, "**/", 0, 3) == 0)
            {
                regex.Append("(?:.*/)?");
                index += 2;
            }
            else if (string.CompareOrdinal(pattern, index, "**", 0, 2) == 0)
            {
                regex.Append(".*");
                index++;
            }
            else
            {
                regex.Append(pattern[index] switch
                {
                    '*' => "[^/]*",
                    '?' => "[^/]",
                    char literal => Regex.Escape(literal.ToString()),
                });
            }
        }

        return new Regex(regex.Append('$').ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
