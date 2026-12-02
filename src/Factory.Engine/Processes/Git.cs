using System.Diagnostics;
using System.Text;

namespace Factory.Engine.Processes;

/// <summary>Runs git for the engine's reads: the paths a job changes, its diff, the project rules and the worktree's fingerprint.</summary>
internal static class Git
{
    /// <summary>Runs git in the worktree. An exit code above <paramref name="highestGoodExitCode"/> gives an error text. An <paramref name="indexFile"/> replaces the worktree's own index for this run.</summary>
    public static async Task<(string Output, string? Error)> RunAsync(string worktree, string[] arguments, CancellationToken cancellationToken, int highestGoodExitCode = 0, string? indexFile = null)
    {
        ProcessStartInfo startInfo = new("git");
        if (indexFile is not null)
        {
            startInfo.Environment["GIT_INDEX_FILE"] = indexFile;
        }

        startInfo.ArgumentList.Add("-C");
        startInfo.ArgumentList.Add(worktree);
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        ChildProcessResult result = await ChildProcess.RunAsync(startInfo, killOnClose: true, cancellationToken);
        if (result.StartFailure is not null)
        {
            return (string.Empty, result.StartFailure);
        }

        if (result.WasKilled)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return result.ExitCode >= 0 && result.ExitCode <= highestGoodExitCode
            ? (Encoding.UTF8.GetString(result.Stdout), null)
            : (string.Empty, $"git {arguments[0]} exited with code {result.ExitCode}: {Encoding.UTF8.GetString(result.Stderr).Trim()}");
    }

    /// <summary>Returns the commit where <c>HEAD</c> left the target, or why git could not tell.</summary>
    public static async Task<(string Commit, string? Error)> ReadMergeBaseAsync(string worktree, string target, CancellationToken cancellationToken)
    {
        (string output, string? error) = await RunAsync(worktree, ["merge-base", target, "HEAD"], cancellationToken);

        return (output.Trim(), error);
    }
}
