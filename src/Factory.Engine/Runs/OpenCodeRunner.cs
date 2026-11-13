using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Engine.Processes;

namespace Factory.Engine.Runs;

/// <summary>The only class that starts OpenCode. It runs <c>opencode run --standalone --format json</c> with one agent defined for the run.</summary>
/// <remarks>The run's config travels through <c>OPENCODE_CONFIG_CONTENT</c>: the agent <see cref="AgentName"/> with the role text, and V2 permissions that start with a deny of everything, then the translated allow rules, then the client's deny rules (the last match wins). The process starts in the worktree, because OpenCode has no folder flag. Inside the worktree OpenCode matches paths relative to it; outside it matches absolute paths and asks <c>external_directory</c> for the folder first. The run never gets <c>--auto</c>, so a call outside the rules is refused. The child gets no API key variable, so only a stored login or a free <c>opencode/*</c> model works, and its stdin is closed.</remarks>
public sealed class OpenCodeRunner : IAgentRunner
{
    /// <summary>The runner's name in <c>client.json</c> and in its tool note file name.</summary>
    public const string RunnerName = "opencode";

    /// <summary>The agent the run's config defines and the start line names.</summary>
    public const string AgentName = "factory";

    public const string ConfigVariable = "OPENCODE_CONFIG_CONTENT";

    private const string ProjectConfigOffVariable = "OPENCODE_DISABLE_PROJECT_CONFIG";
    private const string Allow = "allow";
    private const string Deny = "deny";
    private const string Everything = "*";

    /// <summary>Factory tool names without an argument, and the OpenCode action each one allows.</summary>
    private static readonly Dictionary<string, string> PlainTools = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Glob"] = "glob",
        ["Grep"] = "grep",
        ["WebFetch"] = "webfetch",
        ["WebSearch"] = "websearch",
    };

    private readonly string _openCodePath;
    private readonly string _toolNoteFile;

    /// <param name="openCodePath">The opencode executable.</param>
    /// <param name="toolNoteFile">The OpenCode tool note. Null takes <c>agents/tools-opencode.md</c> next to the program.</param>
    public OpenCodeRunner(string openCodePath = "opencode", string? toolNoteFile = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(openCodePath);
        _openCodePath = openCodePath;
        _toolNoteFile = toolNoteFile ?? RolePrompt.DefaultToolNoteFile(RunnerName);
    }

    public async Task<RunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        IReadOnlyList<string> arguments = BuildArguments(request);
        JsonArray permissions = BuildPermissions(request);
        string config;
        try
        {
            JsonObject? mcpServers = request.McpConfigFile is null ? null : TranslateMcpServers(RunRules.ResolveRunFile(File.ReadAllText(request.McpConfigFile), request), request.McpConfigFile);
            config = BuildConfig(RolePrompt.Compose(request, _toolNoteFile), permissions, mcpServers);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StartFailed($"Could not read the run files: {ex.Message}");
        }

        ProcessStartInfo startInfo = BuildStartInfo(request, arguments, config);
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(request.TimeLimit);

        ChildProcessResult child = await ChildProcess.RunAsync(startInfo, killOnClose: true, limit.Token);
        if (child.StartFailure is not null)
        {
            return StartFailed(child.StartFailure);
        }

        if (child.WasKilled)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return TimedOut(request.TimeLimit);
        }

        return OpenCodeReplyReader.Read(child.ExitCode, Encoding.UTF8.GetString(child.Stdout), Encoding.UTF8.GetString(child.Stderr));
    }

    /// <summary>Builds the OpenCode arguments for a request. Throws <see cref="ArgumentException"/> for a request OpenCode cannot run as asked.</summary>
    public static IReadOnlyList<string> BuildArguments(AgentRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Model);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.CommonPrompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorktreeFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.JobFolder);
        if (!request.Model.Contains('/', StringComparison.Ordinal))
        {
            throw new ArgumentException($"Model '{request.Model}' is refused. OpenCode needs a provider and a model, for example opencode/big-pickle.", nameof(request));
        }

        if (request.SettingsFile is not null)
        {
            throw new ArgumentException($"Settings file '{request.SettingsFile}' is refused. OpenCode cannot apply a Claude settings file, so the run would miss its hooks.", nameof(request));
        }

        return ["run", "--standalone", "--format", "json", "-m", request.Model, "--agent", AgentName, RolePrompt.BuildTaskPrompt(request)];
    }

    /// <summary>Returns the run's config text: the agent with its role text and permissions, and the role's MCP servers.</summary>
    public static string BuildConfig(string rolePrompt, JsonArray permissions, JsonObject? mcpServers = null)
    {
        ArgumentNullException.ThrowIfNull(rolePrompt);
        ArgumentNullException.ThrowIfNull(permissions);
        JsonObject config = new()
        {
            ["$schema"] = "https://opencode.ai/v2/config.json",
            ["agents"] = new JsonObject
            {
                [AgentName] = new JsonObject
                {
                    ["mode"] = "primary",
                    ["system"] = rolePrompt,
                    ["permissions"] = permissions,
                },
            },
        };
        if (mcpServers is not null)
        {
            config["mcp"] = new JsonObject { ["servers"] = mcpServers };
        }

        return config.ToJsonString();
    }

    /// <summary>Translates the role's allow rules and the client's deny rules into OpenCode V2 permissions. The list starts with a deny of everything. Throws <see cref="ArgumentException"/> for a rule OpenCode cannot enforce.</summary>
    public static JsonArray BuildPermissions(AgentRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        PathMapper paths = new(request);
        List<(string Action, string Resource, string Effect)> rules = [("*", Everything, Deny)];
        foreach (string rule in RunRules.ResolveAllowList(request))
        {
            rules.AddRange(TranslateAllow(rule, paths));
        }

        foreach (string rule in RunRules.CheckDenyRules(request, rule => FindDenyProblem(rule, paths)))
        {
            rules.AddRange(TranslateDeny(rule, paths));
        }

        JsonArray permissions = [];
        foreach ((string action, string resource, string effect) in rules.Distinct())
        {
            permissions.Add(new JsonObject { ["action"] = action, ["resource"] = resource, ["effect"] = effect });
        }

        return permissions;
    }

    /// <summary>Returns why OpenCode cannot enforce a deny rule, or null.</summary>
    public static string? FindDenyProblem(string rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        Split(rule.Trim(), out string tool, out string argument);

        return FindToolProblem(tool, argument, allowsPlainPath: true);
    }

    /// <summary>Translates a Claude MCP server file (<c>mcpServers</c>) into OpenCode V2 <c>mcp.servers</c>. Throws <see cref="ArgumentException"/> for a server OpenCode cannot run as written.</summary>
    public static JsonObject TranslateMcpServers(string claudeMcpText, string fileName)
    {
        ArgumentNullException.ThrowIfNull(claudeMcpText);
        JsonObject servers = [];
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(claudeMcpText);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"MCP file '{fileName}' is not valid JSON. {ex.Message}");
        }

        if (root?["mcpServers"] is not JsonObject source)
        {
            throw new ArgumentException($"MCP file '{fileName}' has no 'mcpServers' object.");
        }

        foreach ((string name, JsonNode? node) in source)
        {
            if (node is not JsonObject server)
            {
                throw new ArgumentException($"MCP server '{name}' in '{fileName}' is not an object.");
            }

            servers[name] = TranslateMcpServer(name, server, fileName);
        }

        return servers;
    }

    private static JsonObject TranslateMcpServer(string name, JsonObject server, string fileName)
    {
        string[] known = ["type", "command", "args", "env", "cwd", "url", "headers"];
        string? unknown = server.Select(pair => pair.Key).FirstOrDefault(key => !known.Contains(key, StringComparer.Ordinal));
        if (unknown is not null)
        {
            throw new ArgumentException($"MCP server '{name}' in '{fileName}' sets '{unknown}', which the OpenCode runner cannot translate.");
        }

        string? type = server["type"]?.GetValue<string>();
        if (server["command"] is JsonValue command && type is null or "stdio")
        {
            JsonArray commandLine = [command.GetValue<string>()];
            foreach (JsonNode? argument in server["args"] as JsonArray ?? [])
            {
                commandLine.Add(argument?.GetValue<string>());
            }

            JsonObject local = new() { ["type"] = "local", ["command"] = commandLine };
            CopyIfPresent(server, "env", local, "environment");
            CopyIfPresent(server, "cwd", local, "cwd");

            return local;
        }

        if (server["url"] is JsonValue url && type is null or "http" or "sse")
        {
            JsonObject remote = new() { ["type"] = "remote", ["url"] = url.GetValue<string>() };
            CopyIfPresent(server, "headers", remote, "headers");

            return remote;
        }

        throw new ArgumentException($"MCP server '{name}' in '{fileName}' needs a command or a url.");
    }

    private static void CopyIfPresent(JsonObject source, string sourceKey, JsonObject target, string targetKey)
    {
        if (source[sourceKey] is JsonNode value)
        {
            target[targetKey] = value.DeepClone();
        }
    }

    private static IEnumerable<(string Action, string Resource, string Effect)> TranslateAllow(string rule, PathMapper paths)
    {
        Split(rule, out string tool, out string argument);
        string? problem = FindToolProblem(tool, argument, allowsPlainPath: false);
        if (problem is not null)
        {
            throw new ArgumentException($"Allow rule '{rule}' is refused. {problem}");
        }

        switch (tool.ToUpperInvariant())
        {
            case "READ" when argument.Length == 0:
                // Claude's plain Read reads any path, also the job folder outside the worktree, and searches.
                yield return ("read", Everything, Allow);
                yield return ("glob", Everything, Allow);
                yield return ("grep", Everything, Allow);
                yield return ("external_directory", Everything, Allow);
                break;
            case "READ":
                foreach ((string action, string resource) in paths.Map("read", argument))
                {
                    yield return (action, resource, Allow);
                }

                break;
            case "WRITE" or "EDIT":
                foreach ((string action, string resource) in paths.Map("edit", argument))
                {
                    yield return (action, resource, Allow);
                }

                break;
            case "BASH":
                yield return ("shell", ToShellResource(argument), Allow);
                break;
            default:
                yield return (ToPlainAction(tool), Everything, Allow);
                break;
        }
    }

    private static IEnumerable<(string Action, string Resource, string Effect)> TranslateDeny(string rule, PathMapper paths)
    {
        Split(rule, out string tool, out string argument);
        switch (tool.ToUpperInvariant())
        {
            case "READ" or "WRITE" or "EDIT" when argument.Length > 0:
                string action = tool.Equals("READ", StringComparison.OrdinalIgnoreCase) ? "read" : "edit";
                yield return (action, paths.MapResource(argument), Deny);
                break;
            case "READ":
                yield return ("read", Everything, Deny);
                break;
            case "WRITE" or "EDIT":
                yield return ("edit", Everything, Deny);
                break;
            case "BASH":
                yield return ("shell", argument.Length == 0 ? Everything : ToShellResource(argument), Deny);
                break;
            default:
                yield return (ToPlainAction(tool), Everything, Deny);
                break;
        }
    }

    /// <summary>Returns why OpenCode cannot enforce a rule for a tool, or null.</summary>
    private static string? FindToolProblem(string tool, string argument, bool allowsPlainPath)
    {
        if (tool.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
        {
            return argument.Length == 0 ? null : "An MCP rule takes no argument.";
        }

        switch (tool.ToUpperInvariant())
        {
            case "READ" or "BASH":
                return null;
            case "WRITE" or "EDIT":
                return argument.Length == 0 && !allowsPlainPath ? "It needs a path." : null;
            case "POWERSHELL":
                return "OpenCode has one shell tool, so a PowerShell rule cannot be told apart from a Bash rule. Use Bash(command prefix).";
        }

        if (!PlainTools.ContainsKey(tool))
        {
            return $"OpenCode has no tool for '{tool}'.";
        }

        return argument.Length == 0 ? null : "OpenCode cannot limit this tool by its argument.";
    }

    private static string? FindDenyProblem(string rule, PathMapper paths)
    {
        string? problem = FindDenyProblem(rule);
        if (problem is not null)
        {
            return problem;
        }

        Split(rule.Trim(), out _, out string argument);

        return argument.StartsWith('~') ? paths.HomePathProblem : null;
    }

    /// <summary>An MCP tool <c>mcp__server__tool</c> is the OpenCode tool <c>server_tool</c>; <c>mcp__server</c> covers every tool of the server.</summary>
    private static string ToPlainAction(string tool)
    {
        if (!tool.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
        {
            return PlainTools[tool];
        }

        string[] parts = tool["mcp__".Length..].Split("__", 2);

        return parts.Length == 2 ? parts[0] + "_" + parts[1] : parts[0] + "_*";
    }

    /// <summary>Claude's <c>prefix:*</c> and a trailing <c>*</c> both mean a prefix, so each becomes <c>prefix*</c>. A command with neither stays exact, as it is for Claude.</summary>
    private static string ToShellResource(string argument)
    {
        if (argument.EndsWith(":*", StringComparison.Ordinal))
        {
            return argument[..^2] + "*";
        }

        return argument.EndsWith('*') ? argument.TrimEnd('*') + "*" : argument;
    }

    private static void Split(string rule, out string tool, out string argument)
    {
        int open = rule.IndexOf('(');
        tool = open < 0 ? rule : rule[..open];
        argument = open < 0 ? string.Empty : rule[(open + 1)..rule.LastIndexOf(')')].Trim();
    }

    private ProcessStartInfo BuildStartInfo(AgentRunRequest request, IReadOnlyList<string> arguments, string config)
    {
        ProcessStartInfo startInfo = new(_openCodePath) { WorkingDirectory = request.WorktreeFolder };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        List<string> removed = startInfo.Environment.Keys.Where(RunRules.IsRemovedVariable).ToList();
        foreach (string name in removed)
        {
            startInfo.Environment.Remove(name);
        }

        startInfo.Environment[ConfigVariable] = config;
        startInfo.Environment[ProjectConfigOffVariable] = "1";

        return startInfo;
    }

    private static RunResult StartFailed(string message)
    {
        return new RunResult { Outcome = RunOutcome.Failed, ExitCode = -1, Message = message };
    }

    private static RunResult TimedOut(TimeSpan limit)
    {
        return new RunResult
        {
            Outcome = RunOutcome.Failed,
            ExitCode = -1,
            Message = $"The run passed its time limit of {limit.TotalMinutes:0.##} minutes and was ended with its child processes.",
        };
    }

    /// <summary>Maps a rule path to OpenCode resources. A relative path starts at the client folder, like for Claude. A path in the worktree becomes relative to it, because OpenCode matches it so; a path outside stays absolute and needs <c>external_directory</c> for its folder.</summary>
    private sealed class PathMapper(AgentRunRequest request)
    {
        private readonly string _worktree = RunRules.ToForwardSlashes(request.WorktreeFolder);
        private readonly string _clientRoot = RunRules.ToForwardSlashes(request.ClientRoot);

        public string HomePathProblem => "OpenCode matches paths outside the worktree as full paths. Write the full path instead of '~'.";

        public IEnumerable<(string Action, string Resource)> Map(string action, string path)
        {
            string absolute = ToAbsolute(path);
            string? relative = ToWorktreeRelative(absolute);
            if (relative is not null)
            {
                return [(action, relative)];
            }

            return [("external_directory", ToFolderGlob(absolute)), (action, absolute)];
        }

        public string MapResource(string path)
        {
            string absolute = ToAbsolute(path);

            return ToWorktreeRelative(absolute) ?? absolute;
        }

        private string ToAbsolute(string path)
        {
            string forward = path.Replace('\\', '/');
            if (forward.StartsWith('~'))
            {
                throw new ArgumentException($"Path '{path}' is refused. {HomePathProblem}");
            }

            bool isAbsolute = forward.StartsWith('/') || (forward.Length >= 2 && char.IsAsciiLetter(forward[0]) && forward[1] == ':');

            return isAbsolute ? forward : _clientRoot + "/" + (forward.StartsWith("./", StringComparison.Ordinal) ? forward[2..] : forward);
        }

        private string? ToWorktreeRelative(string absolute)
        {
            if (absolute.Equals(_worktree, StringComparison.OrdinalIgnoreCase))
            {
                return ".";
            }

            return absolute.StartsWith(_worktree + "/", StringComparison.OrdinalIgnoreCase) ? absolute[(_worktree.Length + 1)..] : null;
        }

        /// <summary>OpenCode asks <c>external_directory</c> for <c>&lt;file's folder&gt;/*</c>, so the rule names the deepest folder before any wildcard.</summary>
        private static string ToFolderGlob(string absolute)
        {
            int wildcard = absolute.IndexOfAny(['*', '?']);
            string fixedPart = wildcard < 0 ? absolute : absolute[..wildcard];
            int lastSlash = fixedPart.LastIndexOf('/');

            return (lastSlash < 0 ? fixedPart : fixedPart[..lastSlash]) + "/*";
        }
    }
}
