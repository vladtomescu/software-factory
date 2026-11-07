using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Factory.Engine.Clients;
using Factory.Engine.Runs;

namespace Factory.Engine.Board;

/// <summary>The newest dated file of a panel. <see cref="Date"/> is the day in its name.</summary>
public sealed record PanelFile(string Path, DateOnly Date);

/// <summary>How a panel run ended.</summary>
public enum PanelRunResult
{
    Succeeded,
    Failed,
}

/// <summary>The last finished run of a panel, kept in <c>last-run.json</c> so it survives an engine restart. <see cref="WroteFile"/> tells a file this run wrote from a file another writer left. <see cref="Reason"/> says why the run failed, or why a successful run wrote no file. <see cref="DeniedCalls"/> counts the calls the permission mode refused. <see cref="Pause"/> is set when a usage limit or an expired login stopped the run, and a restart clears it, because the limit may be over by then.</summary>
public sealed record PanelRunRecord(DateTimeOffset FinishedAt, PanelRunResult Result, bool WroteFile, string? Reason, int DeniedCalls, long DurationMilliseconds, decimal EstimatedCostUsd, RunOutcome? Pause = null);

/// <summary>What the board shows of a panel besides its file.</summary>
public sealed record PanelStatus(bool IsRunning, PanelRunRecord? LastRun)
{
    /// <summary>The reason the last run failed, or null.</summary>
    public string? Problem => LastRun?.Result == PanelRunResult.Failed ? LastRun.Reason : null;

    /// <summary>Set when a usage limit or an expired login stopped the last run.</summary>
    public RunOutcome? Pause => LastRun?.Pause;
}

/// <summary>Runs the panels of a client. A run collects data with the panel's collect script, lets one agent turn it and the panel's prompt into text, and keeps that text in the panel's file for the day. Only one run per panel goes at a time.</summary>
/// <remarks>The agent has no read rule, so it reads only below the client's root and the run folder. It may write one staging file next to the output. The engine moves that file to the output only after a successful run, so a failed run keeps the last good file. An automatic run never replaces a file, and Run again keeps the file it replaces as the previous copy. The run folder <c>panel-runs/&lt;name&gt;</c> in the client folder holds the collected data, the role prompt file, the previous copy and the record of the last run.</remarks>
public sealed class PanelService : IAsyncDisposable
{
    public const string RunFolderName = "panel-runs";
    public const string StagingSuffix = ".part";
    public const string CollectedFileName = "collected.txt";
    public const string LastRunFileName = "last-run.json";
    public const string PreviousFileStem = "previous";

    private const string DateFormat = "yyyy-MM-dd";

    private static readonly JsonSerializerOptions RecordJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ClientConfig _config;
    private readonly Func<PanelConfig, CancellationToken, Task<ScriptResult>> _collect;
    private readonly IAgentRunner _runner;
    private readonly Func<DateOnly> _today;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Task> _running = [];
    private readonly Dictionary<string, PanelRunRecord?> _last = [];
    private readonly CancellationTokenSource _stopping = new();

    private int _disposed;

    /// <param name="config">The client's settings.</param>
    /// <param name="collect">Runs a panel's collect script.</param>
    /// <param name="runner">Starts the agent run.</param>
    /// <param name="today">The day a new file belongs to. Null uses the local date.</param>
    public PanelService(ClientConfig config, Func<PanelConfig, CancellationToken, Task<ScriptResult>> collect, IAgentRunner runner, Func<DateOnly>? today = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(collect);
        ArgumentNullException.ThrowIfNull(runner);
        _config = config;
        _collect = collect;
        _runner = runner;
        _today = today ?? (() => DateOnly.FromDateTime(DateTime.Now));
        foreach (PanelConfig panel in config.Panels)
        {
            _last[panel.Name] = ReadRecord(panel);
        }
    }

    /// <summary>The day a new file belongs to.</summary>
    public DateOnly Today => _today();

    /// <summary>The run of a panel that is going now, or a completed task when none is. Tests await it.</summary>
    public Task WhenIdle(string name)
    {
        lock (_lock)
        {
            return _running.GetValueOrDefault(name) ?? Task.CompletedTask;
        }
    }

    /// <summary>Starts a run for every panel that has no file for today. A panel already running is left alone. Nothing waits for the runs. A file another writer leaves during such a run stays.</summary>
    public void StartMissing()
    {
        foreach (PanelConfig panel in _config.Panels.Where(panel => !File.Exists(OutputPath(panel, Today))))
        {
            try
            {
                StartRun(panel, replaceFile: false);
            }
            catch (InvalidOperationException)
            {
                // A run that is going already makes the file.
            }
        }
    }

    /// <summary>Starts a run in the background that replaces today's file. The run records its own failure in <see cref="GetStatus"/>.</summary>
    /// <exception cref="InvalidOperationException">The panel already runs.</exception>
    public void Start(PanelConfig panel)
    {
        ArgumentNullException.ThrowIfNull(panel);
        StartRun(panel, replaceFile: true);
    }

    private void StartRun(PanelConfig panel, bool replaceFile)
    {
        lock (_lock)
        {
            if (_running.ContainsKey(panel.Name))
            {
                throw new InvalidOperationException($"The {panel.Title} panel is already running.");
            }

            _running[panel.Name] = Task.Run(() => RunGuardedAsync(panel, replaceFile), CancellationToken.None);
        }
    }

    public PanelStatus GetStatus(PanelConfig panel)
    {
        ArgumentNullException.ThrowIfNull(panel);
        lock (_lock)
        {
            return new PanelStatus(_running.ContainsKey(panel.Name), _last.GetValueOrDefault(panel.Name));
        }
    }

    /// <summary>Finds the newest dated file of the panel. It is today's file, or the last good one from an earlier day.</summary>
    public PanelFile? FindLatestFile(PanelConfig panel)
    {
        ArgumentNullException.ThrowIfNull(panel);
        (string folder, string prefix, string suffix) = SplitOutput(panel);
        if (!Directory.Exists(folder))
        {
            return null;
        }

        PanelFile? latest = null;
        foreach (string file in Directory.EnumerateFiles(folder))
        {
            string name = Path.GetFileName(file);
            if (name.Length > prefix.Length + suffix.Length
                && name.StartsWith(prefix, StringComparison.Ordinal)
                && name.EndsWith(suffix, StringComparison.Ordinal)
                && DateOnly.TryParseExact(name.AsSpan(prefix.Length, name.Length - prefix.Length - suffix.Length), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly date)
                && (latest is null || date > latest.Date))
            {
                latest = new PanelFile(file, date);
            }
        }

        return latest;
    }

    /// <summary>Reads the file's text as UTF-8.</summary>
    public static string ReadText(PanelFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        using FileStream stream = new(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using StreamReader reader = new(stream, Encoding.UTF8);

        return reader.ReadToEnd();
    }

    /// <summary>Ends the runs that go, which kills their scripts and agents, and waits for them. A second call does nothing.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await _stopping.CancelAsync();
        Task[] runs;
        lock (_lock)
        {
            runs = [.. _running.Values];
        }

        await Task.WhenAll(runs);
        _stopping.Dispose();
    }

    private async Task RunGuardedAsync(PanelConfig panel, bool replaceFile)
    {
        PanelRunRecord record;
        try
        {
            record = await RunAsync(panel, replaceFile, _stopping.Token);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            record = Failed("The engine stopped during the run.", null);
        }
        catch (Exception ex)
        {
            record = Failed($"The run could not start: {ex.Message}", null);
        }

        WriteRecord(panel, record);
        lock (_lock)
        {
            _last[panel.Name] = record;
            _running.Remove(panel.Name);
        }
    }

    private async Task<PanelRunRecord> RunAsync(PanelConfig panel, bool replaceFile, CancellationToken cancellationToken)
    {
        DateOnly today = _today();
        string output = OutputPath(panel, today);
        string staging = output + StagingSuffix;
        string runFolder = RunFolder(panel);
        Directory.CreateDirectory(runFolder);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        DeleteQuietly(staging);

        ScriptResult collected = await _collect(panel, cancellationToken);
        if (collected.Outcome != ScriptOutcome.Success)
        {
            string reason = string.IsNullOrWhiteSpace(collected.Stderr) ? collected.Stdout : collected.Stderr;

            return Failed($"The collect script failed with exit code {collected.ExitCode}. {reason.Trim()}".Trim(), null);
        }

        string collectedFile = Path.Combine(runFolder, CollectedFileName);
        await File.WriteAllTextAsync(collectedFile, collected.Stdout, new UTF8Encoding(false), cancellationToken);

        AgentRunRequest request = new()
        {
            ClientRoot = _config.RootFolder,
            WorktreeFolder = runFolder,
            JobFolder = runFolder,
            CommonPrompt = await File.ReadAllTextAsync(_config.ResolvePanelPath(panel.Prompt), cancellationToken),
            Model = panel.Model,
            AllowList = [$"Write({ToForwardSlashes(staging)})"],
            DenyRules = _config.DenyRules,
            TaskNote = $"Day: {today.ToString(DateFormat, CultureInfo.InvariantCulture)}. The collected data is in {ToForwardSlashes(collectedFile)}. Write the finished text to {ToForwardSlashes(staging)} and nowhere else.",
            TimeLimit = TimeSpan.FromMinutes(panel.TimeLimitMinutes),
        };

        RunResult run;
        try
        {
            run = await _runner.RunAsync(request, cancellationToken);
        }
        catch
        {
            DeleteQuietly(staging);
            throw;
        }

        if (run.Outcome != RunOutcome.Succeeded)
        {
            DeleteQuietly(staging);

            return Failed(run.Message, run);
        }

        if (!File.Exists(staging) || string.IsNullOrWhiteSpace(await File.ReadAllTextAsync(staging, cancellationToken)))
        {
            DeleteQuietly(staging);

            return Failed("The run ended without writing the panel file.", run);
        }

        return PublishFile(staging, output, Path.Combine(runFolder, PreviousFileStem + Path.GetExtension(output)), replaceFile, run);
    }

    /// <summary>Moves the staging file to the output. An automatic run never overwrites: the move itself refuses, so a file that another writer left during the run stays.</summary>
    private static PanelRunRecord PublishFile(string staging, string output, string previous, bool replaceFile, RunResult run)
    {
        try
        {
            if (replaceFile && File.Exists(output))
            {
                File.Copy(output, previous, overwrite: true);
            }

            File.Move(staging, output, overwrite: replaceFile);

            return Finished(PanelRunResult.Succeeded, wroteFile: true, null, run);
        }
        catch (IOException) when (!replaceFile && File.Exists(output))
        {
            DeleteQuietly(staging);

            return Finished(PanelRunResult.Succeeded, wroteFile: false, "A file for this day appeared during the run, so that file stays.", run);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DeleteQuietly(staging);

            return Failed($"The run could not put its file in place: {ex.Message}", run);
        }
    }

    private static PanelRunRecord Failed(string reason, RunResult? run)
    {
        return Finished(PanelRunResult.Failed, wroteFile: false, reason, run);
    }

    private static PanelRunRecord Finished(PanelRunResult result, bool wroteFile, string? reason, RunResult? run)
    {
        return new PanelRunRecord(
            DateTimeOffset.UtcNow,
            result,
            wroteFile,
            reason,
            run?.DeniedCalls.Count ?? 0,
            run?.DurationMilliseconds ?? 0,
            run?.EstimatedCostUsd ?? 0,
            run is { PausesJob: true } ? run.Outcome : null);
    }

    private string RunFolder(PanelConfig panel)
    {
        return Path.Combine(_config.ClientFolder, RunFolderName, panel.Name);
    }

    private PanelRunRecord? ReadRecord(PanelConfig panel)
    {
        try
        {
            string file = Path.Combine(RunFolder(panel), LastRunFileName);
            if (!File.Exists(file))
            {
                return null;
            }

            PanelRunRecord? record = JsonSerializer.Deserialize<PanelRunRecord>(File.ReadAllText(file), RecordJson);

            return record is null ? null : record with { Pause = null };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // An unreadable record only hides the last run, and the next run writes a new one.
            return null;
        }
    }

    private void WriteRecord(PanelConfig panel, PanelRunRecord record)
    {
        string file = Path.Combine(RunFolder(panel), LastRunFileName);
        string temporary = file + StagingSuffix;
        try
        {
            Directory.CreateDirectory(RunFolder(panel));
            File.WriteAllText(temporary, JsonSerializer.Serialize(record, RecordJson), new UTF8Encoding(false));
            File.Move(temporary, file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The board still shows the record from memory until the engine restarts.
            DeleteQuietly(temporary);
        }
    }

    private string OutputPath(PanelConfig panel, DateOnly day)
    {
        string path = _config.ResolvePanelPath(panel.OutputFile);

        return Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileName(path).Replace(PanelConfig.DatePlaceholder, day.ToString(DateFormat, CultureInfo.InvariantCulture), StringComparison.Ordinal));
    }

    private (string Folder, string Prefix, string Suffix) SplitOutput(PanelConfig panel)
    {
        string path = _config.ResolvePanelPath(panel.OutputFile);
        string fileName = Path.GetFileName(path);
        int at = fileName.IndexOf(PanelConfig.DatePlaceholder, StringComparison.Ordinal);

        return (Path.GetDirectoryName(path)!, fileName[..at], fileName[(at + PanelConfig.DatePlaceholder.Length)..]);
    }

    private static string ToForwardSlashes(string path)
    {
        return path.Replace('\\', '/');
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A staging file left behind is replaced by the next run.
        }
    }
}
