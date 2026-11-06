using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Factory.Engine.Clients;
using Factory.Engine.Jobs;

namespace Factory.Engine.Orchestration;

/// <summary>One client job action as a job's view shows it. <see cref="Output"/> is the JSON the start script printed, or null before it ended.</summary>
public sealed record JobActionView(string Name, string Label, bool IsRunning, bool IsStarting, JsonElement? Output);

/// <summary>Starts and stops the client's job actions, and stops them when a job leaves You. A job action may start only at You, and only for a surface on the job's spec.</summary>
/// <remarks>A marker file in the job folder says an action runs, so a restart still knows what to stop. The marker exists before the start script runs, so a job that leaves You during a slow start still gets its stop. One gate per job keeps a stop behind a start that is still running. A stop that fails keeps its marker, shows in <see cref="Problems"/>, and repeats on the retry interval. The job moves on, because a stuck script must not hold it.</remarks>
public sealed class JobActionService
{
    private const string MarkerPrefix = "action-";
    private const string MarkerSuffix = ".json";

    private readonly ClientConfig _config;
    private readonly JobStore _store;
    private readonly Func<JobActionConfig, bool, string, CancellationToken, Task<ScriptResult>> _runScript;
    private readonly TimeSpan _retryInterval;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();
    private readonly ConcurrentDictionary<string, string> _problems = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _retryAt = new();

    /// <param name="config">The client's settings.</param>
    /// <param name="store">The job folders.</param>
    /// <param name="runScript">Calls the start or stop script. Pass <c>ClientScripts.RunJobActionAsync</c>.</param>
    /// <param name="retryInterval">How long a failed stop waits before it repeats.</param>
    public JobActionService(ClientConfig config, JobStore store, Func<JobActionConfig, bool, string, CancellationToken, Task<ScriptResult>> runScript, TimeSpan retryInterval)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(runScript);
        _config = config;
        _store = store;
        _runScript = runScript;
        _retryInterval = retryInterval;
    }

    /// <summary>Why the stop of a job's action failed, per job. The board shows the text on the job's card.</summary>
    public IReadOnlyDictionary<string, string> Problems => _problems;

    /// <summary>Tells whether a file in a job folder is a job action marker.</summary>
    public static bool IsMarkerFile(string fileName)
    {
        return fileName.StartsWith(MarkerPrefix, StringComparison.Ordinal) && fileName.EndsWith(MarkerSuffix, StringComparison.Ordinal);
    }

    /// <summary>Returns the actions the job's view offers: those that can start now, and those that run, wherever the job stands.</summary>
    public IReadOnlyList<JobActionView> ForJob(JobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);
        List<JobActionView> views = [];
        foreach (JobActionConfig action in _config.JobActions)
        {
            if (ReadMarker(job.Id, action) is { } marker)
            {
                views.Add(new JobActionView(action.Name, action.Label, IsRunning: true, marker.IsStarting, marker.Output));
            }
            else if (WaitsAtYou(job) && HasSurface(job.Id, action))
            {
                views.Add(new JobActionView(action.Name, action.Label, IsRunning: false, IsStarting: false, Output: null));
            }
        }

        return views;
    }

    /// <summary>Runs the start script. A script that fails leaves no marker, and the caller reads the result.</summary>
    /// <exception cref="JobActionRefusedException">The job does not wait at You, its spec lacks the action's surface, or the action already runs.</exception>
    public async Task<ScriptResult> StartAsync(string jobId, JobActionConfig action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        SemaphoreSlim gate = GateOf(jobId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            JobRecord job = _store.Load(jobId) ?? throw new InvalidOperationException($"Job {jobId} has no {JobStore.JobFileName}.");
            if (!WaitsAtYou(job))
            {
                throw new JobActionRefusedException($"Job {jobId} does not wait at You, so '{action.Label}' cannot start.");
            }

            if (!HasSurface(jobId, action))
            {
                throw new JobActionRefusedException($"The spec of job {jobId} names no '{action.Surface}' surface, so '{action.Label}' cannot start.");
            }

            if (File.Exists(MarkerPath(jobId, action)))
            {
                throw new JobActionRefusedException($"'{action.Label}' already runs for job {jobId}. Stop it first.");
            }

            WriteMarker(jobId, action, new Marker(IsStarting: true, Output: null));
            ScriptResult result = await _runScript(action, true, _store.GetJobFolder(jobId), cancellationToken);
            if (result.Outcome == ScriptOutcome.Success)
            {
                WriteMarker(jobId, action, new Marker(IsStarting: false, result.Json));
            }
            else
            {
                File.Delete(MarkerPath(jobId, action));
            }

            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Runs the stop script, wherever the job stands. The caller reads the result, and a script that fails keeps the marker.</summary>
    public async Task<ScriptResult> StopAsync(string jobId, JobActionConfig action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        SemaphoreSlim gate = GateOf(jobId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await RunStopAsync(jobId, action, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Stops every running action of a job that no longer waits at You. A job at You returns at once. A failure goes to <see cref="Problems"/>.</summary>
    public async Task StopAfterLeavingYouAsync(string jobId, CancellationToken cancellationToken = default)
    {
        if (!_config.JobActions.Any(action => File.Exists(MarkerPath(jobId, action))))
        {
            return;
        }

        SemaphoreSlim gate = GateOf(jobId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            JobRecord? job = _store.Load(jobId);
            if (job is null || WaitsAtYou(job))
            {
                return;
            }

            foreach (JobActionConfig action in _config.JobActions.Where(action => File.Exists(MarkerPath(jobId, action))))
            {
                ScriptResult result = await RunStopAsync(jobId, action, cancellationToken);
                if (result.Outcome != ScriptOutcome.Success)
                {
                    _problems[jobId] = $"The stop script of '{action.Label}' failed with exit code {result.ExitCode}: {result.Stderr.Trim()} The engine tries again.";
                    _retryAt[jobId] = DateTimeOffset.UtcNow + _retryInterval;
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Returns the jobs that left You and still have a running action, without those whose last stop failed within the retry interval.</summary>
    public IReadOnlyList<string> GetJobsToStop()
    {
        if (_config.JobActions.Count == 0)
        {
            return [];
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;

        return _store.LoadAll()
            .Where(job => !WaitsAtYou(job) && _config.JobActions.Any(action => File.Exists(MarkerPath(job.Id, action))))
            .Where(job => !_retryAt.TryGetValue(job.Id, out DateTimeOffset retryAt) || retryAt <= now)
            .Select(job => job.Id)
            .ToList();
    }

    private async Task<ScriptResult> RunStopAsync(string jobId, JobActionConfig action, CancellationToken cancellationToken)
    {
        ScriptResult result = await _runScript(action, false, _store.GetJobFolder(jobId), cancellationToken);
        if (result.Outcome == ScriptOutcome.Success)
        {
            File.Delete(MarkerPath(jobId, action));
            _problems.TryRemove(jobId, out _);
            _retryAt.TryRemove(jobId, out _);
        }

        return result;
    }

    private static bool WaitsAtYou(JobRecord job)
    {
        return job is { Station: Station.You, ParkedFor: null, IsRejected: false };
    }

    private bool HasSurface(string jobId, JobActionConfig action)
    {
        try
        {
            using FileStream stream = JobStore.OpenForRead(Path.Combine(_store.GetJobFolder(jobId), StationRunner.SpecFileName));
            using StreamReader reader = new(stream);

            return AgentOutcome.ParseSurfaces(reader.ReadToEnd()).Contains(action.Surface, StringComparer.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Returns null when the action does not run. A marker that cannot be read at this moment still says the action runs.</summary>
    private Marker? ReadMarker(string jobId, JobActionConfig action)
    {
        string path = MarkerPath(jobId, action);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using FileStream stream = JobStore.OpenForRead(path);

            return JsonSerializer.Deserialize<Marker>(stream) ?? new Marker(IsStarting: false, Output: null);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new Marker(IsStarting: false, Output: null);
        }
    }

    private void WriteMarker(string jobId, JobActionConfig action, Marker marker)
    {
        File.WriteAllText(MarkerPath(jobId, action), JsonSerializer.Serialize(marker), new UTF8Encoding(false));
    }

    private string MarkerPath(string jobId, JobActionConfig action)
    {
        return Path.Combine(_store.GetJobFolder(jobId), MarkerPrefix + action.Name + MarkerSuffix);
    }

    private SemaphoreSlim GateOf(string jobId)
    {
        return _gates.GetOrAdd(jobId, _ => new SemaphoreSlim(1, 1));
    }

    private sealed record Marker(bool IsStarting, JsonElement? Output);
}
