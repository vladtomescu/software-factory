using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Factory.Engine.Clients;
using Factory.Engine.Processes;
using Xunit;

namespace Factory.Engine.Tests;

/// <summary>Runs the text-file client's real scripts on a scratch copy of the client.</summary>
[Trait("Category", "Slow")]
public sealed class TextFileClientTests : IDisposable
{
    private const string ConflictFile = "README.txt";
    private const string ConflictMarker = "<<<<<<<";
    private const string CommitMessage = "fix: change the readme";
    private const string DeliveryText = """{"commitMessage":"fix: change the readme","changeTitle":"Change the readme","changeDescription":"It changes the readme."}""";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-textfile-" + Guid.NewGuid().ToString("N"));
    private readonly string _clientFolder;
    private readonly string _jobFolder;
    private readonly string _worktree;
    private readonly string _repo;

    public TextFileClientTests()
    {
        _clientFolder = Path.Combine(_root, "client");
        _jobFolder = Path.Combine(_clientFolder, "jobs", "job-1");
        _worktree = Path.Combine(_jobFolder, "worktree");
        _repo = Path.Combine(_jobFolder, "repo");
        CopyFolder(TestRepo.FindClientFolder(), _clientFolder);
        Directory.CreateDirectory(_jobFolder);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root))
        {
            return;
        }

        foreach (string file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_root, recursive: true);
    }

    private static void CopyFolder(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        }

        foreach (string folder in Directory.GetDirectories(source))
        {
            CopyFolder(folder, Path.Combine(target, Path.GetFileName(folder)));
        }
    }

    private ClientScripts Scripts()
    {
        return new ClientScripts(ClientConfig.Load(_clientFolder));
    }

    private static async Task<(int ExitCode, string Output)> RunGitAsync(string folder, params string[] arguments)
    {
        ProcessStartInfo startInfo = new("git");
        startInfo.ArgumentList.Add("-C");
        startInfo.ArgumentList.Add(folder);
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using CancellationTokenSource bound = new(Bound);
        ChildProcessResult result = await ChildProcess.RunAsync(startInfo, killOnClose: true, bound.Token);

        return (result.ExitCode, Encoding.UTF8.GetString(result.Stdout).Trim());
    }

    private static async Task<string> GitAsync(string folder, params string[] arguments)
    {
        (int exitCode, string output) = await RunGitAsync(folder, arguments);
        Assert.True(exitCode == 0, $"git {string.Join(' ', arguments)} exited with {exitCode}: {output}");

        return output;
    }

    /// <summary>Both the job and the target branch change one file, so the next Sync conflicts.</summary>
    private async Task<ClientScripts> PrepareConflictAsync()
    {
        ClientScripts scripts = Scripts();
        Assert.Equal(ScriptOutcome.Success, (await scripts.PrepareAsync(_jobFolder).WaitAsync(Bound)).Outcome);
        File.WriteAllText(Path.Combine(_jobFolder, "delivery.json"), DeliveryText);
        File.WriteAllText(Path.Combine(_worktree, ConflictFile), "from the job\n");
        File.WriteAllText(Path.Combine(_repo, ConflictFile), "from the target\n");
        await GitAsync(_repo, "add", "-A");
        await GitAsync(_repo, "commit", "-q", "-m", "chore: move the target");

        return scripts;
    }

    [Fact]
    public void Load_TextFileClient_IsAccepted()
    {
        ClientConfig config = ClientConfig.Load(_clientFolder);

        Assert.All(ClientConfig.RequiredRoles, role => Assert.Contains(role, config.AllowLists.Keys));
        Assert.Equal(1, config.Concurrency);
    }

    [Fact]
    public async Task Tickets_TextFileClient_ListsTicketsAsJson()
    {
        ScriptResult result = await Scripts().TicketsAsync(null).WaitAsync(Bound);

        Assert.Equal(ScriptOutcome.Success, result.Outcome);
        Assert.Null(result.JsonError);
        Assert.Equal(JsonValueKind.Array, result.Json!.Value.ValueKind);
    }

    [Fact]
    public async Task Tickets_NoTickets_PrintsAnEmptyList()
    {
        foreach (string ticket in Directory.GetFiles(Path.Combine(_clientFolder, "tickets")))
        {
            File.Delete(ticket);
        }

        ScriptResult result = await Scripts().TicketsAsync(null).WaitAsync(Bound);

        Assert.Equal(ScriptOutcome.Success, result.Outcome);
        Assert.Equal("[]", result.Stdout.Trim());
    }

    [Fact]
    public async Task Tickets_OneTicket_StaysAList()
    {
        foreach (string ticket in Directory.GetFiles(Path.Combine(_clientFolder, "tickets")).Skip(1))
        {
            File.Delete(ticket);
        }

        ScriptResult result = await Scripts().TicketsAsync(null).WaitAsync(Bound);

        Assert.Equal(JsonValueKind.Array, result.Json!.Value.ValueKind);
        Assert.Equal(1, result.Json!.Value.GetArrayLength());
    }

    [Fact]
    public void Common_RequiresPowerShellSeven()
    {
        Assert.Equal("#Requires -Version 7", File.ReadLines(Path.Combine(_clientFolder, "scripts", "common.ps1")).First());
    }

    [Fact]
    public async Task Prepare_SecondRun_RebuildsTheScratchRepo()
    {
        ClientScripts scripts = Scripts();
        Assert.Equal(ScriptOutcome.Success, (await scripts.PrepareAsync(_jobFolder).WaitAsync(Bound)).Outcome);
        string leftover = Path.Combine(_worktree, "leftover.txt");
        File.WriteAllText(leftover, "from the run a stop ended\n");

        ScriptResult second = await scripts.PrepareAsync(_jobFolder).WaitAsync(Bound);

        Assert.True(second.Outcome == ScriptOutcome.Success, second.Stderr);
        Assert.Equal(_worktree, second.Json!.Value.GetProperty("worktree").GetString());
        Assert.False(File.Exists(leftover));
        Assert.Equal("job", await GitAsync(_worktree, "rev-parse", "--abbrev-ref", "HEAD"));
        Assert.Empty(await GitAsync(_worktree, "status", "--porcelain"));
    }

    [Theory]
    [InlineData("", "empty: bad.txt")]
    [InlineData("no newline", "no final newline: bad.txt")]
    [InlineData("ends with a carriage return\r", "no final newline: bad.txt")]
    public async Task Checks_BrokenTextFile_FailsAndNamesTheFile(string content, string expected)
    {
        ClientScripts scripts = Scripts();
        Assert.Equal(ScriptOutcome.Success, (await scripts.PrepareAsync(_jobFolder).WaitAsync(Bound)).Outcome);
        File.WriteAllText(Path.Combine(_worktree, "bad.txt"), content);

        ScriptResult result = await scripts.ChecksAsync(_jobFolder).WaitAsync(Bound);

        Assert.Equal(ScriptOutcome.Failure, result.Outcome);
        Assert.Equal("fail", result.Json!.Value.GetProperty("result").GetString());
        Assert.Equal(expected, result.Json!.Value.GetProperty("output").GetString());
        Assert.Empty(result.Json!.Value.GetProperty("protectedChanged").EnumerateArray());
    }

    [Theory]
    [InlineData("a line\n")]
    [InlineData("line one\r\nline two\r\n")]
    public async Task Checks_TextFileEndsWithANewline_PassesWithOk(string content)
    {
        ClientScripts scripts = Scripts();
        Assert.Equal(ScriptOutcome.Success, (await scripts.PrepareAsync(_jobFolder).WaitAsync(Bound)).Outcome);
        File.WriteAllText(Path.Combine(_worktree, "good.txt"), content);

        ScriptResult result = await scripts.ChecksAsync(_jobFolder).WaitAsync(Bound);

        Assert.True(result.Outcome == ScriptOutcome.Success, result.Stdout + result.Stderr);
        Assert.Equal("pass", result.Json!.Value.GetProperty("result").GetString());
        Assert.Equal("ok", result.Json!.Value.GetProperty("output").GetString());
    }

    [Fact]
    public async Task Sync_Conflict_LeavesTheMarkersForTheBuilder()
    {
        ClientScripts scripts = await PrepareConflictAsync();

        ScriptResult result = await scripts.DeliverAsync(_jobFolder, DeliverStep.Sync).WaitAsync(Bound);

        Assert.Equal(ScriptOutcome.Failure, result.Outcome);
        Assert.Equal(ConflictFile, result.Json!.Value.GetProperty("conflicts")[0].GetString());
        Assert.Contains(ConflictMarker, File.ReadAllText(Path.Combine(_worktree, ConflictFile)));
    }

    [Fact]
    public async Task Sync_MarkersStillThere_FailsAgainAndNamesTheFile()
    {
        ClientScripts scripts = await PrepareConflictAsync();
        await scripts.DeliverAsync(_jobFolder, DeliverStep.Sync).WaitAsync(Bound);

        ScriptResult result = await scripts.DeliverAsync(_jobFolder, DeliverStep.Sync).WaitAsync(Bound);

        Assert.Equal(ScriptOutcome.Failure, result.Outcome);
        Assert.Equal(ConflictFile, result.Json!.Value.GetProperty("conflicts")[0].GetString());
        Assert.Contains(ConflictMarker, File.ReadAllText(Path.Combine(_worktree, ConflictFile)));
    }

    [Fact]
    public async Task Sync_BuilderRemovedTheMarkers_FinishesTheRebaseWithOneCommit()
    {
        ClientScripts scripts = await PrepareConflictAsync();
        await scripts.DeliverAsync(_jobFolder, DeliverStep.Sync).WaitAsync(Bound);
        File.WriteAllText(Path.Combine(_worktree, ConflictFile), "from both\n");

        ScriptResult gate = await scripts.ChecksAsync(_jobFolder).WaitAsync(Bound);
        ScriptResult result = await scripts.DeliverAsync(_jobFolder, DeliverStep.Sync).WaitAsync(Bound);

        Assert.Equal(ScriptOutcome.Success, gate.Outcome);
        Assert.True(result.Outcome == ScriptOutcome.Success, result.Stderr);
        Assert.Equal("job", await GitAsync(_worktree, "rev-parse", "--abbrev-ref", "HEAD"));
        Assert.Equal("1", await GitAsync(_worktree, "rev-list", "--count", "main..HEAD"));
        Assert.Equal(CommitMessage, await GitAsync(_worktree, "log", "-1", "--format=%s"));
        Assert.Equal("from both", await GitAsync(_worktree, "show", $"HEAD:{ConflictFile}"));
        Assert.Empty(await GitAsync(_worktree, "status", "--porcelain"));
        Assert.Equal(0, (await RunGitAsync(_worktree, "merge-base", "--is-ancestor", "main", "HEAD")).ExitCode);
    }
}
