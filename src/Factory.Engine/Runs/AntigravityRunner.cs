using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Engine.Processes;

namespace Factory.Engine.Runs;

/// <summary>The only class that starts the Antigravity CLI (<c>agy</c>). It runs one custom agent in a start folder of the engine's own, with the run's rules in a session settings file.</summary>
/// <remarks>
/// The start folder holds the agent file <c>.agents/agents/factory.md</c>, whose body is the role text, and the settings file of the run. The agent loads no customization of the user or of any folder, so no personal rules file and no hook shapes the run.
/// The settings file sets the <c>default</c> mode, the <c>request-review</c> tool permission and the run's own rules, which replace the user's saved rules for that run. The run never gets a flag or a setting that approves calls outside its rules.
/// Before the run, the <c>/permissions</c> check shows the rules in force per scope. An allow rule of another scope, or a rule of the run that agy does not show, refuses the start. The check may start no process, because a signed-out agy opens a sign-in page in the browser for each start. The child gets no provider key and no agy or Google variable.
/// A role MCP file goes into the start folder as agy's <c>.agents/mcp_config.json</c>. agy then also loads the user's global MCP servers, so a global server refuses the start. The runner deletes the start folder when the run ends.
/// </remarks>
public sealed class AntigravityRunner : IAgentRunner
{
    /// <summary>The runner's name in <c>client.json</c> and in its tool note file name.</summary>
    public const string RunnerName = "antigravity";

    /// <summary>The custom agent the agent file defines and the start line names.</summary>
    public const string AgentName = "factory";

    private const string GlobalScope = "global";
    private const string AllowKey = "allow";
    private const string DenyKey = "deny";
    private const int MaxReplyLengthInMessage = 500;
    private const string StartFolderPrefix = "factory-agy-";
    private const string SettingsFileName = "settings.json";
    private const string ConfigFolderName = ".agents";
    private const string AgentsFolderName = "agents";
    private const string McpFileName = "mcp_config.json";
    private const string McpServersKey = "mcpServers";
    private const int DeleteTries = 5;

    private static readonly TimeSpan DeleteRetryDelay = TimeSpan.FromMilliseconds(200);

    private static readonly string[] RemovedVariablePrefixes = ["AGY", "ANTIGRAVITY", "GOOGLE_GEMINI", "GOOGLE_CLOUD"];
    private static readonly string[] AgentTools = ["read_file", "write_file", "edit_file", "run_command"];
    private static readonly string[] McpServerKeys = ["type", "command", "args", "env", "cwd", "url", "headers"];
    private static readonly string[] CopiedMcpServerKeys = ["command", "args", "env", "cwd", "headers"];

    private readonly string _agyPath;
    private readonly string _toolNoteFile;
    private readonly string _startRoot;
    private readonly string _globalMcpFile;
    private readonly TextWriter _log;

    /// <param name="agyPath">The agy executable. A bare name is looked up on PATH.</param>
    /// <param name="toolNoteFile">The Antigravity tool note. Null takes <c>agents/tools-antigravity.md</c> next to the program.</param>
    /// <param name="startRoot">The folder that holds the start folder of each run. Null takes the system temp folder.</param>
    /// <param name="globalMcpFile">The user's global MCP server file of agy. Null takes <c>~/.gemini/config/mcp_config.json</c>.</param>
    /// <param name="log">Takes the report of a start folder the runner could not delete. Null takes standard error.</param>
    public AntigravityRunner(string agyPath, string? toolNoteFile = null, string? startRoot = null, string? globalMcpFile = null, TextWriter? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agyPath);
        _agyPath = agyPath;
        _toolNoteFile = toolNoteFile ?? RolePrompt.DefaultToolNoteFile(RunnerName);
        _startRoot = startRoot ?? Path.GetTempPath();
        _globalMcpFile = globalMcpFile ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "config", McpFileName);
        _log = log ?? Console.Error;
    }

    public async Task<RunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        AgentRunRequest real = CodexRunner.ToRealPaths(request);
        if (real.SettingsFile is not null)
        {
            throw new ArgumentException($"The role's settings file {real.SettingsFile} is refused. agy cannot apply a Claude settings file.", nameof(request));
        }

        string roleText;
        try
        {
            (roleText, string? rulesError) = await RolePrompt.AppendProjectRulesAsync(RolePrompt.Compose(real, _toolNoteFile), real.WorktreeFolder, real.TargetBranch, cancellationToken);
            if (rulesError is not null)
            {
                return StartFailed(rulesError);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StartFailed($"Could not read the role text: {ex.Message}");
        }

        string startFolder = CodexRunner.ToRealPath(Path.GetFullPath(Path.Combine(_startRoot, StartFolderPrefix + Guid.NewGuid().ToString("N"))));
        string settingsFile = Path.Combine(startFolder, SettingsFileName);
        try
        {
            AntigravityPermissions permissions;
            try
            {
                permissions = WriteRunFiles(real, roleText, startFolder, settingsFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return StartFailed($"Could not write the run files to {startFolder}: {ex.Message}");
            }

            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(request.TimeLimit);

            ChildProcessResult check = await ChildProcess.RunAsync(BuildStartInfo(BuildCheckArguments(settingsFile), startFolder), killOnClose: true, limit.Token, mayStartProcesses: false);
            RunResult? refusal = ReadEnd(check, request.TimeLimit, cancellationToken) ?? ReadCheck(check, permissions);
            if (refusal is not null)
            {
                return refusal;
            }

            ChildProcessResult child = await ChildProcess.RunAsync(BuildStartInfo(BuildArguments(real, settingsFile), startFolder), killOnClose: true, limit.Token);

            return ReadEnd(child, request.TimeLimit, cancellationToken) ?? AntigravityReplyReader.Read(child.ExitCode, Encoding.UTF8.GetString(child.Stdout), Encoding.UTF8.GetString(child.Stderr));
        }
        finally
        {
            await DeleteStartFolderAsync(startFolder, _log);
        }
    }

    /// <summary>Returns why agy cannot enforce a deny rule, or null. It checks the rule's shape only, so it works at load on the rule text of the client config.</summary>
    public static string? FindDenyProblem(string rule)
    {
        return AntigravityRules.FindDenyProblem(rule);
    }

    /// <summary>Builds the agy arguments of a run: stream output, the model as written, the custom agent, the run's settings file, no slash commands and the task prompt.</summary>
    public static IReadOnlyList<string> BuildArguments(AgentRunRequest request, string settingsFile)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Model);
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsFile);

        return ["--output-format", "stream-json", "--model", request.Model, "--agent", AgentName, "--settings", settingsFile, "--disable-slash-commands", "-p", RolePrompt.BuildTaskPrompt(request)];
    }

    /// <summary>Builds the agy arguments of the check before a run: the <c>/permissions</c> command with the run's settings file. It uses no tokens.</summary>
    public static IReadOnlyList<string> BuildCheckArguments(string settingsFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsFile);

        return ["-p", "/permissions", "--output-format", "json", "--settings", settingsFile];
    }

    /// <summary>Returns the settings file text of a run: the <c>default</c> mode, the <c>request-review</c> tool permission and the run's allow and deny rules.</summary>
    public static string BuildSettings(AntigravityPermissions permissions)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        JsonObject settings = new()
        {
            ["agentMode"] = string.Empty,
            ["toolPermission"] = "request-review",
            ["permissions"] = new JsonObject
            {
                [AllowKey] = new JsonArray([.. permissions.Allow.Select(rule => JsonValue.Create(rule))]),
                [DenyKey] = new JsonArray([.. permissions.Deny.Select(rule => JsonValue.Create(rule))]),
            },
        };

        return settings.ToJsonString();
    }

    /// <summary>Returns the custom agent file of a run. It loads no customization, lists the file and command tools, and loads the start folder's MCP servers only when <paramref name="inheritMcp"/> is true. Its body is the role text.</summary>
    public static string BuildAgentFile(string roleText, bool inheritMcp)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roleText);
        StringBuilder file = new();
        file.Append("---\n")
            .Append("name: ").Append(AgentName).Append('\n')
            .Append("description: The factory role of this run.\n")
            .Append("mainAgent: true\n")
            .Append("subagent: false\n")
            .Append("inheritMcp: ").Append(inheritMcp ? "true" : "false").Append('\n')
            .Append("inheritCustomizations: false\n")
            .Append("tools:\n");
        foreach (string tool in AgentTools)
        {
            file.Append("  - ").Append(tool).Append('\n');
        }

        return file.Append("---\n\n").Append(roleText).ToString();
    }

    /// <summary>Translates a Claude MCP server file (<c>mcpServers</c>) into the content of agy's <c>mcp_config.json</c>. Throws <see cref="ArgumentException"/> for a server agy cannot run as written.</summary>
    /// <remarks><c>command</c>, <c>args</c>, <c>env</c>, <c>cwd</c> and <c>headers</c> stay, and <c>url</c> becomes <c>serverUrl</c>. agy supports no SSE transport, so an <c>sse</c> server is refused.</remarks>
    public static JsonObject TranslateMcpServers(string claudeMcpText, string fileName)
    {
        ArgumentNullException.ThrowIfNull(claudeMcpText);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(claudeMcpText);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"MCP file '{fileName}' is not valid JSON. {ex.Message}");
        }

        if (root?[McpServersKey] is not JsonObject source)
        {
            throw new ArgumentException($"MCP file '{fileName}' has no '{McpServersKey}' object.");
        }

        JsonObject servers = [];
        foreach ((string name, JsonNode? node) in source)
        {
            if (node is not JsonObject server)
            {
                throw new ArgumentException($"MCP server '{name}' in '{fileName}' is not an object.");
            }

            servers[name] = TranslateMcpServer(name, server, fileName);
        }

        return new JsonObject { [McpServersKey] = servers };
    }

    /// <summary>Removes every variable <see cref="RunRules.IsRemovedVariable"/> names and every variable that starts with <c>AGY</c>, <c>ANTIGRAVITY</c>, <c>GOOGLE_GEMINI</c> or <c>GOOGLE_CLOUD</c>, so agy uses its stored login and its own model endpoint.</summary>
    public static void PrepareEnvironment(IDictionary<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        List<string> removed = environment.Keys
            .Where(name => RunRules.IsRemovedVariable(name) || RemovedVariablePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        foreach (string name in removed)
        {
            environment.Remove(name);
        }
    }

    /// <summary>Reads the reply of the <c>/permissions</c> check and returns why the run must not start, or null.</summary>
    /// <remarks>The run must not start when the reply holds no readable rule list, when a scope other than <c>global</c> holds an allow rule, when <c>global</c> holds an allow rule the run did not write, or when <c>global</c> lacks a rule the run wrote.</remarks>
    /// <param name="checkReply">The standard output of the check.</param>
    /// <param name="written">The rules in the run's settings file.</param>
    public static string? FindPermissionProblem(string checkReply, AntigravityPermissions written)
    {
        ArgumentNullException.ThrowIfNull(checkReply);
        ArgumentNullException.ThrowIfNull(written);
        List<ScopeRules>? scopes = ReadScopes(checkReply);
        if (scopes is null)
        {
            string reply = checkReply.Trim();
            string shown = reply.Length > MaxReplyLengthInMessage ? reply[..MaxReplyLengthInMessage] + "..." : reply;

            return $"The permission check of agy gave no readable rule list. Reply: '{shown}'.";
        }

        ScopeRules? foreignAllow = scopes.FirstOrDefault(scope => scope.Name != GlobalScope && scope.Allow.Count > 0);
        if (foreignAllow is not null)
        {
            return $"agy adds the allow rule '{foreignAllow.Allow[0]}' of the scope '{foreignAllow.Name}' to every run. Remove that rule from agy's saved rules.";
        }

        List<string> globalAllow = [.. scopes.Where(scope => scope.Name == GlobalScope).SelectMany(scope => scope.Allow)];
        List<string> globalDeny = [.. scopes.Where(scope => scope.Name == GlobalScope).SelectMany(scope => scope.Deny)];
        string? extraAllow = globalAllow.FirstOrDefault(rule => !written.Allow.Contains(rule, StringComparer.Ordinal));
        if (extraAllow is not null)
        {
            return $"agy adds the allow rule '{extraAllow}', which the run's settings do not hold.";
        }

        string? missingAllow = written.Allow.FirstOrDefault(rule => !globalAllow.Contains(rule, StringComparer.Ordinal));
        string? missingDeny = written.Deny.FirstOrDefault(rule => !globalDeny.Contains(rule, StringComparer.Ordinal));

        return (missingAllow, missingDeny) switch
        {
            (_, not null) => $"agy does not show the deny rule '{missingDeny}' of the run's settings. A dropped deny rule would make the run looser than its rules.",
            (not null, _) => $"agy does not show the allow rule '{missingAllow}' of the run's settings. agy may read the rule in another way than the runner wrote it.",
            _ => null,
        };
    }

    /// <summary>Writes the MCP file, the settings file and the agent file into the start folder, and returns the run's rules. Throws <see cref="ArgumentException"/> for a rule or an MCP server agy cannot enforce, and for a global MCP server.</summary>
    private AntigravityPermissions WriteRunFiles(AgentRunRequest request, string roleText, string startFolder, string settingsFile)
    {
        string configFolder = Path.Combine(startFolder, ConfigFolderName);
        string agentsFolder = Path.Combine(configFolder, AgentsFolderName);
        Directory.CreateDirectory(agentsFolder);
        bool hasMcpFile = request.McpConfigFile is not null;
        if (request.McpConfigFile is not null)
        {
            string? globalProblem = FindGlobalMcpProblem(_globalMcpFile);
            if (globalProblem is not null)
            {
                throw new ArgumentException(globalProblem, nameof(request));
            }

            JsonObject servers = TranslateMcpServers(RunRules.ResolveRunFile(File.ReadAllText(request.McpConfigFile), request), request.McpConfigFile);
            WriteText(Path.Combine(configFolder, McpFileName), servers.ToJsonString());
        }

        AntigravityPermissions permissions = AntigravityRules.Build(request, startFolder);
        WriteText(settingsFile, BuildSettings(permissions));
        WriteText(Path.Combine(agentsFolder, AgentName + ".md"), BuildAgentFile(roleText, hasMcpFile));

        return permissions;
    }

    /// <summary>Returns why the role's MCP servers cannot load alone, or null. agy loads the global MCP servers next to the role's servers, so a global server would reach the run.</summary>
    private static string? FindGlobalMcpProblem(string globalMcpFile)
    {
        string text = File.Exists(globalMcpFile) ? File.ReadAllText(globalMcpFile) : string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            root = null;
        }

        if (root is not JsonObject config)
        {
            return $"agy's global MCP file {globalMcpFile} is no JSON object. So the runner cannot prove that it holds no server.";
        }

        return config[McpServersKey] is null or JsonObject { Count: 0 }
            ? null
            : $"agy's global MCP file {globalMcpFile} holds a server. agy would load it next to the role's servers. Remove the server from that file.";
    }

    /// <summary>Returns the refusal of the start from the reply of the <c>/permissions</c> check, or null when agy shows exactly the run's rules. A sign-in or limit failure pauses the job.</summary>
    /// <remarks>Only an unreadable reply or a non-zero exit can be a sign-in or limit failure. A readable rule list can hold any rule text, so the runner never searches it for such a failure.</remarks>
    private static RunResult? ReadCheck(ChildProcessResult check, AntigravityPermissions written)
    {
        string stdout = Encoding.UTF8.GetString(check.Stdout);
        string stderr = Encoding.UTF8.GetString(check.Stderr).Trim();
        string? problem = FindPermissionProblem(stdout, written);
        if (problem is null && check.ExitCode == 0)
        {
            return null;
        }

        string message = problem ?? $"The permission check of agy exited with code {check.ExitCode}.";
        RunOutcome outcome = (ReadScopes(stdout) is not null, check.ExitCode) switch
        {
            (true, 0) => RunOutcome.Failed,
            (true, _) when problem is not null => RunOutcome.Failed,
            (true, _) => AntigravityReplyReader.ClassifyFailure(stderr),
            (false, _) => AntigravityReplyReader.ClassifyFailure(stdout + "\n" + stderr),
        };

        return new RunResult
        {
            Outcome = outcome,
            ExitCode = check.ExitCode,
            Message = stderr.Length == 0 ? message : $"{message} {stderr}",
        };
    }

    /// <summary>Returns the result of a child that did not start or passed the time limit, or null when it ran to its end. Cancellation throws.</summary>
    private static RunResult? ReadEnd(ChildProcessResult child, TimeSpan timeLimit, CancellationToken cancellationToken)
    {
        if (child.StartFailure is not null)
        {
            return StartFailed(child.StartFailure);
        }

        if (!child.WasKilled)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();

        return TimedOut(timeLimit);
    }

    private ProcessStartInfo BuildStartInfo(IReadOnlyList<string> arguments, string startFolder)
    {
        ProcessStartInfo startInfo = new(_agyPath) { WorkingDirectory = startFolder };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        PrepareEnvironment(startInfo.Environment);

        return startInfo;
    }

    private static void WriteText(string path, string text)
    {
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    /// <summary>Deletes a start folder and tries again a few times when Windows refuses. A folder that stays is reported to <paramref name="log"/>, because it holds the role text and can hold MCP secrets. It never throws.</summary>
    public static async Task DeleteStartFolderAsync(string folder, TextWriter log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentNullException.ThrowIfNull(log);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }

                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < DeleteTries)
            {
                await Task.Delay(DeleteRetryDelay);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.WriteLine($"The Antigravity runner could not delete the start folder {folder} after {DeleteTries} tries. {ex.Message} The folder holds the role text and can hold MCP secrets. Delete it by hand.");

                return;
            }
        }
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

    private static JsonObject TranslateMcpServer(string name, JsonObject server, string fileName)
    {
        string? unknown = server.Select(pair => pair.Key).FirstOrDefault(key => !McpServerKeys.Contains(key, StringComparer.Ordinal));
        if (unknown is not null)
        {
            throw new ArgumentException($"MCP server '{name}' in '{fileName}' sets '{unknown}', which the Antigravity runner cannot translate.");
        }

        string? type = server.ContainsKey("type") ? ReadText(server["type"]) ?? string.Empty : null;
        bool hasCommand = server.ContainsKey("command");
        bool hasUrl = server.ContainsKey("url");
        if (type == "sse")
        {
            throw new ArgumentException($"MCP server '{name}' in '{fileName}' uses the SSE transport. agy runs only stdio and Streamable HTTP servers.");
        }

        bool isLocal = (type is null or "stdio") && hasCommand && !hasUrl;
        bool isRemote = (type is null or "http") && hasUrl && !hasCommand;
        if (!isLocal && !isRemote)
        {
            throw new ArgumentException($"MCP server '{name}' in '{fileName}' needs either a command or a url, with a type that fits it.");
        }

        JsonObject translated = [];
        if (isRemote)
        {
            translated["serverUrl"] = server["url"]?.DeepClone();
        }

        foreach (string key in CopiedMcpServerKeys.Where(server.ContainsKey))
        {
            translated[key] = server[key]?.DeepClone();
        }

        return translated;
    }

    /// <summary>Returns the rule lists per scope of a <c>/permissions</c> reply, or null when the reply does not have the shape <c>command.data.permissions[]</c> with a <c>scope</c> and string lists.</summary>
    private static List<ScopeRules>? ReadScopes(string checkReply)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(checkReply);
        }
        catch (JsonException)
        {
            return null;
        }

        if (root is not JsonObject || root["command"]?["data"]?["permissions"] is not JsonArray entries || entries.Count == 0)
        {
            return null;
        }

        List<ScopeRules> scopes = [];
        foreach (JsonNode? entry in entries)
        {
            if (entry is not JsonObject scope || ReadText(scope["scope"]) is not string name || ReadRules(scope[AllowKey]) is not List<string> allow || ReadRules(scope[DenyKey]) is not List<string> deny)
            {
                return null;
            }

            scopes.Add(new ScopeRules(name, allow, deny));
        }

        return scopes;
    }

    /// <summary>Returns the rules of one list. A missing list has no rule; a list that is not an array of strings gives null.</summary>
    private static List<string>? ReadRules(JsonNode? list)
    {
        if (list is null)
        {
            return [];
        }

        if (list is not JsonArray rules)
        {
            return null;
        }

        List<string?> texts = [.. rules.Select(ReadText)];

        return texts.Any(text => text is null) ? null : [.. texts.Select(text => text!)];
    }

    private static string? ReadText(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue(out string? text) ? text : null;
    }

    private sealed record ScopeRules(string Name, IReadOnlyList<string> Allow, IReadOnlyList<string> Deny);
}
