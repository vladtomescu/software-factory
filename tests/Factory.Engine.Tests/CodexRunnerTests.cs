using System.Text.Json;
using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

[Collection("Environment variables")]
public sealed class CodexRunnerTests : IDisposable
{
    private static readonly string[] ChangedVariables = ["OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_HOME", "STUB_CAPTURE", "STUB_MODE", "STUB_REPLY_FILE", "STUB_EXIT_CODE"];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-codex-" + Guid.NewGuid().ToString("N"));
    private readonly string _clientRoot;
    private readonly string _worktree;
    private readonly string _jobFolder;
    private readonly string _capturePath;
    private readonly Dictionary<string, string?> _savedVariables = [];

    public CodexRunnerTests()
    {
        _clientRoot = Path.Combine(_root, "client");
        _worktree = Path.Combine(_root, "client", "jobs", "j1", "worktree");
        _jobFolder = Path.Combine(_root, "client", "jobs", "j1");
        _capturePath = Path.Combine(_root, "capture.json");
        Directory.CreateDirectory(_worktree);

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
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private AgentRunRequest CreateRequest(string[]? allowList = null, string[]? denyRules = null)
    {
        return new AgentRunRequest
        {
            ClientRoot = _clientRoot,
            WorktreeFolder = _worktree,
            JobFolder = _jobFolder,
            CommonPrompt = "Common prompt.",
            Model = "gpt-6-luna",
            AllowList = allowList ?? ["Read", "Write({worktree}/**)", "Edit({worktree}/**)", "Write({jobFolder}/build.md)", "Bash({worktree}/tests/check.sh)"],
            DenyRules = denyRules ?? [],
            TimeLimit = TimeSpan.FromMinutes(1),
        };
    }

    [Fact]
    public void BuildArguments_TextFileBuilder_GivesTheMeasuredStartLine()
    {
        IReadOnlyList<string> arguments = CodexRunner.BuildArguments(CreateRequest(), "Role \"text\"\nline two");

        string[] expected =
        [
            "exec", "--json", "--skip-git-repo-check", "--ignore-user-config", "--ephemeral",
            "-m", "gpt-6-luna",
            "-c", "approval_policy=\"never\"",
            "--sandbox", "workspace-write",
            "-c", "windows.sandbox=\"unelevated\"",
            "-c", "developer_instructions=\"Role \\\"text\\\"\\nline two\"",
            "-C", _worktree,
            "--add-dir", _jobFolder,
            $"Do the work your role prompt describes. Job folder: {_jobFolder}. Worktree: {_worktree}.",
        ];
        Assert.Equal(expected, arguments);
    }

    [Fact]
    public void BuildArguments_WriteRuleOutsideTheRoots_AddsItsFolder()
    {
        IReadOnlyList<string> arguments = CodexRunner.BuildArguments(CreateRequest(["Read", "Write({jobFolder}/findings.md)", "Write(knowledge/**)"]), "Role.");

        int extra = arguments.ToList().LastIndexOf("--add-dir");
        Assert.Equal(CodexRunner.ToRealPath(Path.Combine(_clientRoot, "knowledge")), arguments[extra + 1]);
        Assert.Equal(2, arguments.Count(argument => argument == "--add-dir"));
    }

    [Theory]
    [InlineData("Bash(git push:*)")]
    [InlineData("Read(//w/secrets/**)")]
    [InlineData("Edit(src/**)")]
    [InlineData("mcp__codex_apps__pets")]
    public void BuildArguments_DenyRuleCodexCannotEnforce_RefusesTheStart(string rule)
    {
        Assert.Throws<ArgumentException>(() => CodexRunner.BuildArguments(CreateRequest(denyRules: [rule]), "Role."));
    }

    [Fact]
    public void BuildArguments_DenyRuleOnAnUnloadedServer_IsAccepted()
    {
        IReadOnlyList<string> arguments = CodexRunner.BuildArguments(CreateRequest(denyRules: ["mcp__gitlab__merge"]), "Role.");

        Assert.Equal("exec", arguments[0]);
    }

    [Fact]
    public void BuildArguments_RoleMcpOrSettingsFile_RefusesTheStart()
    {
        Assert.Throws<ArgumentException>(() => CodexRunner.BuildArguments(CreateRequest() with { McpConfigFile = "mcp.json" }, "Role."));
        Assert.Throws<ArgumentException>(() => CodexRunner.BuildArguments(CreateRequest() with { SettingsFile = "settings.json" }, "Role."));
    }

    [Fact]
    public void BuildArguments_AllowRuleTheGuardRefuses_Throws()
    {
        Assert.Throws<ArgumentException>(() => CodexRunner.BuildArguments(CreateRequest(["Bash(*)"]), "Role."));
    }

    [Fact]
    public void ToRealPath_SubstDrive_ReturnsTheTargetFolder()
    {
        static string? Targets(string drive) => drive switch
        {
            "W:" => @"\??\D:\User\Work",
            "D:" => @"\Device\HarddiskVolume3",
            _ => null,
        };

        Assert.Equal(@"D:\User\Work\Temp\job", CodexRunner.ToRealPath(@"W:\Temp\job", Targets));
        Assert.Equal(@"D:\User\Work\Temp\job", CodexRunner.ToRealPath("D:\\User\\Work\\Temp\\job", Targets));
        Assert.Equal("relative/path", CodexRunner.ToRealPath("relative/path", Targets));
    }

    [Fact]
    public void ToTomlString_ControlAndQuoteCharacters_AreEscaped()
    {
        Assert.Equal("\"a\\\\b \\\"c\\\" \\t\\r\\n\\u0001 é\"", CodexRunner.ToTomlString("a\\b \"c\" \t\r\n\u0001 é"));
    }

    [Fact]
    public void ResolveLaunch_NpmShim_StartsNodeWithTheScript()
    {
        (string fileName, string[] arguments) = CodexRunner.ResolveLaunch(@"C:\npm\codex.cmd", null);

        Assert.Equal("node", fileName);
        Assert.Equal([Path.Combine(@"C:\npm", "node_modules/@openai/codex/bin/codex.js")], arguments);
        Assert.Equal((@"C:\bin\codex.exe", Array.Empty<string>()), CodexRunner.ResolveLaunch(@"C:\bin\codex.exe", null));
    }

    [Fact]
    public void PrepareEnvironment_RemovesCodexOpenAiAndProviderKeyVariables_AndPutsPowerShellFirst()
    {
        string folder = Path.Combine(_root, "pwsh7");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "pwsh.exe"), string.Empty);
        string storeFolder = @"C:\Users\x\AppData\Local\Microsoft\WindowsApps";
        Dictionary<string, string?> environment = new(StringComparer.OrdinalIgnoreCase)
        {
            ["OPENAI_API_KEY"] = "secret",
            ["CODEX_HOME"] = "elsewhere",
            ["ANTHROPIC_API_KEY"] = "secret",
            ["OPENROUTER_API_KEY"] = "secret",
            ["AWS_SESSION_TOKEN"] = "secret",
            ["Path"] = storeFolder + Path.PathSeparator + folder,
            ["KEEP"] = "1",
        };

        CodexRunner.PrepareEnvironment(environment);

        Assert.False(environment.ContainsKey("OPENAI_API_KEY"));
        Assert.False(environment.ContainsKey("CODEX_HOME"));
        Assert.False(environment.ContainsKey("ANTHROPIC_API_KEY"));
        Assert.False(environment.ContainsKey("OPENROUTER_API_KEY"));
        Assert.False(environment.ContainsKey("AWS_SESSION_TOKEN"));
        Assert.Equal("1", environment["KEEP"]);
        Assert.StartsWith(folder + Path.PathSeparator, environment["Path"]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunAsync_StubPlaysARecordedReply_ReadsItAndCleansTheChild()
    {
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "secret-value");
        Environment.SetEnvironmentVariable("CODEX_HOME", Path.Combine(_root, "home"));
        Environment.SetEnvironmentVariable("STUB_REPLY_FILE", Path.Combine(AppContext.BaseDirectory, "Fixtures", "codex", "01-basic.jsonl"));

        RunResult result = await new CodexRunner(TestProcesses.StubPath).RunAsync(CreateRequest());

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Equal("00000000-0000-0000-0000-000000000104", result.SessionId);
        using JsonDocument capture = JsonDocument.Parse(File.ReadAllText(_capturePath));
        string[] variables = [.. capture.RootElement.GetProperty("variableNames").EnumerateArray().Select(name => name.GetString()!)];
        Assert.DoesNotContain(variables, name => name.StartsWith("OPENAI", StringComparison.OrdinalIgnoreCase) || name.StartsWith("CODEX", StringComparison.OrdinalIgnoreCase));
        Assert.True(capture.RootElement.GetProperty("stdinClosed").GetBoolean());
        Assert.Equal("exec", capture.RootElement.GetProperty("args")[0].GetString());
    }
}
