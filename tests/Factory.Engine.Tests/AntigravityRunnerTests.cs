using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

[Collection("Environment variables")]
public sealed class AntigravityRunnerTests : IDisposable
{
    private static readonly string[] ChangedVariables = ["STUB_CAPTURE", "STUB_MODE", "STUB_REPLY_FILE", "STUB_EXIT_CODE", "STUB_ERROR_FILE"];

    private const string ClientRoot = "C:/factory/client";
    private const string JobFolder = "C:/factory/client/jobs/7";
    private const string Worktree = "C:/factory/client/jobs/7/worktree";
    private const string StartFolder = "C:/factory/start";
    private const string SettingsFile = "C:/factory/start/settings.json";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-antigravity-" + Guid.NewGuid().ToString("N"));
    private readonly string _clientRoot;
    private readonly string _startRoot;
    private readonly string _globalMcpFile;
    private readonly string _capturePath;
    private readonly Dictionary<string, string?> _savedVariables = [];

    public AntigravityRunnerTests()
    {
        _clientRoot = Path.Combine(_root, "client");
        _startRoot = Path.Combine(_root, "start");
        _globalMcpFile = Path.Combine(_root, "gemini", "mcp_config.json");
        Directory.CreateDirectory(Path.Combine(_clientRoot, "jobs", "7", "worktree"));
        Directory.CreateDirectory(_startRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(_globalMcpFile)!);
        _capturePath = Path.Combine(_root, "capture.json");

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

        TestProcesses.Stop(_capturePath + ".pid");
        TestGit.DeleteFolder(_root);
    }

    /// <summary>A runner whose agy program does not exist, so no test starts a real agy.</summary>
    private AntigravityRunner CreateRunner()
    {
        return new AntigravityRunner(Path.Combine(_root, "no-such-agy.exe"), startRoot: _startRoot, globalMcpFile: _globalMcpFile);
    }

    /// <summary>A runner whose agy program is the stub, which prints the check reply <see cref="PlayCheckReply"/> names.</summary>
    private AntigravityRunner CreateStubRunner(string? startRoot = null)
    {
        return new AntigravityRunner(TestProcesses.StubPath, startRoot: startRoot ?? _startRoot, globalMcpFile: _globalMcpFile);
    }

    private static void PlayCheckReply(string fixture, int exitCode, string? errorFixture = null)
    {
        Environment.SetEnvironmentVariable("STUB_ERROR_FILE", errorFixture is null ? null : Path.Combine(AppContext.BaseDirectory, "Fixtures", "antigravity", errorFixture));
        Environment.SetEnvironmentVariable("STUB_REPLY_FILE", Path.Combine(AppContext.BaseDirectory, "Fixtures", "antigravity", fixture));
        Environment.SetEnvironmentVariable("STUB_EXIT_CODE", exitCode.ToString(CultureInfo.InvariantCulture));
    }

    private JsonElement ReadCapture()
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(_capturePath));

        return document.RootElement.Clone();
    }

    private AgentRunRequest CreateRunRequest()
    {
        return CreateRequest(["Read", "Write({worktree}/**)"]) with
        {
            ClientRoot = _clientRoot,
            JobFolder = Path.Combine(_clientRoot, "jobs", "7"),
            WorktreeFolder = Path.Combine(_clientRoot, "jobs", "7", "worktree"),
        };
    }

    private string WriteRoleMcpFile()
    {
        string file = Path.Combine(_clientRoot, "verifier-mcp.json");
        File.WriteAllText(file, """{"mcpServers": {"tracker": {"command": "node", "args": ["server.js", "{jobFolder}"]}}}""");

        return file;
    }

    private static AgentRunRequest CreateRequest(string[] allowList, string[]? denyRules = null)
    {
        return new AgentRunRequest
        {
            ClientRoot = ClientRoot,
            WorktreeFolder = Worktree,
            JobFolder = JobFolder,
            CommonPrompt = "Common prompt.",
            Model = "gemini-4-hydrogen-low",
            AllowList = allowList,
            DenyRules = denyRules ?? [],
            TimeLimit = TimeSpan.FromMinutes(1),
        };
    }

    /// <summary>The rules of the recorded <c>/permissions</c> replies in <c>Fixtures/antigravity/permissions-*.json</c>.</summary>
    private static AntigravityPermissions RecordedRules()
    {
        string[] allow = ["Read", "Write({worktree}/**)", "Write({jobFolder}/spec.md)", "Bash(git -C {worktree} show:*)", "Bash(dotnet test)", "mcp__probe__echo_marker"];
        string[] deny = ["Read(C:/factory/client/secrets/**)", "Bash(git push:*)"];

        return AntigravityRules.Build(CreateRequest(allow, deny), StartFolder);
    }

    private static string Fixture(string name)
    {
        return File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "antigravity", name));
    }

    [Fact]
    public void BuildArguments_GivesTheStartLineWithTheAgentAndTheSettingsFile()
    {
        IReadOnlyList<string> arguments = AntigravityRunner.BuildArguments(CreateRequest(["Read"]), SettingsFile);

        Assert.Equal(["--output-format", "stream-json", "--model", "gemini-4-hydrogen-low", "--agent", AntigravityRunner.AgentName, "--settings", SettingsFile, "--disable-slash-commands", "-p"], arguments.Take(10));
        Assert.StartsWith("Do the work your role prompt describes.", arguments[10], StringComparison.Ordinal);
        Assert.Equal(11, arguments.Count);
    }

    [Fact]
    public void BuildCheckArguments_AsksForThePermissionsInJson()
    {
        Assert.Equal(["-p", "/permissions", "--output-format", "json", "--settings", SettingsFile], AntigravityRunner.BuildCheckArguments(SettingsFile));
    }

    [Fact]
    public void BuildSettings_SetsTheDefaultModeReviewAndTheRules()
    {
        AntigravityPermissions permissions = new(["read_file(*)", "command(regex:git status( [^;&|<>`$(){}\\r\\n]*)?)"], ["write_file(C:/factory/start)"]);

        JsonObject settings = JsonNode.Parse(AntigravityRunner.BuildSettings(permissions))!.AsObject();

        Assert.Equal(["agentMode", "toolPermission", "permissions"], settings.Select(pair => pair.Key));
        Assert.Equal(string.Empty, settings["agentMode"]!.GetValue<string>());
        Assert.Equal("request-review", settings["toolPermission"]!.GetValue<string>());
        Assert.Equal(permissions.Allow, settings["permissions"]!["allow"]!.AsArray().Select(rule => rule!.GetValue<string>()));
        Assert.Equal(permissions.Deny, settings["permissions"]!["deny"]!.AsArray().Select(rule => rule!.GetValue<string>()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildAgentFile_GivesTheFrontmatterAndTheRoleTextAsBody(bool inheritMcp)
    {
        string expected = "---\n"
            + "name: factory\n"
            + "description: The factory role of this run.\n"
            + "mainAgent: true\n"
            + "subagent: false\n"
            + $"inheritMcp: {(inheritMcp ? "true" : "false")}\n"
            + "inheritCustomizations: false\n"
            + "tools:\n"
            + "  - read_file\n"
            + "  - write_file\n"
            + "  - edit_file\n"
            + "  - run_command\n"
            + "---\n"
            + "\n"
            + "Role text.\nSecond line.";

        Assert.Equal(expected, AntigravityRunner.BuildAgentFile("Role text.\nSecond line.", inheritMcp));
    }

    [Fact]
    public void TranslateMcpServers_MapsLocalAndRemoteServers()
    {
        string claudeFile = """
            {"mcpServers": {
              "tracker": {"type": "stdio", "command": "node", "args": ["server.js", "C:/factory/client/jobs/7"], "env": {"A": "1"}, "cwd": "C:/factory/client"},
              "docs": {"type": "http", "url": "https://docs.invalid/mcp", "headers": {"X": "y"}},
              "plain": {"url": "https://plain.invalid/mcp"}
            }}
            """;

        JsonObject config = AntigravityRunner.TranslateMcpServers(claudeFile, "mcp.json");

        Assert.Equal(
            """{"mcpServers":{"tracker":{"command":"node","args":["server.js","C:/factory/client/jobs/7"],"env":{"A":"1"},"cwd":"C:/factory/client"},"docs":{"serverUrl":"https://docs.invalid/mcp","headers":{"X":"y"}},"plain":{"serverUrl":"https://plain.invalid/mcp"}}}""",
            config.ToJsonString());
    }

    [Theory]
    [InlineData("""{"mcpServers": {"tracker": {"type": "sse", "url": "https://docs.invalid/sse"}}}""", "tracker")]
    [InlineData("""{"mcpServers": {"tracker": {"args": ["server.js"]}}}""", "tracker")]
    [InlineData("""{"mcpServers": {"tracker": {"command": "node", "url": "https://docs.invalid/mcp"}}}""", "tracker")]
    [InlineData("""{"mcpServers": {"tracker": {"type": "http", "command": "node"}}}""", "tracker")]
    [InlineData("""{"mcpServers": {"tracker": {"command": "node", "alwaysAllow": ["a"]}}}""", "alwaysAllow")]
    [InlineData("""{"mcpServers": {"tracker": "node"}}""", "tracker")]
    [InlineData("""{"servers": {}}""", "mcpServers")]
    [InlineData("""{"mcpServers": {""", "valid JSON")]
    public void TranslateMcpServers_ServerAgyCannotRun_IsRefusedWithTheFileName(string claudeFile, string named)
    {
        ArgumentException refusal = Assert.Throws<ArgumentException>(() => AntigravityRunner.TranslateMcpServers(claudeFile, "verifier-mcp.json"));

        Assert.Contains("verifier-mcp.json", refusal.Message, StringComparison.Ordinal);
        Assert.Contains(named, refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PrepareEnvironment_RemovesProviderKeysAndAgyAndGoogleVariables()
    {
        Dictionary<string, string?> environment = new(StringComparer.OrdinalIgnoreCase)
        {
            ["GEMINI_API_KEY"] = "secret",
            ["GOOGLE_GEMINI_BASE_URL"] = "https://elsewhere.invalid",
            ["GOOGLE_CLOUD_PROJECT"] = "project",
            ["AGY_ADC_AUTH"] = "true",
            ["ANTIGRAVITY_HOME"] = "elsewhere",
            ["ANTHROPIC_API_KEY"] = "secret",
            ["AWS_SESSION_TOKEN"] = "secret",
            ["PATH"] = "C:/bin",
            ["USERPROFILE"] = "C:/Users/someone",
        };

        AntigravityRunner.PrepareEnvironment(environment);

        Assert.Equal(["PATH", "USERPROFILE"], environment.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void FindPermissionProblem_RecordedReplyWithTheRunsRules_FindsNone()
    {
        Assert.Null(AntigravityRunner.FindPermissionProblem(Fixture("permissions-clean.json"), RecordedRules()));
    }

    [Theory]
    [InlineData("permissions-project-allow.json", "'command(git status)'", "'project'")]
    [InlineData("permissions-shared-allow.json", "'write_file(C:/factory/notes)'", "'shared'")]
    [InlineData("permissions-extra-rule.json", "'command(*)'", "do not hold")]
    [InlineData("permissions-missing-rule.json", "'read_file(C:/factory/client/secrets)'", "does not show")]
    public void FindPermissionProblem_RuleOutsideTheRunsRules_NamesIt(string fixture, string rule, string reason)
    {
        string? problem = AntigravityRunner.FindPermissionProblem(Fixture(fixture), RecordedRules());

        Assert.NotNull(problem);
        Assert.Contains(rule, problem, StringComparison.Ordinal);
        Assert.Contains(reason, problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Error: --settings must be a JSON object of settings.json keys")]
    [InlineData("""{"conversation_id":"","status":"ERROR","error":"Please sign in"}""")]
    [InlineData("""{"command":{"data":{"permissions":[]}}}""")]
    [InlineData("""{"command":{"data":{"permissions":[{"scope":"global","allow":"read_file(*)"}]}}}""")]
    [InlineData("""{"command":{"data":{"permissions":[{"allow":["read_file(*)"]}]}}}""")]
    [InlineData("[1]")]
    public void FindPermissionProblem_UnreadableReply_RefusesTheStart(string reply)
    {
        string? problem = AntigravityRunner.FindPermissionProblem(reply, RecordedRules());

        Assert.NotNull(problem);
        Assert.Contains("no readable rule list", problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_AgyMissing_ReturnsFailedAndLeavesNoStartFolder()
    {
        RunResult result = await CreateRunner().RunAsync(CreateRunRequest());

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Contains("no-such-agy", result.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_startRoot));
    }

    [Fact]
    public async Task RunAsync_SettingsFile_IsRefusedForAgyAndStartsNothing()
    {
        AgentRunRequest request = CreateRunRequest() with { SettingsFile = Path.Combine(_clientRoot, "verifier-settings.json") };

        ArgumentException refusal = await Assert.ThrowsAsync<ArgumentException>(() => CreateRunner().RunAsync(request));

        Assert.Contains("agy cannot apply a Claude settings file", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("verifier-settings.json", refusal.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_startRoot));
    }

    [Theory]
    [InlineData("""{"mcpServers": {"personal": {"command": "node", "args": ["server.js"]}}}""")]
    [InlineData("""{"mcpServers": ["personal"]}""")]
    [InlineData("""{"mcpServers": {""")]
    [InlineData("[]")]
    public async Task RunAsync_GlobalMcpFileMayHoldAServer_RefusesARoleMcpFileWithTheGlobalFileName(string globalMcpText)
    {
        File.WriteAllText(_globalMcpFile, globalMcpText);
        AgentRunRequest request = CreateRunRequest() with { McpConfigFile = WriteRoleMcpFile() };

        ArgumentException refusal = await Assert.ThrowsAsync<ArgumentException>(() => CreateRunner().RunAsync(request));

        Assert.Contains(_globalMcpFile, refusal.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_startRoot));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"mcpServers": {}}""")]
    public async Task RunAsync_GlobalMcpFileWithoutServer_LetsARoleMcpFileReachTheStart(string? globalMcpText)
    {
        if (globalMcpText is not null)
        {
            File.WriteAllText(_globalMcpFile, globalMcpText);
        }

        RunResult result = await CreateRunner().RunAsync(CreateRunRequest() with { McpConfigFile = WriteRoleMcpFile() });

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Contains("no-such-agy", result.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_startRoot));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_CheckEndsWithAnError_ReturnsFailedWithItsExitCodeAndDeletesTheStartFolder()
    {
        PlayCheckReply("failed-start.err", 3);

        RunResult result = await CreateStubRunner().RunAsync(CreateRunRequest());

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Equal(3, result.ExitCode);
        Assert.Contains("no readable rule list", result.Message, StringComparison.Ordinal);
        Assert.Equal(_startRoot, Path.GetDirectoryName(ReadCapture().GetProperty("cwd").GetString()), StringComparer.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_startRoot));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_CheckAsksForSignIn_ReturnsLoginFailureAndDeletesTheStartFolder()
    {
        PlayCheckReply("permissions-sign-in.json", 1, "permissions-sign-in.err");

        RunResult result = await CreateStubRunner().RunAsync(CreateRunRequest());

        Assert.Equal(RunOutcome.LoginFailure, result.Outcome);
        Assert.Equal(1, result.ExitCode);
        Assert.True(File.Exists(_capturePath));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_startRoot));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_CheckTriesToStartAProcess_WindowsRefusesTheProcess()
    {
        PlayCheckReply("permissions-sign-in.json", 1, "permissions-sign-in.err");
        Environment.SetEnvironmentVariable("STUB_MODE", "try-child");

        await CreateStubRunner().RunAsync(CreateRunRequest());

        Assert.Equal("refused", File.ReadAllText(_capturePath + ".child-start"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_CheckShowsARuleWithSignInText_ReturnsFailedThatNamesTheRule()
    {
        PlayCheckReply("permissions-sign-in-rule.json", 0);

        RunResult result = await CreateStubRunner().RunAsync(CreateRunRequest());

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Contains("'command(echo authentication failed)'", result.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_startRoot));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_CheckShowsABadRuleListAndExitsNonZeroWithLimitText_ReturnsFailedThatNamesTheRule()
    {
        PlayCheckReply("permissions-sign-in-rule.json", 1, "weekly-limit.err");

        RunResult result = await CreateStubRunner().RunAsync(CreateRunRequest());

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Contains("'command(echo authentication failed)'", result.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_startRoot));
    }

    [SkippableFact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_StartRootGivenByItsShortName_StartsAgyInTheLongPath()
    {
        string longRoot = ToLongPath(Path.Combine(_root, "start folder with a long name"));
        string shortRoot = ToShortPath(longRoot);
        Skip.If(string.Equals(shortRoot, longRoot, StringComparison.OrdinalIgnoreCase), "The temp drive gives no short names, so no start folder can have one.");
        PlayCheckReply("failed-start.err", 3);

        await CreateStubRunner(shortRoot).RunAsync(CreateRunRequest());

        JsonElement capture = ReadCapture();
        string settingsFile = capture.GetProperty("args").EnumerateArray().Select(argument => argument.GetString()!).Last();
        Assert.Equal(longRoot, Path.GetDirectoryName(capture.GetProperty("cwd").GetString()), StringComparer.OrdinalIgnoreCase);
        Assert.StartsWith(longRoot + Path.DirectorySeparatorChar, settingsFile, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task DeleteStartFolderAsync_FileStaysLocked_ReportsTheFolderAndKeepsGoing()
    {
        string folder = Path.Combine(_startRoot, "factory-agy-locked");
        Directory.CreateDirectory(folder);
        using StringWriter log = new();

        using (new FileStream(Path.Combine(folder, "settings.json"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            await AntigravityRunner.DeleteStartFolderAsync(folder, log);
        }

        Assert.Contains(folder, log.ToString(), StringComparison.Ordinal);
        Assert.Contains("Delete it by hand", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task DeleteStartFolderAsync_LockEndsDuringTheRetries_DeletesTheFolderAndReportsNothing()
    {
        string folder = Path.Combine(_startRoot, "factory-agy-briefly-locked");
        Directory.CreateDirectory(folder);
        using StringWriter log = new();
        FileStream lockedFile = new(Path.Combine(folder, "settings.json"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        Task release = Task.Delay(TimeSpan.FromMilliseconds(300)).ContinueWith(_ => lockedFile.Dispose(), TaskScheduler.Default);

        await AntigravityRunner.DeleteStartFolderAsync(folder, log);
        await release;

        Assert.False(Directory.Exists(folder));
        Assert.Equal(string.Empty, log.ToString());
    }

    private static string ToShortPath(string path)
    {
        char[] buffer = new char[32768];
        uint length = GetShortPathName(path, buffer, (uint)buffer.Length);

        return length == 0 ? path : new string(buffer, 0, (int)length);
    }

    /// <summary>Creates the folder and returns its long form, so the test also holds on a machine whose temp folder has a short name.</summary>
    private static string ToLongPath(string path)
    {
        Directory.CreateDirectory(path);
        char[] buffer = new char[32768];
        uint length = GetLongPathName(path, buffer, (uint)buffer.Length);

        return length == 0 ? path : new string(buffer, 0, (int)length);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetShortPathNameW")]
    private static extern uint GetShortPathName(string lpszLongPath, [Out] char[] lpszShortPath, uint cchBuffer);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetLongPathNameW")]
    private static extern uint GetLongPathName(string lpszShortPath, [Out] char[] lpszLongPath, uint cchBuffer);
}
