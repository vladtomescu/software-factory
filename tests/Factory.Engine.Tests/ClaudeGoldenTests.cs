using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Engine.Clients;
using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

/// <summary>Proves that the Claude arguments and the whole system prompt of every role stay as they were before the runner seam became neutral. The fixtures were recorded from that build.</summary>
/// <remarks>Line endings are compared as LF, because git may check a prompt file out with CRLF. Temporary paths and random file names are replaced with fixed markers.</remarks>
[Collection("Environment variables")]
[Trait("Category", "Slow")]
public sealed partial class ClaudeGoldenTests : IDisposable
{
    private static readonly string GoldenFolder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-golden");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-golden-" + Guid.NewGuid().ToString("N"));
    private readonly string _capturePath;
    private readonly string? _savedCapture;

    public ClaudeGoldenTests()
    {
        _capturePath = Path.Combine(_root, "capture.json");
        Directory.CreateDirectory(Path.Combine(_root, "client"));
        Directory.CreateDirectory(Path.Combine(_root, "work tree"));
        Directory.CreateDirectory(Path.Combine(_root, "job folder"));
        _savedCapture = Environment.GetEnvironmentVariable("STUB_CAPTURE");
        Environment.SetEnvironmentVariable("STUB_CAPTURE", _capturePath);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("STUB_CAPTURE", _savedCapture);
        TestProcesses.Stop(_capturePath + ".pid");
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    public static TheoryData<string> Roles => [.. ClientConfig.RequiredRoles];

    [Theory]
    [MemberData(nameof(Roles))]
    public async Task RunAsync_EveryRole_SendsTheRecordedArgumentsAndPrompt(string role)
    {
        string clientFolder = Path.Combine(_root, "client");
        string mcpFile = Path.Combine(clientFolder, "mcp.json");
        string settingsFile = Path.Combine(clientFolder, "settings.json");
        File.WriteAllText(mcpFile, "{\"mcpServers\":{\"files\":{\"command\":\"{worktree}\"}}}");
        File.WriteAllText(settingsFile, "{\"hooks\":{}}");
        AgentRunRequest request = new()
        {
            ClientRoot = clientFolder,
            WorktreeFolder = Path.Combine(_root, "work tree"),
            JobFolder = Path.Combine(_root, "job folder"),
            CommonPrompt = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "agents", role + ".md")),
            ClientAddition = $"Client addition for {role}.\n",
            Model = "sonnet",
            AllowList = ["Read", "Write({worktree}/**)", "Edit({jobFolder}/out.md)", "Bash(dotnet test:*)", "mcp__files__read"],
            DenyRules = ["Bash(git push:*)", "Edit(C:/secrets/**)"],
            TaskNote = "Round 2.",
            McpConfigFile = mcpFile,
            SettingsFile = settingsFile,
            TimeLimit = TimeSpan.FromMinutes(1),
        };

        await new ClaudeRunner(TestProcesses.StubPath).RunAsync(request);

        using JsonDocument capture = JsonDocument.Parse(File.ReadAllText(_capturePath));
        string[] arguments = capture.RootElement.GetProperty("args").EnumerateArray().Select(argument => Normalize(argument.GetString()!)).ToArray();
        string systemPrompt = Normalize(capture.RootElement.GetProperty("systemPrompt").GetString()!);

        using JsonDocument golden = JsonDocument.Parse(File.ReadAllText(Path.Combine(GoldenFolder, role + ".json")));
        Assert.Equal(golden.RootElement.GetProperty("args").EnumerateArray().Select(argument => argument.GetString()!).ToArray(), arguments);
        Assert.Equal(golden.RootElement.GetProperty("systemPrompt").GetString(), systemPrompt);
    }

    private string Normalize(string text)
    {
        string normalized = text
            .Replace(_root, "<root>", StringComparison.OrdinalIgnoreCase)
            .Replace(_root.Replace('\\', '/'), "<root>", StringComparison.OrdinalIgnoreCase)
            .ReplaceLineEndings("\n");

        return RandomName().Replace(normalized, "<guid>");
    }

    [GeneratedRegex("[0-9a-f]{32}")]
    private static partial Regex RandomName();
}
