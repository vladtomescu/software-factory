using System.ComponentModel;
using System.Diagnostics;

namespace Factory.Engine.Processes;

/// <summary>How one child process ended, with the raw bytes it wrote. <see cref="StartFailure"/> holds the reason when it never started.</summary>
public sealed record ChildProcessResult
{
    public string? StartFailure { get; init; }

    /// <summary>True when cancellation ended the process and its descendants.</summary>
    public bool WasKilled { get; init; }

    public int ExitCode { get; init; } = -1;

    public byte[] Stdout { get; init; } = [];

    public byte[] Stderr { get; init; } = [];
}

/// <summary>Starts a child with closed stdin inside a Windows job object, and never waits without a bound.</summary>
/// <remarks>The child of a packaged program leaves any job object, and PowerShell from the Microsoft Store is one. So the helper starts an unpackaged copy of a program asked for by name, and puts packaged folders last on the child's path, so that descendants find unpackaged copies too. This needs an unpackaged <c>pwsh</c> on the path: without one, a limit cannot reach what a script starts.</remarks>
public static class ChildProcess
{
    private const string PathVariable = "PATH";
    private const string PackagedFolderName = "WindowsApps";
    private const string ProgramExtension = ".exe";

    /// <summary>How long the helper waits for the output after the exit or the kill. A descendant can hold the pipe open for much longer, so the helper then returns what it read.</summary>
    public static readonly TimeSpan OutputGrace = TimeSpan.FromSeconds(2);

    /// <summary>Runs the child until it exits or <paramref name="cancellationToken"/> fires. A start failure comes back in the result, and cancellation returns a result with <see cref="ChildProcessResult.WasKilled"/> set.</summary>
    /// <param name="startInfo">The file, arguments, folder and environment. The helper sets the redirects itself.</param>
    /// <param name="killOnClose">True ends all descendants when the run returns or the engine dies. False lets a descendant outlive the run; cancellation still kills it.</param>
    /// <param name="cancellationToken">Kills the child and its descendants.</param>
    /// <param name="mayStartProcesses">False makes Windows refuse each process the child starts, so the child cannot open a browser page.</param>
    public static async Task<ChildProcessResult> RunAsync(ProcessStartInfo startInfo, bool killOnClose, CancellationToken cancellationToken, bool mayStartProcesses = true)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        PreferUnpackagedPrograms(startInfo);

        WindowsJobObject job;
        try
        {
            job = WindowsJobObject.Create(killOnClose, mayStartProcesses);
        }
        catch (Win32Exception ex)
        {
            return new ChildProcessResult { StartFailure = $"Could not create a job object for '{startInfo.FileName}': {ex.Message}" };
        }

        using (job)
        {
            Process process;
            try
            {
                process = Process.Start(startInfo) ?? throw new InvalidOperationException("Windows returned no process.");
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return new ChildProcessResult { StartFailure = $"Could not start '{startInfo.FileName}': {ex.Message}" };
            }

            using (process)
            {
                return await WatchAsync(process, job, cancellationToken);
            }
        }
    }

    private static async Task<ChildProcessResult> WatchAsync(Process process, WindowsJobObject job, CancellationToken cancellationToken)
    {
        bool joined = job.TryAssign(process);
        process.StandardInput.Close();

        OutputBuffer stdout = new(process.StandardOutput.BaseStream);
        OutputBuffer stderr = new(process.StandardError.BaseStream);

        bool wasKilled = false;
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            wasKilled = true;
            Kill(process, job, joined);
            await WaitWithinGraceAsync(process.WaitForExitAsync(CancellationToken.None));
        }

        await WaitWithinGraceAsync(Task.WhenAll(stdout.Completion, stderr.Completion));

        return new ChildProcessResult
        {
            WasKilled = wasKilled,
            ExitCode = process.HasExited ? process.ExitCode : -1,
            Stdout = stdout.ToArray(),
            Stderr = stderr.ToArray(),
        };
    }

    private static void Kill(Process process, WindowsJobObject job, bool joined)
    {
        if (joined && job.TryKill())
        {
            return;
        }

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
        {
            // The process is gone or Windows refuses: the wait after the kill stays bounded either way.
        }
    }

    private static void PreferUnpackagedPrograms(ProcessStartInfo startInfo)
    {
        if (!startInfo.Environment.TryGetValue(PathVariable, out string? path) || path is null)
        {
            return;
        }

        string[] folders = path.Split(Path.PathSeparator).OrderBy(folder => folder.Contains(PackagedFolderName, StringComparison.OrdinalIgnoreCase)).ToArray();
        startInfo.Environment[PathVariable] = string.Join(Path.PathSeparator, folders);

        if (Path.GetFileName(startInfo.FileName) == startInfo.FileName)
        {
            string program = startInfo.FileName + ProgramExtension;
            startInfo.FileName = folders.Select(folder => Path.Combine(folder, program)).FirstOrDefault(File.Exists) ?? startInfo.FileName;
        }
    }

    private static async Task WaitWithinGraceAsync(Task task)
    {
        await Task.WhenAny(task, Task.Delay(OutputGrace));
    }

    /// <summary>Reads one pipe in the background, so the bytes read so far survive a read that never ends.</summary>
    private sealed class OutputBuffer
    {
        private const int ChunkSize = 4096;

        private readonly MemoryStream _bytes = new();

        public OutputBuffer(Stream source)
        {
            Completion = Task.Run(() => CopyAsync(source));
        }

        public Task Completion { get; }

        public byte[] ToArray()
        {
            lock (_bytes)
            {
                return _bytes.ToArray();
            }
        }

        private async Task CopyAsync(Stream source)
        {
            byte[] chunk = new byte[ChunkSize];
            try
            {
                int read;
                while ((read = await source.ReadAsync(chunk)) > 0)
                {
                    lock (_bytes)
                    {
                        _bytes.Write(chunk, 0, read);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The run returned and closed the pipe while this read still waited.
            }
        }
    }
}
