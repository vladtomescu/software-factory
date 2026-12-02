using Factory.Engine.Orchestration;
using Xunit;

namespace Factory.Engine.Tests;

/// <summary>Takes fingerprints of a real scratch repo.</summary>
[Trait("Category", "Slow")]
public sealed class WorktreeFingerprintTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-fingerprint-" + Guid.NewGuid().ToString("N"));
    private readonly string _repo;

    public WorktreeFingerprintTests()
    {
        _repo = Path.Combine(_root, "repo");
        TestGit.Init(_repo);
        File.WriteAllText(Path.Combine(_repo, ".gitignore"), "ignored.txt\n");
        File.WriteAllText(Path.Combine(_repo, "other.txt"), "other\n");
        TestGit.Commit(_repo, "ignore a file");
    }

    public void Dispose()
    {
        TestGit.DeleteFolder(_root);
    }

    private static async Task<string> TakeAsync(string worktree)
    {
        FingerprintResult result = await WorktreeFingerprint.TakeAsync(worktree).WaitAsync(Bound);
        Assert.Null(result.Error);
        Assert.NotEmpty(result.Fingerprint);

        return result.Fingerprint;
    }

    private static Task<FingerprintCheck> CompareAsync(string worktree, string stored)
    {
        return WorktreeFingerprint.CompareAsync(worktree, stored).WaitAsync(Bound);
    }

    [Theory]
    [InlineData("edit", "code.txt")]
    [InlineData("create", "new.txt")]
    [InlineData("delete", "other.txt")]
    public async Task CompareAsync_ChangedFile_NamesItsPath(string change, string path)
    {
        string before = await TakeAsync(_repo);
        switch (change)
        {
            case "edit":
                File.WriteAllText(Path.Combine(_repo, path), "changed\n");
                break;
            case "create":
                File.WriteAllText(Path.Combine(_repo, path), "new\n");
                break;
            default:
                File.Delete(Path.Combine(_repo, path));
                break;
        }

        FingerprintCheck check = await CompareAsync(_repo, before);

        Assert.Null(check.Error);
        Assert.Equal(path, check.Difference);
        Assert.NotEqual(before, check.Fingerprint);
        Assert.Equal(await TakeAsync(_repo), check.Fingerprint);
    }

    [Fact]
    public async Task CompareAsync_IgnoredFileOnly_FindsNoChange()
    {
        string before = await TakeAsync(_repo);
        File.WriteAllText(Path.Combine(_repo, "ignored.txt"), "noise\n");

        FingerprintCheck check = await CompareAsync(_repo, before);

        Assert.Equal(new FingerprintCheck(before, null, null), check);
    }

    [Fact]
    public async Task TakeAsync_ChangesAndStagedFiles_LeavesTheIndexHeadAndStatusAsTheyWere()
    {
        File.WriteAllText(Path.Combine(_repo, "code.txt"), "changed\n");
        File.WriteAllText(Path.Combine(_repo, "staged.txt"), "staged\n");
        TestGit.Run(_repo, "add", "staged.txt");
        File.WriteAllText(Path.Combine(_repo, "new.txt"), "new\n");
        string statusBefore = TestGit.Run(_repo, "status", "--porcelain");
        string headBefore = TestGit.Run(_repo, "rev-parse", "HEAD");
        string branchesBefore = TestGit.Run(_repo, "for-each-ref");
        string indexFile = Path.Combine(_repo, ".git", "index");
        byte[] indexBefore = File.ReadAllBytes(indexFile);

        await TakeAsync(_repo);

        Assert.Equal(indexBefore, File.ReadAllBytes(indexFile));
        Assert.Equal(headBefore, TestGit.Run(_repo, "rev-parse", "HEAD"));
        Assert.Equal(branchesBefore, TestGit.Run(_repo, "for-each-ref"));
        Assert.Equal(statusBefore, TestGit.Run(_repo, "status", "--porcelain"));
    }

    [Fact]
    public async Task TakeAsync_OpenMergeWithAConflict_TakesItAndSeesTheResolution()
    {
        TestGit.Run(_repo, "checkout", "-q", "-b", "job");
        File.WriteAllText(Path.Combine(_repo, "code.txt"), "the job's code\n");
        TestGit.Commit(_repo, "the job's commit");
        TestGit.Run(_repo, "checkout", "-q", TestGit.Target);
        File.WriteAllText(Path.Combine(_repo, "code.txt"), "the target's code\n");
        TestGit.Commit(_repo, "target moved");
        TestGit.Run(_repo, "checkout", "-q", "job");
        Assert.ThrowsAny<Exception>(() => TestGit.Run(_repo, "-c", "user.name=Test", "-c", "user.email=test@test.invalid", "merge", "--no-edit", TestGit.Target));
        TestGit.Run(_repo, "rev-parse", "--verify", "MERGE_HEAD");
        string before = await TakeAsync(_repo);

        File.WriteAllText(Path.Combine(_repo, "code.txt"), "both sides' code\n");
        FingerprintCheck check = await CompareAsync(_repo, before);

        Assert.Equal("code.txt", check.Difference);
        Assert.Contains("UU code.txt", TestGit.Run(_repo, "status", "--porcelain"));
    }

    [Fact]
    public async Task CompareAsync_LinkedWorktree_NamesTheChangedPath()
    {
        string linked = Path.Combine(_root, "linked");
        TestGit.Run(_repo, "worktree", "add", "-q", "-b", "job", linked);
        string before = await TakeAsync(linked);
        File.WriteAllText(Path.Combine(linked, "code.txt"), "changed\n");

        FingerprintCheck check = await CompareAsync(linked, before);

        Assert.Equal("code.txt", check.Difference);
    }

    [Fact]
    public async Task CompareAsync_ManyChangedPaths_NamesTenAndCountsTheRest()
    {
        string before = await TakeAsync(_repo);
        for (int index = 0; index < WorktreeFingerprint.MaxNamedPaths + 2; index++)
        {
            File.WriteAllText(Path.Combine(_repo, $"file-{index:00}.txt"), "new\n");
        }

        FingerprintCheck check = await CompareAsync(_repo, before);

        string[] named = [.. Enumerable.Range(0, WorktreeFingerprint.MaxNamedPaths).Select(index => $"file-{index:00}.txt")];
        Assert.Equal($"{string.Join(", ", named)} and 2 more", check.Difference);
    }

    [Fact]
    public async Task TakeAsync_FolderWithoutGit_GivesTheGitError()
    {
        string plain = Path.Combine(_root, "plain");
        Directory.CreateDirectory(plain);

        FingerprintResult result = await WorktreeFingerprint.TakeAsync(plain).WaitAsync(Bound);

        Assert.Empty(result.Fingerprint);
        Assert.Contains("git", result.Error);
    }
}
