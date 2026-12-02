using System.Diagnostics;
using System.Text.Json;
using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

[Collection("Environment variables")]
public sealed class ClaudeRunnerTests : IDisposable
{
    private static readonly string[] ChangedVariables = ["ANTHROPIC_API_KEY", "ANTHROPIC_BASE_URL", "CLAUDE_CODE_OAUTH_TOKEN", "CLAUDECODE", "STUB_CAPTURE", "STUB_MODE", "STUB_REPLY_FILE", "STUB_EXIT_CODE"];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-runner-" + Guid.NewGuid().ToString("N"));
    private readonly string _clientRoot;
    private readonly string _worktree;
    private readonly string _jobFolder;
    private readonly string _capturePath;
    private readonly Dictionary<string, string?> _savedVariables = [];

    public ClaudeRunnerTests()
    {
        _clientRoot = Path.Combine(_root, "client");
        _worktree = Path.Combine(_root, "work tree");
        _jobFolder = Path.Combine(_root, "job folder");
        _capturePath = Path.Combine(_root, "capture.json");
        Directory.CreateDirectory(_clientRoot);
        Directory.CreateDirectory(_worktree);
        Directory.CreateDirectory(_jobFolder);

        foreach (string name in ChangedVariables)
        {
            _savedVariables[name] = Environment.GetEnvironmentVariable(name);
        }

        Environment.SetEnvironmentVariable("STUB_CAPTURE", _capturePath);
        Environment.SetEnvironmentVariable("STUB_MODE", null);
    }

    public void Dispose()
    {
        foreach ((string name, string? value) in _savedVariables)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        TestProcesses.Stop(_capturePath + ".child");
        TestProcesses.Stop(_capturePath + ".pid");
        TestGit.DeleteFolder(_root);
    }

    private static ClaudeRunner CreateRunner()
    {
        return new ClaudeRunner(TestProcesses.StubPath);
    }

    private AgentRunRequest CreateRequest(string[]? allowList = null, string? clientAddition = "Client addition.", TimeSpan? timeLimit = null)
    {
        return new AgentRunRequest
        {
            ClientRoot = _clientRoot,
            WorktreeFolder = _worktree,
            JobFolder = _jobFolder,
            CommonPrompt = "Common prompt.",
            ClientAddition = clientAddition,
            Model = "sonnet",
            AllowList = allowList ?? ["Read", "Write({worktree}/**)", "Edit({worktree}/**)", "Bash(dotnet test:*)"],
            TimeLimit = timeLimit ?? TimeSpan.FromMinutes(1),
        };
    }

    private JsonElement ReadCapture()
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(_capturePath));

        return document.RootElement.Clone();
    }

    private static string[] ReadArguments(JsonElement capture)
    {
        return capture.GetProperty("args").EnumerateArray().Select(argument => argument.GetString()!).ToArray();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_StubReply_ReturnsClassifiedResult()
    {
        RunResult result = await CreateRunner().RunAsync(CreateRequest());

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Equal("stub reply", result.Message);
        Assert.Equal("stub-session", result.SessionId);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_StubPlaysTheRecordedLoginFailure_ReturnsLoginFailure()
    {
        Environment.SetEnvironmentVariable("STUB_REPLY_FILE", Path.Combine(AppContext.BaseDirectory, "Fixtures", "runs", "login-failure.json"));
        Environment.SetEnvironmentVariable("STUB_EXIT_CODE", "1");

        RunResult result = await CreateRunner().RunAsync(CreateRequest());

        Assert.Equal(RunOutcome.LoginFailure, result.Outcome);
        Assert.Equal(1, result.ExitCode);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_TaskNote_ReachesThePromptArgument()
    {
        AgentRunRequest request = CreateRequest() with { TaskNote = "Read the note first." };

        await CreateRunner().RunAsync(request);

        string prompt = ReadArguments(ReadCapture())[1];
        Assert.EndsWith(" Read the note first.", prompt);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_NoTaskNote_LeavesThePromptUnchanged()
    {
        await CreateRunner().RunAsync(CreateRequest());

        Assert.Equal($"Do the work your role prompt describes. Job folder: {_jobFolder}. Worktree: {_worktree}.", ReadArguments(ReadCapture())[1]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_Always_ClosesStdin()
    {
        await CreateRunner().RunAsync(CreateRequest());

        JsonElement capture = ReadCapture();
        Assert.True(capture.GetProperty("stdinClosed").GetBoolean());
        Assert.Equal(string.Empty, capture.GetProperty("stdinText").GetString());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_ApiKeyAndClaudeVariablesSet_RemovesThemFromChild()
    {
        Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "secret-value");
        Environment.SetEnvironmentVariable("ANTHROPIC_BASE_URL", "http://example.invalid");
        Environment.SetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN", "token-value");
        Environment.SetEnvironmentVariable("CLAUDECODE", "1");

        await CreateRunner().RunAsync(CreateRequest());

        string[] names = ReadCapture().GetProperty("variableNames").EnumerateArray().Select(name => name.GetString()!).ToArray();
        Assert.Contains("STUB_CAPTURE", names);
        Assert.DoesNotContain(names, name => name.StartsWith("ANTHROPIC", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, name => name.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_Always_UsesTheProbeArgumentsInOrder()
    {
        await CreateRunner().RunAsync(CreateRequest());

        string worktreeSlashes = _worktree.Replace('\\', '/');
        string[] arguments = ReadArguments(ReadCapture());
        Assert.StartsWith(_jobFolder, arguments[7]);
        string[] expected =
        [
            "-p",
            $"Do the work your role prompt describes. Job folder: {_jobFolder}. Worktree: {_worktree}.",
            "--model",
            "sonnet",
            "--output-format",
            "json",
            "--append-system-prompt-file",
            arguments[7],
            "--permission-mode",
            "dontAsk",
            "--setting-sources",
            "project",
            "--add-dir=" + _worktree,
            $"--allowedTools=Read,Edit({worktreeSlashes}/**),Bash(dotnet test:*)",
        ];
        Assert.Equal(expected, arguments);
    }

    [Fact]
    public void BuildArguments_RunFiles_LoadOnlyTheRoleServersAndItsSettings()
    {
        IReadOnlyList<string> arguments = ClaudeRunner.BuildArguments(CreateRequest(), "prompt.md", "C:/job/mcp-config-1.json", "C:/job/settings-1.json");

        int sources = arguments.ToList().IndexOf("--setting-sources");
        Assert.Equal(["project", "--mcp-config=C:/job/mcp-config-1.json", "--strict-mcp-config", "--settings", "C:/job/settings-1.json"], arguments.Skip(sources + 1).Take(5));
        Assert.StartsWith("--add-dir=", arguments[sources + 6]);
    }

    [Fact]
    public void BuildArguments_NoRunFiles_AddsNoMcpOrSettingsArgument()
    {
        IReadOnlyList<string> arguments = ClaudeRunner.BuildArguments(CreateRequest(), "prompt.md");

        Assert.DoesNotContain(arguments, argument => argument.StartsWith("--mcp-config", StringComparison.Ordinal) || argument is "--strict-mcp-config" or "--settings");
    }

    [Fact]
    public void ResolveRunFile_Placeholders_BecomeForwardSlashPaths()
    {
        string resolved = RunRules.ResolveRunFile("""{"command":"guard -JobFolder \"{jobFolder}\" -Worktree \"{worktree}\""}""", CreateRequest());

        string jobSlashes = _jobFolder.Replace('\\', '/');
        string worktreeSlashes = _worktree.Replace('\\', '/');
        Assert.Equal($$"""{"command":"guard -JobFolder \"{{jobSlashes}}\" -Worktree \"{{worktreeSlashes}}\""}""", resolved);
        using JsonDocument document = JsonDocument.Parse(resolved);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_RunFiles_PassesResolvedCopiesAndDeletesThem()
    {
        string mcpSource = Path.Combine(_clientRoot, "verifier.mcp.json");
        string settingsSource = Path.Combine(_clientRoot, "verifier.settings.json");
        File.WriteAllText(mcpSource, """{"mcpServers":{}}""");
        File.WriteAllText(settingsSource, """{"hooks":{"x":"{jobFolder}"}}""");

        RunResult result = await CreateRunner().RunAsync(CreateRequest() with { McpConfigFile = mcpSource, SettingsFile = settingsSource });

        string[] arguments = ReadArguments(ReadCapture());
        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        string mcpCopy = Assert.Single(arguments, argument => argument.StartsWith("--mcp-config=", StringComparison.Ordinal))["--mcp-config=".Length..];
        string settingsCopy = arguments[Array.IndexOf(arguments, "--settings") + 1];
        Assert.StartsWith(_jobFolder, mcpCopy);
        Assert.StartsWith(_jobFolder, settingsCopy);
        Assert.Contains("--strict-mcp-config", arguments);
        Assert.Empty(Directory.GetFiles(_jobFolder));
    }

    [Fact]
    public async Task RunAsync_RunFileMissing_ReturnsFailedAndLeavesNoFile()
    {
        RunResult result = await CreateRunner().RunAsync(CreateRequest() with { SettingsFile = Path.Combine(_clientRoot, "missing.json") });

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.False(File.Exists(_capturePath));
        Assert.Empty(Directory.GetFiles(_jobFolder));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_Always_StartsInTheClientRoot()
    {
        await CreateRunner().RunAsync(CreateRequest());

        string cwd = ReadCapture().GetProperty("cwd").GetString()!;
        Assert.Equal(Path.GetFullPath(_clientRoot).TrimEnd('\\', '/'), Path.GetFullPath(cwd).TrimEnd('\\', '/'), ignoreCase: true);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_NoClientAddition_SendsTheCommonPromptAlone()
    {
        await CreateRunner().RunAsync(CreateRequest(clientAddition: null));

        Assert.Equal("Common prompt.", ReadCapture().GetProperty("systemPrompt").GetString());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_ClientAddition_FollowsTheCommonPromptInTheFile()
    {
        await CreateRunner().RunAsync(CreateRequest());

        Assert.Equal("Common prompt.\n\nClient addition.", ReadCapture().GetProperty("systemPrompt").GetString());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_RulesFileInWorktree_FollowsTheClientAdditionInTheFile()
    {
        File.WriteAllText(Path.Combine(_worktree, "AGENTS.md"), "Project rule text.\n");

        await CreateRunner().RunAsync(CreateRequest());

        string systemPrompt = ReadCapture().GetProperty("systemPrompt").GetString()!;
        Assert.StartsWith("Common prompt.\n\nClient addition.\n\n## Project rules\n\n", systemPrompt);
        Assert.EndsWith("\n\nProject rule text.", systemPrompt);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_TargetBranch_SendsTheTargetRulesOverTheJobsEditInTheFile()
    {
        TestGit.Init(_worktree);
        File.WriteAllText(Path.Combine(_worktree, "AGENTS.md"), "Target rule text.\n");
        TestGit.Commit(_worktree, "rules");
        TestGit.Run(_worktree, "checkout", "-q", "-b", "job");
        File.WriteAllText(Path.Combine(_worktree, "AGENTS.md"), "Rule text the job wrote.\n");

        RunResult result = await CreateRunner().RunAsync(CreateRequest() with { TargetBranch = TestGit.Target });

        string systemPrompt = ReadCapture().GetProperty("systemPrompt").GetString()!;
        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Equal("Common prompt.\n\nClient addition.\n\n## Project rules\n\nThe rest of this prompt is AGENTS.md from the target branch. Follow its rules.\n\nTarget rule text.", systemPrompt);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_TargetBranchNotFound_ReturnsFailedAndStartsNothing()
    {
        TestGit.Init(_worktree);
        File.WriteAllText(Path.Combine(_worktree, "AGENTS.md"), "Rule text the job wrote.\n");

        RunResult result = await CreateRunner().RunAsync(CreateRequest() with { TargetBranch = "no-such-branch" });

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Contains("no-such-branch", result.Message);
        Assert.False(File.Exists(_capturePath));
        Assert.Empty(Directory.GetFiles(_jobFolder));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_PromptOf40000Characters_TravelsThroughTheFileAndLeavesNoFile()
    {
        string longPrompt = new('x', 40_000);

        RunResult result = await CreateRunner().RunAsync(CreateRequest() with { CommonPrompt = longPrompt });

        JsonElement capture = ReadCapture();
        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.StartsWith(longPrompt, capture.GetProperty("systemPrompt").GetString());
        Assert.True(ReadArguments(capture)[1].Length < 1_000);
        Assert.Empty(Directory.GetFiles(_jobFolder));
    }

    [Fact]
    public async Task RunAsync_ClaudeMissing_ReturnsFailedAndLeavesNoFile()
    {
        RunResult result = await new ClaudeRunner(Path.Combine(_root, "no-such-claude.exe")).RunAsync(CreateRequest());

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Contains("no-such-claude", result.Message);
        Assert.Empty(Directory.GetFiles(_jobFolder));
    }

    [Fact]
    public async Task RunAsync_CommandLineTooLong_ReturnsFailedInsteadOfThrowing()
    {
        RunResult result = await CreateRunner().RunAsync(CreateRequest(["Bash(" + new string('x', 40_000) + ")"]));

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.False(File.Exists(_capturePath));
    }

    [Fact]
    public async Task RunAsync_ClientRootMissing_ReturnsFailedInsteadOfThrowing()
    {
        RunResult result = await CreateRunner().RunAsync(CreateRequest() with { ClientRoot = Path.Combine(_root, "missing") });

        Assert.Equal(RunOutcome.Failed, result.Outcome);
    }

    [Fact]
    public async Task RunAsync_JobFolderCannotBeWritten_ReturnsFailedInsteadOfThrowing()
    {
        string blocked = Path.Combine(_root, "a-file");
        File.WriteAllText(blocked, "not a folder");

        RunResult result = await CreateRunner().RunAsync(CreateRequest() with { JobFolder = blocked });

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.False(File.Exists(_capturePath));
    }

    [Theory]
    [MemberData(nameof(RefusedAllowRules.All), MemberType = typeof(RefusedAllowRules))]
    public async Task RunAsync_RefusedRule_ThrowsAndStartsNothing(string rule)
    {
        ArgumentException error = await Assert.ThrowsAsync<ArgumentException>(() => CreateRunner().RunAsync(CreateRequest(["Read", rule])));

        Assert.Contains("refused", error.Message);
        Assert.False(File.Exists(_capturePath));
    }

    [Theory]
    [Trait("Category", "Slow")]
    [MemberData(nameof(RefusedAllowRules.Accepted), MemberType = typeof(RefusedAllowRules))]
    public async Task RunAsync_AcceptedRule_StartsTheRun(string rule)
    {
        RunResult result = await CreateRunner().RunAsync(CreateRequest([rule]));

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_JobFolderPlaceholder_BecomesThePathWithForwardSlashes()
    {
        await CreateRunner().RunAsync(CreateRequest(["Write({jobFolder}/spec.md)"]));

        Assert.Equal($"--allowedTools=Edit({_jobFolder.Replace('\\', '/')}/spec.md)", ReadArguments(ReadCapture())[^1]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_PathWriteRules_ReachClaudeAsEditRules()
    {
        await CreateRunner().RunAsync(CreateRequest(["Read", "Write({jobFolder}/round-*/verify.md)", "Write(knowledge/**)", "Bash(dotnet test:*)"]));

        string jobFolder = _jobFolder.Replace('\\', '/');
        Assert.Equal($"--allowedTools=Read,Edit({jobFolder}/round-*/verify.md),Edit(knowledge/**),Bash(dotnet test:*)", ReadArguments(ReadCapture())[^1]);
    }

    [Fact]
    public async Task RunAsync_RuleReachesTheJobFileThroughARelativePath_Refuses()
    {
        string jobFolder = Path.Combine(_clientRoot, "jobs", "job-1");

        await Assert.ThrowsAsync<ArgumentException>(() => CreateRunner().RunAsync(CreateRequest(["Write(jobs/**)"]) with { JobFolder = jobFolder }));
        Assert.False(File.Exists(_capturePath));
    }

    [Fact]
    public async Task RunAsync_RuleReachesTheJobFileThroughAnAbsolutePath_Refuses()
    {
        string rule = $"Write({_root.Replace('\\', '/')}/job folder/**)";

        await Assert.ThrowsAsync<ArgumentException>(() => CreateRunner().RunAsync(CreateRequest([rule])));
        Assert.False(File.Exists(_capturePath));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_ExactPowerShellRule_IsAccepted()
    {
        await CreateRunner().RunAsync(CreateRequest(["PowerShell(dotnet --version)"]));

        Assert.Equal("--allowedTools=PowerShell(dotnet --version)", ReadArguments(ReadCapture())[^1]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_NoDenyRules_PassesNoDenyFlag()
    {
        await CreateRunner().RunAsync(CreateRequest());

        Assert.DoesNotContain(ReadArguments(ReadCapture()), argument => argument.StartsWith("--disallowedTools", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_DenyRules_ReachClaudeUnchangedInOneArgumentAfterTheAllowRules()
    {
        await CreateRunner().RunAsync(CreateRequest(["Read"]) with { DenyRules = ["Read(//x/secrets/**)", " Bash(*secrets*) ", "Read(//x/secrets/**)"] });

        string[] arguments = ReadArguments(ReadCapture());
        Assert.Equal("--allowedTools=Read", arguments[^2]);
        Assert.Equal("--disallowedTools=Read(//x/secrets/**),Bash(*secrets*)", arguments[^1]);
    }

    [Theory]
    [MemberData(nameof(DenyRuleCases.Refused), MemberType = typeof(DenyRuleCases))]
    public async Task RunAsync_RefusedDenyRule_ThrowsAndStartsNothing(string rule)
    {
        ArgumentException error = await Assert.ThrowsAsync<ArgumentException>(() => CreateRunner().RunAsync(CreateRequest() with { DenyRules = [rule] }));

        Assert.Contains("refused", error.Message);
        Assert.False(File.Exists(_capturePath));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_TimeLimitPassed_KillsChildAndReturnsFailed()
    {
        Environment.SetEnvironmentVariable("STUB_MODE", "hang");

        Task<RunResult> run = CreateRunner().RunAsync(CreateRequest(timeLimit: TimeSpan.FromSeconds(5)));
        int stubId = await TestProcesses.WaitForPidAsync(_capturePath + ".pid");
        int childId = await TestProcesses.WaitForPidAsync(_capturePath + ".child");
        Assert.True(TestProcesses.IsAlive(childId));

        RunResult result = await run.WaitAsync(TestProcesses.Bound);

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Contains("time limit", result.Message);
        await TestProcesses.AssertEndsAsync(stubId);
        await TestProcesses.AssertEndsAsync(childId);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_TimeLimitPassed_KillsGrandchildWhoseParentExited()
    {
        Environment.SetEnvironmentVariable("STUB_MODE", "hang-orphan");

        Task<RunResult> run = CreateRunner().RunAsync(CreateRequest(timeLimit: TimeSpan.FromSeconds(5)));
        int grandchildId = await TestProcesses.WaitForPidAsync(_capturePath + ".child");
        Assert.True(TestProcesses.IsAlive(grandchildId));

        RunResult result = await run.WaitAsync(TestProcesses.Bound);

        Assert.Contains("time limit", result.Message);
        await TestProcesses.AssertEndsAsync(grandchildId);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_DescendantHoldsThePipeAfterExit_ReturnsTheReplyAndEndsTheDescendant()
    {
        Environment.SetEnvironmentVariable("STUB_MODE", "exit-holding-pipe");
        Stopwatch watch = Stopwatch.StartNew();

        RunResult result = await CreateRunner().RunAsync(CreateRequest()).WaitAsync(TestProcesses.Bound);

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Equal("stub reply", result.Message);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"The run took {watch.Elapsed}.");
        await TestProcesses.AssertEndsAsync(await TestProcesses.WaitForPidAsync(_capturePath + ".child"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_CallerCancels_KillsTheChildrenAndThrows()
    {
        Environment.SetEnvironmentVariable("STUB_MODE", "hang");
        using CancellationTokenSource cancellation = new();

        Task<RunResult> run = CreateRunner().RunAsync(CreateRequest(), cancellation.Token);
        int stubId = await TestProcesses.WaitForPidAsync(_capturePath + ".pid");
        int childId = await TestProcesses.WaitForPidAsync(_capturePath + ".child");
        Assert.True(TestProcesses.IsAlive(childId));

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TestProcesses.Bound));
        await TestProcesses.AssertEndsAsync(stubId);
        await TestProcesses.AssertEndsAsync(childId);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_EngineKilled_EndsTheRunAndItsChild()
    {
        ProcessStartInfo startInfo = new(TestProcesses.StubPath) { UseShellExecute = false };
        foreach (string argument in new[] { "--engine-host", _clientRoot, _jobFolder, _worktree })
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["STUB_MODE"] = "hang";
        using Process engine = Process.Start(startInfo)!;
        try
        {
            int stubId = await TestProcesses.WaitForPidAsync(_capturePath + ".pid");
            int childId = await TestProcesses.WaitForPidAsync(_capturePath + ".child");
            Assert.True(TestProcesses.IsAlive(stubId));
            Assert.True(TestProcesses.IsAlive(childId));

            engine.Kill();

            await TestProcesses.AssertEndsAsync(stubId);
            await TestProcesses.AssertEndsAsync(childId);
        }
        finally
        {
            engine.Kill(entireProcessTree: true);
            engine.WaitForExit(TestProcesses.Bound);
        }
    }
}

[CollectionDefinition("Environment variables", DisableParallelization = true)]
public sealed class EnvironmentVariablesCollection;
