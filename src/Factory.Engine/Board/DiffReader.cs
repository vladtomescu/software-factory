using Factory.Engine.Orchestration;

namespace Factory.Engine.Board;

/// <summary>A job's diff as the You station shows it. <see cref="Error"/> says why git could not read it, and the text is then empty.</summary>
public sealed record JobDiff(string Text, bool IsTruncated, string? Error);

/// <summary>Reads a job's diff from its worktree. It uses the same rule as <see cref="ChangedPaths.ReadAsync"/>, so the diff and the protected-path check see the same paths, except during an open merge: the diff then also shows what the target brings in.</summary>
public static class DiffReader
{
    /// <summary>The most text the board sends to a browser. A longer diff ends at a line break and reports itself as truncated.</summary>
    public const int MaxCharacters = 2_000_000;

    private const int GitNoIndexFoundDifferences = 1;
    private const string NoFile = "/dev/null";

    private static readonly string[] DiffCommand = ["-c", "core.quotepath=off", "diff", "--no-color", "--no-ext-diff"];

    /// <summary>Returns what differs between the point where the branch left its target and the worktree as it stands: commits, uncommitted edits and new files. A target that moved adds nothing.</summary>
    public static async Task<JobDiff> ReadAsync(string worktree, string target, CancellationToken cancellationToken = default, int maxCharacters = MaxCharacters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worktree);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);

        (string mergeBase, string? baseError) = await ChangedPaths.RunGitAsync(worktree, ["merge-base", target, "HEAD"], cancellationToken);
        if (baseError is not null)
        {
            return Failed(baseError);
        }

        (string text, string? trackedError) = await ChangedPaths.RunGitAsync(worktree, [.. DiffCommand, mergeBase.Trim()], cancellationToken);
        if (trackedError is not null)
        {
            return Failed(trackedError);
        }

        (string created, string? createdError) = await ChangedPaths.RunGitAsync(worktree, ["ls-files", "--others", "--exclude-standard", "-z"], cancellationToken);
        if (createdError is not null)
        {
            return Failed(createdError);
        }

        foreach (string path in created.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (text.Length > maxCharacters)
            {
                break;
            }

            // A new folder that is a repo of its own has no file diff, so its name stands in.
            if (path.EndsWith('/'))
            {
                text += $"diff --git a/{path} b/{path}\nnew folder with its own repo\n";
                continue;
            }

            (string added, string? addedError) = await ChangedPaths.RunGitAsync(worktree, [.. DiffCommand, "--no-index", "--", NoFile, path], cancellationToken, GitNoIndexFoundDifferences);
            if (addedError is not null)
            {
                return Failed(addedError);
            }

            text += added;
        }

        return Limit(text, maxCharacters);
    }

    private static JobDiff Limit(string text, int maxCharacters)
    {
        if (text.Length <= maxCharacters)
        {
            return new JobDiff(text, false, null);
        }

        int lastBreak = text.LastIndexOf('\n', maxCharacters - 1);

        return new JobDiff(text[..(lastBreak + 1)], true, null);
    }

    private static JobDiff Failed(string error)
    {
        return new JobDiff(string.Empty, false, error);
    }
}
