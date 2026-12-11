using System.Diagnostics;
using System.Text.Json;
using Factory.Engine.Runs;

namespace Factory.ClaudeStub;

/// <summary>A stand-in for the claude executable. It records how it was started in the file named by STUB_CAPTURE and prints a valid reply.</summary>
/// <remarks>STUB_MODE picks a process shape to test. <c>hang</c> starts a sleeping child and does not exit. <c>hang-orphan</c> starts a middle child that starts a sleeper and exits, then does not exit itself. <c>exit-holding-pipe</c> starts a sleeping child that inherits stdout, prints the reply and exits. <c>try-child</c> tries to start a child and records <c>started</c> or <c>refused</c> in the capture file name plus <c>.child-start</c>. Every wait ends by itself, so a process that a failed test leaves behind still disappears. STUB_REPLY_FILE names a recorded reply to print in place of the valid one, and STUB_EXIT_CODE sets the exit code that goes with it. STUB_ERROR_FILE names a recorded text to print on standard error next to that reply.</remarks>
internal static class Stub
{
    private static readonly TimeSpan LongestLife = TimeSpan.FromMinutes(2);

    private static string SelfPath => Environment.ProcessPath!;

    private static async Task<int> Main(string[] args)
    {
        switch (args)
        {
            case ["--sleep"]:
                Thread.Sleep(LongestLife);
                return 0;
            case ["--spawn-sleeper", string sleeperPidFile]:
                StartSleeper(sleeperPidFile);
                return 0;
            case ["--engine-host", string clientRoot, string jobFolder, string worktree]:
                await RunAsEngineAsync(clientRoot, jobFolder, worktree);
                return 0;
        }

        string? capturePath = Environment.GetEnvironmentVariable("STUB_CAPTURE");
        if (capturePath is not null)
        {
            Capture(args, capturePath);

            switch (Environment.GetEnvironmentVariable("STUB_MODE"))
            {
                case "hang":
                    StartSleeper(capturePath + ".child");
                    Thread.Sleep(LongestLife);
                    return 0;
                case "hang-orphan":
                    using (Process middle = Process.Start(new ProcessStartInfo(SelfPath) { ArgumentList = { "--spawn-sleeper", capturePath + ".child" }, UseShellExecute = false })!)
                    {
                        middle.WaitForExit(LongestLife);
                    }

                    Thread.Sleep(LongestLife);
                    return 0;
                case "exit-holding-pipe":
                    StartSleeper(capturePath + ".child");
                    break;
                case "try-child":
                    File.WriteAllText(capturePath + ".child-start", CanStartChild() ? "started" : "refused");
                    break;
            }
        }

        string? replyFile = Environment.GetEnvironmentVariable("STUB_REPLY_FILE");
        if (replyFile is not null)
        {
            using Stream stdout = Console.OpenStandardOutput();
            stdout.Write(File.ReadAllBytes(replyFile));

            string? errorFile = Environment.GetEnvironmentVariable("STUB_ERROR_FILE");
            if (errorFile is not null)
            {
                using Stream stderr = Console.OpenStandardError();
                stderr.Write(File.ReadAllBytes(errorFile));
            }

            return int.Parse(Environment.GetEnvironmentVariable("STUB_EXIT_CODE") ?? "0");
        }

        Console.Out.Write("{\"is_error\":false,\"subtype\":\"success\",\"result\":\"stub reply\",\"session_id\":\"stub-session\",\"duration_ms\":5,\"total_cost_usd\":0.01,\"usage\":{\"input_tokens\":3,\"output_tokens\":4},\"permission_denials\":[]}");
        Console.Out.Flush();

        return 0;
    }

    /// <summary>Plays the engine: a real runner starts this stub again, so killing this process shows what an engine crash does.</summary>
    private static async Task RunAsEngineAsync(string clientRoot, string jobFolder, string worktree)
    {
        await new ClaudeRunner(SelfPath).RunAsync(new AgentRunRequest
        {
            ClientRoot = clientRoot,
            JobFolder = jobFolder,
            WorktreeFolder = worktree,
            CommonPrompt = "Common prompt.",
            Model = "sonnet",
            AllowList = ["Read"],
            TimeLimit = LongestLife,
        });
    }

    private static void Capture(string[] args, string capturePath)
    {
        Task<string> stdin = Console.In.ReadToEndAsync();
        bool stdinClosed = stdin.Wait(TimeSpan.FromSeconds(3));

        int promptFlag = Array.IndexOf(args, "--append-system-prompt-file");
        string[] variableNames = Environment.GetEnvironmentVariables().Keys.Cast<string>().ToArray();
        var capture = new
        {
            args,
            cwd = Directory.GetCurrentDirectory(),
            stdinClosed,
            stdinText = stdinClosed ? stdin.Result : string.Empty,
            variableNames,
            systemPrompt = promptFlag >= 0 ? File.ReadAllText(args[promptFlag + 1]) : null,
        };
        File.WriteAllText(capturePath, JsonSerializer.Serialize(capture));
        WritePid(capturePath + ".pid", Environment.ProcessId);
    }

    private static bool CanStartChild()
    {
        try
        {
            using Process child = Process.Start(new ProcessStartInfo(SelfPath, "--sleep") { UseShellExecute = false })!;
            child.Kill();

            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static void StartSleeper(string pidFile)
    {
        using Process sleeper = Process.Start(new ProcessStartInfo(SelfPath, "--sleep") { UseShellExecute = false })!;
        WritePid(pidFile, sleeper.Id);
    }

    /// <summary>The rename means a reader never sees a half-written file.</summary>
    private static void WritePid(string path, int id)
    {
        File.WriteAllText(path + ".tmp", id.ToString());
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
