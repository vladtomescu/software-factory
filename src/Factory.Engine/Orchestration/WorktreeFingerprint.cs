using Factory.Engine.Processes;

namespace Factory.Engine.Orchestration;

/// <summary>A fingerprint of the worktree's content, or why git could not take it. <see cref="Fingerprint"/> is empty when <see cref="Error"/> is set.</summary>
public sealed record FingerprintResult(string Fingerprint, string? Error);

/// <summary>The worktree compared with a stored fingerprint. <see cref="Difference"/> names the changed paths, and it is null when nothing changed. <see cref="Error"/> says why git could not take the fingerprint.</summary>
public sealed record FingerprintCheck(string Fingerprint, string? Difference, string? Error);

/// <summary>Takes and compares fingerprints of a worktree's content: the tracked files and the untracked files that git does not ignore, as they stand.</summary>
/// <remarks>The fingerprint is a git tree id. Git stages the worktree into a copy of its index and writes that tree. The real index, <c>HEAD</c> and every ref stay as they are. The copy keeps the index's file times, so git reads only the files that changed. Git writes the new file contents and the tree into the repo's object store as loose objects.</remarks>
public static class WorktreeFingerprint
{
    /// <summary>The most paths a difference names. It counts the rest.</summary>
    public const int MaxNamedPaths = 10;

    /// <summary>Takes the worktree's fingerprint. It works during an open merge with conflicts: the copy takes each conflicted file as it stands.</summary>
    public static async Task<FingerprintResult> TakeAsync(string worktree, CancellationToken cancellationToken = default)
    {
        // A job's worktree is a linked worktree, so its index lives in the main repo's git folder.
        (string indexPath, string? pathError) = await Git.RunAsync(worktree, ["rev-parse", "--git-path", "index"], cancellationToken);
        if (pathError is not null)
        {
            return new FingerprintResult(string.Empty, pathError);
        }

        string realIndex = Path.Combine(worktree, indexPath.Trim());
        string indexCopy = Path.Combine(Path.GetTempPath(), $"factory-index-{Guid.NewGuid():N}");
        try
        {
            File.Copy(realIndex, indexCopy);
            (_, string? addError) = await Git.RunAsync(worktree, ["add", "-A"], cancellationToken, indexFile: indexCopy);
            if (addError is not null)
            {
                return new FingerprintResult(string.Empty, addError);
            }

            (string tree, string? treeError) = await Git.RunAsync(worktree, ["write-tree"], cancellationToken, indexFile: indexCopy);

            return treeError is null ? new FingerprintResult(tree.Trim(), null) : new FingerprintResult(string.Empty, treeError);
        }
        catch (IOException ex)
        {
            return new FingerprintResult(string.Empty, $"The engine could not copy the index {realIndex}: {ex.Message}");
        }
        finally
        {
            File.Delete(indexCopy);
        }
    }

    /// <summary>Takes the worktree's fingerprint and names the paths that differ from <paramref name="stored"/>. Two different fingerprints always mean a change, so a list git cannot read still counts as one.</summary>
    public static async Task<FingerprintCheck> CompareAsync(string worktree, string stored, CancellationToken cancellationToken = default)
    {
        FingerprintResult now = await TakeAsync(worktree, cancellationToken);
        if (now.Error is not null)
        {
            return new FingerprintCheck(string.Empty, null, now.Error);
        }

        if (now.Fingerprint == stored)
        {
            return new FingerprintCheck(now.Fingerprint, null, null);
        }

        (string output, string? listError) = await Git.RunAsync(worktree, ["diff-tree", "-r", "--name-only", "-z", stored, now.Fingerprint], cancellationToken);
        string difference = listError is null ? NamePaths(output.Split('\0', StringSplitOptions.RemoveEmptyEntries)) : $"paths git could not list ({listError})";

        return new FingerprintCheck(now.Fingerprint, difference, null);
    }

    private static string NamePaths(string[] paths)
    {
        string named = string.Join(", ", paths.Take(MaxNamedPaths));

        return paths.Length > MaxNamedPaths ? $"{named} and {paths.Length - MaxNamedPaths} more" : named;
    }
}
