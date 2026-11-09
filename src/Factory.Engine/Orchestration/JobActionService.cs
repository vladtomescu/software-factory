using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Factory.Engine.Clients;
using Factory.Engine.Jobs;

namespace Factory.Engine.Orchestration;

/// <summary>One client job action as a job's view shows it. <see cref="Output"/> is the JSON the start script printed, or null before it ended.</summary>
public sealed record JobActionView(string Name, string Label, bool IsRunning, bool IsStarting, JsonElement? Output);

/// <summary>Starts and stops the client's job actions, and stops them when a job moves on. A job action may start at You, at Deliver while no delivery runs, or on a parked job that has a worktree and no work running, and only on a job the action is offered for.</summary>
/// <remarks>A marker file in the job folder says an action runs, so a restart still knows what to stop. The marker exists before the start script runs, so a job that moves on during a slow start still gets its stop. One gate per job keeps a stop behind a start that is still running. A stop that fails keeps its marker, shows in <see cref="Problems"/>, and repeats on the retry interval. The job moves on, because a stuck script must not hold it. A start that the time limit kills ran no cleanup of its own, so the stop script runs at once. A graceful engine stop runs the stop script for every marker. A crash runs nothing, so the marker stays and a person's Stop clears it.</remarks>
public sealed class JobActionService
{
    private const string MarkerPrefix = "action-";
    private const string MarkerSuffix = ".json";

    private readonly ClientConfig _config;
    private readonly JobStore _store;
    private readonly Func<JobActionConfig, bool, string, CancellationToken, Task<ScriptResult>> _runScript;
    private readonly TimeSpan _retryInterval;
    private readonly Func<string, bool> _isWorkRunning;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();
    private readonly ConcurrentDictionary<string, string> _problems = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _retryAt = new();

    /// <param name="config">The client's settings.</param>
    /// <param name="store">The job folders.</param>
    /// <param name="runScript">Calls the start or stop script. Pass <c>ClientScripts.RunJobActionAsync</c>.</param>
    /// <param name="retryInterval">How long a failed stop waits before it repeats.</param>
    /// <param name="isWorkRunning">Tells whether the engine runs an agent or a script on a job.</param>
    public JobActionService(ClientConfig config, JobStore store, Func<JobActionConfig, bool, string, CancellationToken, Task<ScriptResult>> runScript, TimeSpan retryInterval, Func<string, bool> isWorkRunning)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(runScript);
        ArgumentNullException.ThrowIfNull(isWorkRunning);
        _config = config;
        _store = store;
        _runScript = runScript;
        _retryInterval = retryInterval;
        _isWorkRunning = isWorkRunning;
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
            else if (MayRunAction(job) && !IsParkedWithWorkRunning(job) && action.IsOfferedFor(job.TicketId))
            {
                views.Add(new JobActionView(action.Name, action.Label, IsRunning: false, IsStarting: false, Output: null));
            }
        }

        return views;
    }

    /// <summary>Runs the start script, and the caller reads its result. A script that fails cleaned up after itself and leaves no marker. A script the time limit killed could not, so its stop script runs, and the marker stays until that stop succeeds.</summary>
    /// <exception cref="JobActionRefusedException">The job neither waits at You, nor at Deliver with no delivery to run, nor is parked with a worktree, work still runs on the parked job, the action is not offered for the job's project, or the action already runs.</exception>
    public async Task<ScriptResult> StartAsync(string jobId, JobActionConfig action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        SemaphoreSlim gate = GateOf(jobId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            JobRecord job = _store.Load(jobId) ?? throw new InvalidOperationException($"Job {jobId} has no {JobStore.JobFileName}.");
            if (!MayRunAction(job))
            {
                throw new JobActionRefusedException($"Job {jobId} waits neither at You, nor at Deliver with no delivery to run, nor parked with a worktree, so '{action.Label}' cannot start.");
            }

            if (IsParkedWithWorkRunning(job))
            {
                throw new JobActionRefusedException($"The engine still works on job {jobId}, so '{action.Label}' cannot start. Try again in a moment.");
            }

            if (!action.IsOfferedFor(job.TicketId))
            {
                throw new JobActionRefusedException($"The project of job {jobId} does not offer '{action.Label}', so it cannot start.");
            }

            if (File.Exists(MarkerPath(jobId, action)))
            {
                throw new JobActionRefusedException($"'{action.Label}' already runs for job {jobId}. Stop it first.");
            }

            WriteMarker(jobId, action, new Marker(IsStarting: true, Output: null));
            JobTimeline.AppendActionStarted(_store, jobId, action.Name);
            ScriptResult result = await _runScript(action, true, _store.GetJobFolder(jobId), cancellationToken);
            if (result.Outcome == ScriptOutcome.Success)
            {
                WriteMarker(jobId, action, new Marker(IsStarting: false, result.Json));
            }
            else if (result.WasKilled)
            {
                await StopAfterKilledStartAsync(jobId, action, cancellationToken);
            }
            else
            {
                DeleteMarker(jobId, action);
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

    /// <summary>Stops every running action of a job that moved on: it no longer waits at You or at Deliver with no delivery to run, and is no longer parked. A job that still may run actions returns at once. A failure goes to <see cref="Problems"/>.</summary>
    /// <remarks>It always waits for the gate, because a start that read the job before it moved may not have written its marker yet.</remarks>
    public async Task StopIfJobMovedOnAsync(string jobId, CancellationToken cancellationToken = default)
    {
        SemaphoreSlim gate = GateOf(jobId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            JobRecord? job = _store.Load(jobId);
            if (job is null || MayRunAction(job))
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

    /// <summary>Tells whether an action of the job still runs its start script. Merge and Approve wait until it ends.</summary>
    public bool IsStarting(string jobId)
    {
        return _config.JobActions.Any(action => ReadMarker(jobId, action) is { IsStarting: true });
    }

    /// <summary>Stops every running action of a job, wherever the job stands, before Merge or Approve goes ahead.</summary>
    /// <exception cref="JobActionRefusedException">An action still starts, or a stop script failed. Its marker stays, and nothing goes ahead.</exception>
    public async Task StopForJobAsync(string jobId, CancellationToken cancellationToken = default)
    {
        if (IsStarting(jobId))
        {
            throw new JobActionRefusedException($"Testing of job {jobId} is still starting. Wait until it has started, then try again.");
        }

        SemaphoreSlim gate = GateOf(jobId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            foreach (JobActionConfig action in _config.JobActions.Where(action => File.Exists(MarkerPath(jobId, action))))
            {
                ScriptResult result = await RunStopAsync(jobId, action, cancellationToken);
                if (result.Outcome != ScriptOutcome.Success)
                {
                    throw new JobActionRefusedException($"The stop script of '{action.Label}' failed with exit code {result.ExitCode}: {result.Stderr.Trim()} Press Stop, then try again.");
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Runs the stop script for every job with a marker, wherever the job stands, at the same time, for an engine that stops gracefully. A stop that fails or passes the token's bound keeps its marker.</summary>
    /// <returns>One text per stop that did not succeed. A person's Stop clears those markers later.</returns>
    public async Task<IReadOnlyList<string>> StopAllAsync(CancellationToken cancellationToken)
    {
        IEnumerable<string> jobIds = _store.LoadAll().Select(job => job.Id).Where(HasRunningAction);
        IReadOnlyList<string>[] failures = await Task.WhenAll(jobIds.Select(jobId => StopForEngineStopAsync(jobId, cancellationToken)));

        return [.. failures.SelectMany(failure => failure)];
    }

    /// <summary>Tells whether an action of the job runs or starts. The engine does not retry a parked job while one does.</summary>
    public bool HasRunningAction(string jobId)
    {
        return _config.JobActions.Any(action => File.Exists(MarkerPath(jobId, action)));
    }

    /// <summary>Returns the jobs that moved on and still have a running action, without those whose last stop failed within the retry interval.</summary>
    public IReadOnlyList<string> GetJobsToStop()
    {
        if (_config.JobActions.Count == 0)
        {
            return [];
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;

        return _store.LoadAll()
            .Where(job => !MayRunAction(job) && HasRunningAction(job.Id))
            .Where(job => !_retryAt.TryGetValue(job.Id, out DateTimeOffset retryAt) || retryAt <= now)
            .Select(job => job.Id)
            .ToList();
    }

    /// <summary>The marker now says the action's leftovers run, because no start runs any more. The board then offers Stop.</summary>
    private async Task StopAfterKilledStartAsync(string jobId, JobActionConfig action, CancellationToken cancellationToken)
    {
        WriteMarker(jobId, action, new Marker(IsStarting: false, Output: null));
        ScriptResult stop = await RunStopAsync(jobId, action, cancellationToken);
        if (stop.Outcome != ScriptOutcome.Success)
        {
            _problems[jobId] = $"The start of '{action.Label}' passed its time limit, and its stop script failed with exit code {stop.ExitCode}: {stop.Stderr.Trim()} Press Stop to try again.";
        }
    }

    /// <summary>One job's failure stays one job's failure, so this returns every failure as text and throws nothing. The gate lets a start that the engine stop cancelled finish first.</summary>
    private async Task<IReadOnlyList<string>> StopForEngineStopAsync(string jobId, CancellationToken cancellationToken)
    {
        List<string> failures = [];
        foreach (JobActionConfig action in _config.JobActions.Where(action => File.Exists(MarkerPath(jobId, action))))
        {
            try
            {
                ScriptResult result = await StopAsync(jobId, action, cancellationToken);
                if (result.Outcome != ScriptOutcome.Success)
                {
                    failures.Add($"Job {jobId}: the stop script of '{action.Label}' failed with exit code {result.ExitCode}: {result.Stderr.Trim()} Its marker stays, and a person's Stop clears it.");
                }
            }
            catch (OperationCanceledException)
            {
                failures.Add($"Job {jobId}: the stop script of '{action.Label}' did not end before the engine's wait ran out. Its marker stays, and a person's Stop clears it.");
            }
            catch (Exception ex)
            {
                failures.Add($"Job {jobId}: the stop of '{action.Label}' threw: {ex.Message} Its marker stays, and a person's Stop clears it.");
            }
        }

        return failures;
    }

    private async Task<ScriptResult> RunStopAsync(string jobId, JobActionConfig action, CancellationToken cancellationToken)
    {
        ScriptResult result = await _runScript(action, false, _store.GetJobFolder(jobId), cancellationToken);
        if (result.Outcome == ScriptOutcome.Success)
        {
            DeleteMarker(jobId, action);
            _problems.TryRemove(jobId, out _);
            _retryAt.TryRemove(jobId, out _);
        }

        return result;
    }

    /// <summary>A job at You, a job at Deliver with no delivery to run, and a parked job with a worktree wait for a person or a retry, so no agent touches the worktree.</summary>
    private static bool MayRunAction(JobRecord job)
    {
        return job switch
        {
            { IsRejected: true } => false,
            { ParkedFor: not null } => job.WorktreeFolder is not null,
            _ => job.Station == Station.You || JobStateMachine.IsDelivered(job),
        };
    }

    private bool IsParkedWithWorkRunning(JobRecord job)
    {
        return job.ParkedFor is not null && _isWorkRunning(job.Id);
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

    /// <summary>Removes the marker, so the action no longer runs, and adds the stop to <c>timeline.jsonl</c>. A stop of an action that did not run adds nothing.</summary>
    private void DeleteMarker(string jobId, JobActionConfig action)
    {
        string path = MarkerPath(jobId, action);
        if (!File.Exists(path))
        {
            return;
        }

        File.Delete(path);
        JobTimeline.AppendActionStopped(_store, jobId, action.Name);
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
