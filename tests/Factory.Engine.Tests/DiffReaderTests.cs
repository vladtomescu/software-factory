using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Factory.Engine.Board;
using Factory.Engine.Jobs;
using Factory.Engine.Processes;
using Xunit;

namespace Factory.Engine.Tests;

/// <summary>Reads diffs from a real scratch repo, on a job branch that left <c>main</c>.</summary>
[Trait("Category", "Slow")]
public sealed class DiffReaderTests : IDisposable, IClassFixture<BoardWebFactory>
{
    private const string Target = "main";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private readonly BoardWebFactory _board;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-diff-" + Guid.NewGuid().ToString("N"));
    private readonly string _worktree;

    public DiffReaderTests(BoardWebFactory board)
    {
        _board = board;
        _worktree = Path.Combine(_root, "worktree");
        Directory.CreateDirectory(_worktree);
        Git("init", "-q", "-b", Target);
        Write("code.txt", "first\nsecond\n");
        Write("other.txt", "other\n");
        Commit("seed");
        Git("checkout", "-q", "-b", "job");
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

    [Fact]
    public async Task ReadAsync_CommitEditAndNewFile_ShowsAllThree()
    {
        Write("code.txt", "first\ncommitted\n");
        Commit("job commit");
        Write("other.txt", "edited\n");
        Write("new folder/added file.txt", "brand new\n");

        JobDiff diff = await ReadAsync();

        Assert.Null(diff.Error);
        Assert.False(diff.IsTruncated);
        Assert.Contains("diff --git a/code.txt b/code.txt", diff.Text);
        Assert.Contains("+committed", diff.Text);
        Assert.Contains("-second", diff.Text);
        Assert.Contains("+edited", diff.Text);
        Assert.Contains("added file.txt", diff.Text);
        Assert.Contains("+brand new", diff.Text);
    }

    [Fact]
    public async Task ReadAsync_TargetMovedAfterTheBranchLeft_AddsNothingFromTheTarget()
    {
        Write("code.txt", "first\nfrom the job\n");
        Commit("job commit");
        Git("checkout", "-q", Target);
        Write("target-only.txt", "from the target\n");
        Commit("target moved");
        Git("checkout", "-q", "job");

        JobDiff diff = await ReadAsync();

        Assert.Contains("+from the job", diff.Text);
        Assert.DoesNotContain("target-only.txt", diff.Text);
        Assert.DoesNotContain("from the target", diff.Text);
    }

    [Fact]
    public async Task ReadAsync_NothingChanged_ReturnsEmptyText()
    {
        JobDiff diff = await ReadAsync();

        Assert.Null(diff.Error);
        Assert.Equal(string.Empty, diff.Text);
    }

    [Fact]
    public async Task ReadAsync_NewFileNameStartsWithDash_ReadsItAsAFile()
    {
        Write("-dash.txt", "dashed\n");

        JobDiff diff = await ReadAsync();

        Assert.Null(diff.Error);
        Assert.Contains("+dashed", diff.Text);
    }

    [Fact]
    public async Task ReadAsync_IgnoredFile_StaysOut()
    {
        Write(".gitignore", "secret.txt\n");
        Write("secret.txt", "hidden\n");

        JobDiff diff = await ReadAsync();

        Assert.Contains(".gitignore", diff.Text);
        Assert.DoesNotContain("hidden", diff.Text);
    }

    [Fact]
    public async Task ReadAsync_UnknownTarget_ReturnsTheError()
    {
        JobDiff diff = await DiffReader.ReadAsync(_worktree, "no-such-branch").WaitAsync(Bound);

        Assert.NotNull(diff.Error);
        Assert.Contains("merge-base", diff.Error);
        Assert.Equal(string.Empty, diff.Text);
    }

    [Fact]
    public async Task ReadAsync_LongerThanTheLimit_EndsAtALineBreakAndSaysSo()
    {
        Write("code.txt", string.Concat(Enumerable.Repeat("a long line of text\n", 200)));

        JobDiff diff = await DiffReader.ReadAsync(_worktree, Target, CancellationToken.None, maxCharacters: 500).WaitAsync(Bound);

        Assert.True(diff.IsTruncated);
        Assert.True(diff.Text.Length <= 500);
        Assert.EndsWith("\n", diff.Text);
    }

    [Fact]
    public async Task GetDiff_JobHasWorktree_ReturnsTheDiff()
    {
        Write("code.txt", "first\nthrough the route\n");
        AddJob("diff-route", job => job with { WorktreeFolder = _worktree, TargetBranch = Target });
        using HttpClient client = _board.CreateClient();

        JobDiff? diff = await client.GetFromJsonAsync<JobDiff>("/api/jobs/diff-route/diff");

        Assert.NotNull(diff);
        Assert.Contains("+through the route", diff.Text);
    }

    [Fact]
    public async Task GetDiff_NoWorktreeOrGoneOrUnknownTarget_ReturnsConflictWithTheReason()
    {
        AddJob("diff-none", job => job);
        AddJob("diff-gone", job => job with { WorktreeFolder = Path.Combine(_root, "gone"), TargetBranch = Target });
        AddJob("diff-target", job => job with { WorktreeFolder = _worktree, TargetBranch = "no-such-branch" });
        using HttpClient client = _board.CreateClient();

        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync("/api/jobs/diff-none/diff")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync("/api/jobs/diff-gone/diff")).StatusCode);

        HttpResponseMessage unknown = await client.GetAsync("/api/jobs/diff-target/diff");
        Assert.Equal(HttpStatusCode.Conflict, unknown.StatusCode);
        Assert.Contains("merge-base", await unknown.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task GetDiff_UnknownJob_ReturnsNotFound()
    {
        using HttpClient client = _board.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/jobs/nope/diff")).StatusCode);
    }

    private Task<JobDiff> ReadAsync()
    {
        return DiffReader.ReadAsync(_worktree, Target).WaitAsync(Bound);
    }

    private void AddJob(string id, Func<JobRecord, JobRecord> change)
    {
        JobStore store = _board.Host.Store;
        store.SaveTicket(id, $"{id}: Title");
        store.Save(change(new JobRecord { Id = id, TicketId = id, TicketUrl = $"https://tracker.test/{id}", Station = Station.You }));
    }

    private void Write(string relativePath, string text)
    {
        string path = Path.Combine(_worktree, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private void Commit(string message)
    {
        Git("add", "-A");
        Git("-c", "user.name=Test", "-c", "user.email=test@test.invalid", "commit", "-q", "--no-verify", "-m", message);
    }

    private void Git(params string[] arguments)
    {
        ProcessStartInfo startInfo = new("git");
        startInfo.ArgumentList.Add("-C");
        startInfo.ArgumentList.Add(_worktree);
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using CancellationTokenSource bound = new(Bound);
        ChildProcessResult result = ChildProcess.RunAsync(startInfo, killOnClose: true, bound.Token).GetAwaiter().GetResult();
        Assert.True(result.ExitCode == 0, $"git {string.Join(' ', arguments)} exited with {result.ExitCode}: {System.Text.Encoding.UTF8.GetString(result.Stderr)}");
    }
}
