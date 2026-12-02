using System.Diagnostics;
using System.Text;
using Factory.Engine.Processes;

namespace Factory.Engine.Runs;

/// <summary>The only class that starts Claude, so a change in how Claude is billed or started touches one place.</summary>
/// <remarks>The argument order follows the engine combination probe. The prompt comes right after <c>-p</c>, because <c>--add-dir</c>, <c>--allowedTools</c> and <c>--disallowedTools</c> are variadic and swallow a trailing prompt; all three use the <c>=</c> form with one value. The role text travels through <c>--append-system-prompt-file</c>, so its length cannot break the command line. Claude starts in the client root, so the runner appends the project rules text to the role text. A run with a target branch takes that text from the target branch, and a git failure there stops the start. The child gets no <c>CLAUDE*</c> or <c>ANTHROPIC*</c> variable, so it uses the stored login, and its stdin is closed.</remarks>
public sealed class ClaudeRunner : IAgentRunner
{
    /// <summary>The runner's name in <c>client.json</c> and in its tool note file name.</summary>
    public const string RunnerName = "claude";

    private const string WriteRulePrefix = "Write(";
    private const string EditRulePrefix = "Edit(";

    private static readonly string[] RemovedVariablePrefixes = ["CLAUDE", "ANTHROPIC"];

    private readonly string _claudePath;
    private readonly string _toolNoteFile;

    /// <param name="claudePath">The claude executable.</param>
    /// <param name="toolNoteFile">The Claude tool note. Null takes <c>agents/tools-claude.md</c> next to the program.</param>
    public ClaudeRunner(string claudePath = "claude", string? toolNoteFile = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(claudePath);
        _claudePath = claudePath;
        _toolNoteFile = toolNoteFile ?? RolePrompt.DefaultToolNoteFile(RunnerName);
    }

    public async Task<RunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string promptFile = Path.Combine(request.JobFolder, $"system-prompt-{Guid.NewGuid():N}.md");
        string? mcpConfigFile = request.McpConfigFile is null ? null : Path.Combine(request.JobFolder, $"mcp-config-{Guid.NewGuid():N}.json");
        string? settingsFile = request.SettingsFile is null ? null : Path.Combine(request.JobFolder, $"settings-{Guid.NewGuid():N}.json");
        ProcessStartInfo startInfo = BuildStartInfo(request, promptFile, mcpConfigFile, settingsFile);

        try
        {
            Directory.CreateDirectory(request.JobFolder);
            (string rolePrompt, string? rulesError) = await RolePrompt.AppendProjectRulesAsync(RolePrompt.Compose(request, _toolNoteFile), request.WorktreeFolder, request.TargetBranch, cancellationToken);
            if (rulesError is not null)
            {
                return StartFailed(rulesError);
            }

            File.WriteAllText(promptFile, rolePrompt, new UTF8Encoding(false));
            WriteResolvedCopy(request.McpConfigFile, mcpConfigFile, request);
            WriteResolvedCopy(request.SettingsFile, settingsFile, request);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DeleteQuietly(promptFile);
            DeleteQuietly(mcpConfigFile);
            DeleteQuietly(settingsFile);

            return StartFailed($"Could not write the run files to {request.JobFolder}: {ex.Message}");
        }

        try
        {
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

            return RunClassifier.Classify(child.ExitCode, Encoding.UTF8.GetString(child.Stdout), Encoding.UTF8.GetString(child.Stderr));
        }
        finally
        {
            DeleteQuietly(promptFile);
            DeleteQuietly(mcpConfigFile);
            DeleteQuietly(settingsFile);
        }
    }

    /// <summary>Builds the Claude arguments for a request. Throws <see cref="ArgumentException"/> for an allow or deny rule that <see cref="AllowListGuard"/> refuses.</summary>
    /// <param name="request">The run.</param>
    /// <param name="promptFile">The file that holds the role prompt.</param>
    /// <param name="mcpConfigFile">The resolved copy of the role's MCP server file, or null when the role has none.</param>
    /// <param name="settingsFile">The resolved copy of the role's settings file, or null when the role has none.</param>
    public static IReadOnlyList<string> BuildArguments(AgentRunRequest request, string promptFile, string? mcpConfigFile = null, string? settingsFile = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Model);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.CommonPrompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorktreeFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.JobFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(promptFile);

        List<string> rules = [.. RunRules.ResolveAllowList(request).Select(ToClaudeRule)];

        return
        [
            "-p",
            RolePrompt.BuildTaskPrompt(request),
            "--model",
            request.Model,
            "--output-format",
            "json",
            "--append-system-prompt-file",
            promptFile,
            "--permission-mode",
            "dontAsk",
            "--setting-sources",
            "project",
            .. BuildRunFileArguments(mcpConfigFile, settingsFile),
            "--add-dir=" + request.WorktreeFolder,
            "--allowedTools=" + string.Join(',', rules.Distinct(StringComparer.Ordinal)),
            .. BuildDenyArguments(request),
        ];
    }

    /// <summary>A role with an MCP server file loads only those servers, so no user or project server reaches the run. <c>--mcp-config</c> is variadic, so it takes the <c>=</c> form.</summary>
    private static string[] BuildRunFileArguments(string? mcpConfigFile, string? settingsFile)
    {
        List<string> arguments = [];
        if (mcpConfigFile is not null)
        {
            arguments.Add("--mcp-config=" + mcpConfigFile);
            arguments.Add("--strict-mcp-config");
        }

        if (settingsFile is not null)
        {
            arguments.Add("--settings");
            arguments.Add(settingsFile);
        }

        return [.. arguments];
    }

    private static void WriteResolvedCopy(string? sourceFile, string? targetFile, AgentRunRequest request)
    {
        if (sourceFile is null || targetFile is null)
        {
            return;
        }

        File.WriteAllText(targetFile, RunRules.ResolveRunFile(File.ReadAllText(sourceFile), request), new UTF8Encoding(false));
    }

    private static string[] BuildDenyArguments(AgentRunRequest request)
    {
        IReadOnlyList<string> rules = RunRules.CheckDenyRules(request, FindDenyProblem);

        return rules.Count == 0 ? [] : ["--disallowedTools=" + string.Join(',', rules)];
    }

    /// <summary>Returns why Claude cannot enforce a deny rule, or null. The client config checks it at load for a Claude client, and the runner checks it again before each start.</summary>
    public static string? FindDenyProblem(string rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        string trimmed = rule.Trim();
        bool isWritePathRule = trimmed.StartsWith(WriteRulePrefix, StringComparison.OrdinalIgnoreCase);

        return isWritePathRule ? "Claude did not match a Write rule with a path when measured. Use Edit(path)." : null;
    }

    /// <summary>Claude accepts a <c>Write(path)</c> rule but never matches it, so the run is denied. An <c>Edit(path)</c> rule covers the Write tool on that path.</summary>
    private static string ToClaudeRule(string rule)
    {
        return rule.StartsWith(WriteRulePrefix, StringComparison.OrdinalIgnoreCase) ? EditRulePrefix + rule[WriteRulePrefix.Length..] : rule;
    }

    private ProcessStartInfo BuildStartInfo(AgentRunRequest request, string promptFile, string? mcpConfigFile, string? settingsFile)
    {
        IReadOnlyList<string> arguments = BuildArguments(request, promptFile, mcpConfigFile, settingsFile);

        ProcessStartInfo startInfo = new(_claudePath) { WorkingDirectory = request.ClientRoot };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        List<string> removed = startInfo.Environment.Keys
            .Where(name => RemovedVariablePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        foreach (string name in removed)
        {
            startInfo.Environment.Remove(name);
        }

        return startInfo;
    }

    private static void DeleteQuietly(string? path)
    {
        if (path is null)
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A prompt file left behind in the job folder does no harm.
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
}
