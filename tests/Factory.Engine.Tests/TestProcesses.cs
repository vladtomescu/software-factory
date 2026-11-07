using System.Diagnostics;
using Xunit;

namespace Factory.Engine.Tests;

/// <summary>Waits on real test processes with a bound, and cleans them up.</summary>
internal static class TestProcesses
{
    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    public static string StubPath => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Factory.ClaudeStub.exe" : "Factory.ClaudeStub");

    /// <summary>Returns the id in a file that a test process writes, once the file holds one.</summary>
    public static async Task<int> WaitForPidAsync(string pidFile)
    {
        using CancellationTokenSource bound = new(Bound);
        while (true)
        {
            try
            {
                if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), out int id))
                {
                    return id;
                }
            }
            catch (IOException)
            {
                // The writer still holds the file.
            }

            await Task.Delay(50, bound.Token);
        }
    }

    public static bool IsAlive(int id)
    {
        try
        {
            using Process process = Process.GetProcessById(id);

            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Fails the test unless the process ends within the bound.</summary>
    public static async Task AssertEndsAsync(int id)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (IsAlive(id) && watch.Elapsed < Bound)
        {
            await Task.Delay(50);
        }

        Assert.False(IsAlive(id), $"Process {id} is still alive after {Bound.TotalSeconds} seconds.");
    }

    /// <summary>Ends a test process that a failed test may have left behind. It touches only processes that run the stub or pwsh under an id the test recorded.</summary>
    public static void Stop(string pidFile)
    {
        if (!File.Exists(pidFile) || !int.TryParse(File.ReadAllText(pidFile).Trim(), out int id))
        {
            return;
        }

        try
        {
            using Process process = Process.GetProcessById(id);
            if (process.ProcessName is "Factory.ClaudeStub" or "pwsh")
            {
                process.Kill();
                process.WaitForExit(Bound);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
    }
}

/// <summary>Every allow rule the guard refuses, shared by the config test and the runner test.</summary>
public static class RefusedAllowRules
{
    public static TheoryData<string> All =>
    [
        "Bash",
        "bash",
        " Bash ",
        "Bash()",
        "Bash(*)",
        "Bash(**)",
        "Bash( * )",
        "Bash(:*)",
        "Bash(* --version)",
        "PowerShell",
        "powershell",
        " PowerShell ",
        "PowerShell()",
        "PowerShell(*)",
        "PowerShell(dotnet:*)",
        "PowerShell(dotnet *)",
        "Write",
        "write",
        "Write()",
        "Write(*)",
        "Write(**)",
        "Write(/**)",
        "Write(//**)",
        "Write(./**)",
        "Write(~/**)",
        "Write(C:/**)",
        "Write(**/spec.md)",
        "Write(../**)",
        "Write({worktree}/../**)",
        "Edit",
        "edit",
        "Edit()",
        "Edit(*)",
        "Edit(**)",
        "Edit(/**)",
        "Edit(**/spec.md)",
        "Write({jobFolder})",
        "Write({jobFolder}/)",
        "Write({jobFolder}/**)",
        "Write({jobFolder}/*)",
        "Write({jobFolder}/*.json)",
        "Write({jobFolder}/job.json)",
        "Write({jobFolder}/JOB.JSON)",
        "Write({jobFolder}/job.json.tmp)",
        "Write({jobFolder}/../**)",
        "Edit({jobFolder}/**)",
        "Edit({jobFolder}/job.json)",
        "Bash(dotnet test:*),Bash(*)",
        "Read Write",
        "",
    ];

    public static TheoryData<string> Accepted =>
    [
        "Read",
        "Grep",
        "mcp__some-server__some_tool",
        "Bash(dotnet test:*)",
        "PowerShell(dotnet --version)",
        "Write({jobFolder}/spec.md)",
        "Write({jobFolder}/round-*/verify.md)",
        "Edit({jobFolder}/summary.md)",
        "Write({worktree}/**)",
        "Edit({worktree}/**)",
        "Write(work/**)",
    ];
}

/// <summary>Deny rules the guard refuses and accepts, shared by the config test and the runner test.</summary>
public static class DenyRuleCases
{
    public static TheoryData<string> Refused =>
    [
        "",
        "Read Write",
        "Read(secrets/**",
        "Read(a),Bash(b)",
        "Read({worktree}/secrets/**)",
        "Read({jobFolder}/**)",
        "Write(secrets/**)",
        "write(secrets/**)",
    ];

    public static TheoryData<string> Accepted =>
    [
        "Read(//x/secrets/**)",
        "Edit(secrets/**)",
        "Bash(*secrets*)",
        "Bash",
        "Write",
        "PowerShell(*)",
        "mcp__some-server__some_tool",
    ];
}
