using System.Collections.Concurrent;
using System.Text.Json;
using Factory.Engine.Clients;
using Factory.Engine.Jobs;

namespace Factory.Engine.Orchestration;

/// <summary>Watches the merged jobs until their change reaches a release. The board lists a merged job as not released, and the job leaves the board at the release. Its folder stays.</summary>
/// <remarks>A job gets its first check once its wrap-up has ended, then one per interval. The times live in memory, so a restart checks each job again at once. Without a release script, a merged job counts as released once its wrap-up has ended.</remarks>
public sealed class ReleaseService
{
    private const string ReleasedField = "released";

    private readonly JobStore _store;
    private readonly JobStateMachine _machine;
    private readonly Func<string, CancellationToken, Task<ScriptResult>>? _releaseState;
    private readonly TimeSpan _interval;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _nextChecks = new();
    private readonly ConcurrentDictionary<string, string> _problems = new();

    /// <param name="store">The job folders.</param>
    /// <param name="machine">Decides the move.</param>
    /// <param name="releaseState">Calls the client's release script. Pass <c>ClientScripts.ReleaseStateAsync</c>, or null when the client has none.</param>
    /// <param name="interval">The wait between two checks of one job.</param>
    public ReleaseService(JobStore store, JobStateMachine machine, Func<string, CancellationToken, Task<ScriptResult>>? releaseState, TimeSpan interval)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        _store = store;
        _machine = machine;
        _releaseState = releaseState;
        _interval = interval;
    }

    /// <summary>What the last check could not read per job. The engine checks again at the next interval, and the board shows the text.</summary>
    public IReadOnlyDictionary<string, string> Problems => _problems;

    /// <summary>Returns the merged jobs whose wrap-up has ended, that are not released yet, and whose next check is due.</summary>
    public IReadOnlyList<JobRecord> GetDueChecks(DateTimeOffset now)
    {
        return _store.LoadAll()
            .Where(job => job is { Station: Station.Merged, IsReleased: false } && IsWrappedUp(job) && (!_nextChecks.TryGetValue(job.Id, out DateTimeOffset next) || next <= now))
            .ToList();
    }

    /// <summary>Drops every wait, so each merged, unreleased job is due at its next look. His Refresh uses it to read all of them now.</summary>
    public void MakeAllDue()
    {
        _nextChecks.Clear();
    }

    /// <summary>Asks the client's release script about one merged job and moves it when its change reached a release. A script that fails or prints no answer leaves the job as it is until the next interval.</summary>
    public async Task CheckAsync(string jobId, CancellationToken cancellationToken = default)
    {
        _nextChecks[jobId] = DateTimeOffset.UtcNow + _interval;
        JobRecord? job = _store.Load(jobId);
        if (job is not { Station: Station.Merged, IsReleased: false })
        {
            return;
        }

        if (_releaseState is null)
        {
            _store.Save(_machine.Apply(job, new JobMove.Released()));

            return;
        }

        ScriptResult result = await _releaseState(_store.GetJobFolder(jobId), cancellationToken);
        if (result.Outcome != ScriptOutcome.Success)
        {
            _problems[jobId] = $"The release script failed with exit code {result.ExitCode}: {result.Stderr.Trim()}";

            return;
        }

        if (result.Json is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty(ReleasedField, out JsonElement released) || released.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            _problems[jobId] = $"The release script must print '{ReleasedField}' as true or false. It printed: {result.Stdout.Trim()}";

            return;
        }

        _problems.TryRemove(jobId, out _);
        if (released.ValueKind == JsonValueKind.True)
        {
            _store.Save(_machine.Apply(job, new JobMove.Released()));
            _nextChecks.TryRemove(jobId, out _);
        }
    }

    private bool IsWrappedUp(JobRecord job)
    {
        return File.Exists(Path.Combine(_store.GetJobFolder(job.Id), DeliveryService.CleanupFileName));
    }
}
