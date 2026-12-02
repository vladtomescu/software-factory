using System.Diagnostics;
using System.Text;
using Factory.Engine.Processes;
using Xunit;

namespace Factory.Engine.Tests;

/// <summary>Builds scratch git repos for tests, and deletes them with their read-only object files.</summary>
internal static class TestGit
{
    public const string Target = "main";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    /// <summary>Starts a repo on <see cref="Target"/> with one commit.</summary>
    public static void Init(string folder)
    {
        Directory.CreateDirectory(folder);
        Run(folder, "init", "-q", "-b", Target);
        File.WriteAllText(Path.Combine(folder, "code.txt"), "code\n");
        Commit(folder, "seed");
    }

    public static void Commit(string folder, string message)
    {
        Run(folder, "add", "-A");
        Run(folder, "-c", "user.name=Test", "-c", "user.email=test@test.invalid", "commit", "-q", "--no-verify", "-m", message);
    }

    /// <summary>Runs git, asserts that it succeeded and returns its trimmed output.</summary>
    public static string Run(string folder, params string[] arguments)
    {
        ProcessStartInfo startInfo = new("git");
        startInfo.ArgumentList.Add("-C");
        startInfo.ArgumentList.Add(folder);
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using CancellationTokenSource bound = new(Bound);
        ChildProcessResult result = ChildProcess.RunAsync(startInfo, killOnClose: true, bound.Token).GetAwaiter().GetResult();
        Assert.True(result.ExitCode == 0, $"git {string.Join(' ', arguments)} exited with {result.ExitCode}: {Encoding.UTF8.GetString(result.Stderr)}");

        return Encoding.UTF8.GetString(result.Stdout).Trim();
    }

    /// <summary>Deletes a folder. Git writes its object files read-only, so a plain delete fails on Windows.</summary>
    public static void DeleteFolder(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(folder, recursive: true);
    }
}
