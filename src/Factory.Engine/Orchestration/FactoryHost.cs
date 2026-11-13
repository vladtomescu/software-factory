using System.Collections.Concurrent;
using Factory.Engine.Clients;
using Factory.Engine.Jobs;
using Factory.Engine.Runs;

namespace Factory.Engine.Orchestration;

/// <summary>The waits of the engine's main loop. The defaults suit a real client, and tests pass shorter ones.</summary>
public sealed record FactoryHostTimings
{
    /// <summary>How often the loop looks for work to start.</summary>
    public TimeSpan Tick { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How often the engine asks the client's tickets script.</summary>
    public TimeSpan TicketPoll { get; init; } = QueueService.DefaultPollInterval;

    /// <summary>How often the engine reads the state of each open change.</summary>
    public TimeSpan ChangePoll { get; init; } = QueueService.DefaultPollInterval;

    /// <summary>How often the engine tries again the jobs that a usage limit, a login failure or an environment failure parked. A job whose work threw waits this long too.</summary>
    public TimeSpan PausedRetry { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>How long a graceful stop waits for the stop scripts of the running job actions. The bound then kills those scripts, and the engine ends.</summary>
    public TimeSpan ActionStops { get; init; } = TimeSpan.FromSeconds(60);
}

/// <summary>Work on one job threw, so the engine leaves that job alone until <paramref name="RetryAt"/>. The job stays at its station.</summary>
public sealed record JobFault(string Message, DateTimeOffset RetryAt);

/// <summary>The engine's background service for one client. It builds the services from the client's config, and its loop moves every job: it continues each job from its station after a start, asks for tickets and change states, tries paused jobs again, and starts stations and deliveries.</summary>
/// <remarks>The job files hold all state, so a forced stop loses nothing but the run in progress, which repeats. One loop starts all work and awaits the change poll, so that poll never meets a station run that starts after it looked at the job. The concurrency setting limits station runs. A delivery and a wrap-up take no slot, as Queue's count of running jobs says.</remarks>
public sealed class FactoryHost : BackgroundService
{
    public const string JobsFolderName = "jobs";

    private readonly FactoryHostTimings _timings;
    private readonly TextWriter _log;
    private readonly int _concurrency;
    private readonly ConcurrentDictionary<string, RunningWork> _work = new();
    private readonly ConcurrentDictionary<string, JobFault> _faults = new();

    private const int RefreshIdle = 0;
    private const int RefreshRequested = 1;
    private const int RefreshReadingReleases = 2;

    private DateTimeOffset _nextChangePoll = DateTimeOffset.MinValue;
    private DateTimeOffset _nextPausedRetry = DateTimeOffset.MinValue;
    private string? _lastLoopError;
    private int _refreshStage = RefreshIdle;
    private HashSet<string> _refreshReleaseJobs = [];

    /// <param name="config">The client's settings, which <see cref="ClientConfig.Load"/> checked.</param>
    /// <param name="runner">Starts every agent run.</param>
    /// <param name="commonAgentsFolder">The folder of the common role prompts.</param>
    /// <param name="timings">The loop's waits. Null uses the defaults.</param>
    /// <param name="log">Takes what an engine stop could not stop. Null uses the standard error stream.</param>
    /// <exception cref="ClientConfigException">A role has no common prompt.</exception>
    public FactoryHost(ClientConfig config, IAgentRunner runner, string commonAgentsFolder, FactoryHostTimings? timings = null, TextWriter? log = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(runner);
        _timings = timings ?? new FactoryHostTimings();
        _log = log ?? Console.Error;
        _concurrency = config.Concurrency;
        Config = config;

        ClientScripts scripts = new(config);
        JobStateMachine machine = new(config.Rounds);
        Store = new JobStore(Path.Combine(config.ClientFolder, JobsFolderName));
        Queue = new QueueService(scripts.TicketsAsync, Store, machine, config.Concurrency, _timings.TicketPoll);
        Stations = new StationRunner(config, Store, machine, runner, scripts.PrepareAsync, scripts.ChecksAsync, commonAgentsFolder);
        Actions = new JobActionService(config, Store, scripts.RunJobActionAsync, _timings.ChangePoll, _work.ContainsKey);
        Delivery = new DeliveryService(Store, machine, Stations, scripts.DeliverAsync, scripts.ChangeStateAsync, scripts.CleanupAsync, Queue.PollAsync, Actions.StopIfJobMovedOnAsync, Actions.IsStarting, Actions.StopForJobAsync);
        Releases = new ReleaseService(Store, machine, config.ReleaseScript is null ? null : scripts.ReleaseStateAsync, TimeSpan.FromMinutes(config.ReleasePollMinutes));
    }

    /// <summary>The client's settings the host runs with.</summary>
    public ClientConfig Config { get; }

    public ReleaseService Releases { get; }

    public JobStore Store { get; }

    public QueueService Queue { get; }

    public StationRunner Stations { get; }

    public DeliveryService Delivery { get; }

    public JobActionService Actions { get; }

    /// <summary>The jobs whose last work threw. The board shows the message on the job's card.</summary>
    public IReadOnlyDictionary<string, JobFault> JobFaults => _faults;

    /// <summary>How often the engine tries again the jobs that a usage limit, a login failure or an environment failure parked. The board names it.</summary>
    public TimeSpan PausedRetry => _timings.PausedRetry;

    /// <summary>His Try again now for a job that a usage limit, a login failure or an environment failure parked. The loop runs its station again on the next tick.</summary>
    /// <exception cref="InvalidOperationException">A job action runs for the job, which the retry would stop, or the job waits for none of these.</exception>
    public JobRecord TryAgainNow(string jobId)
    {
        if (Actions.HasRunningAction(jobId))
        {
            throw new InvalidOperationException($"Job {jobId} has a running action. Stop it first, then try again.");
        }

        return Stations.TryAgain(jobId);
    }

    /// <summary>True from his Refresh until the ticket poll, the change poll and the release checks it started have all ended.</summary>
    public bool IsRefreshing => Volatile.Read(ref _refreshStage) != RefreshIdle;

    /// <summary>His Refresh: asks the loop to run the ticket poll, the change poll and a release check of every merged, unreleased job now, whatever their timers say. It returns at once. A request while a refresh runs starts nothing new.</summary>
    /// <returns>True when this call started the refresh, false when one already runs.</returns>
    public bool RequestRefresh()
    {
        return Interlocked.CompareExchange(ref _refreshStage, RefreshRequested, RefreshIdle) == RefreshIdle;
    }

    /// <summary>The problem of the loop's last pass, or null when it worked. The loop keeps going, and the board shows the text.</summary>
    public string? LastLoopError => Volatile.Read(ref _lastLoopError);

    /// <summary>Stops by cancelling all work, which kills the running agents and scripts. Every job stays at its station. The running job actions then stop, within a bound, because their servers would outlive the engine.</summary>
    /// <remarks>A stop right after the start can cancel the loop before its first line runs, so the action stops run here and not at the loop's end.</remarks>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await StopRunningActionsAsync();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Task ticketPolls = Queue.RunAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
                Volatile.Write(ref _lastLoopError, null);
                await Task.Delay(_timings.Tick, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _lastLoopError, ex.Message);
                await Task.Delay(_timings.Tick, CancellationToken.None);
            }
        }

        await ticketPolls;
        await Task.WhenAll(_work.Values.Select(work => work.Task));
    }

    private async Task StopRunningActionsAsync()
    {
        using CancellationTokenSource bound = new(_timings.ActionStops);
        try
        {
            foreach (string failure in await Actions.StopAllAsync(bound.Token))
            {
                _log.WriteLine(failure);
            }
        }
        catch (Exception ex)
        {
            _log.WriteLine($"The engine could not look for running job actions at its stop: {ex.Message}");
        }
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        RemoveFinishedWork();
        StartActionStops(cancellationToken);

        if (Volatile.Read(ref _refreshStage) == RefreshRequested)
        {
            await RunRefreshPollsAsync(cancellationToken);
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (now >= _nextChangePoll)
        {
            _nextChangePoll = now + _timings.ChangePoll;
            await Delivery.PollAsync(_work.Keys.ToHashSet(), cancellationToken);
            StartWrapUps(cancellationToken);
        }

        if (now >= _nextPausedRetry)
        {
            _nextPausedRetry = now + _timings.PausedRetry;
            ReleasePausedJobs();
        }

        StartDeliveries(cancellationToken);
        StartReleaseChecks(now, cancellationToken);
        StartStations(cancellationToken);
        EndRefreshWhenReleasesRead(now);
    }

    /// <summary>The loop runs the polls of a refresh itself, so the change poll never meets a station run that starts after it looked at the job. The release checks follow as tracked work through <see cref="StartReleaseChecks"/>, because <see cref="ReleaseService.MakeAllDue"/> makes each due. The stage moves on even when a poll throws, so a failure never leaves the board refreshing.</summary>
    private async Task RunRefreshPollsAsync(CancellationToken cancellationToken)
    {
        try
        {
            Releases.MakeAllDue();
            _nextChangePoll = DateTimeOffset.UtcNow + _timings.ChangePoll;
            await Task.WhenAll(Queue.PollNowAsync(cancellationToken), Delivery.PollAsync(_work.Keys.ToHashSet(), cancellationToken));
            StartWrapUps(cancellationToken);
        }
        finally
        {
            _refreshReleaseJobs = [.. Releases.GetDueChecks(DateTimeOffset.UtcNow).Select(job => job.Id)];
            Volatile.Write(ref _refreshStage, RefreshReadingReleases);
        }
    }

    /// <summary>The refresh ends once each job it waits for has run its check. A job that cannot start now, because a fault holds it back, is not waited for.</summary>
    private void EndRefreshWhenReleasesRead(DateTimeOffset now)
    {
        if (Volatile.Read(ref _refreshStage) != RefreshReadingReleases)
        {
            return;
        }

        HashSet<string> due = [.. Releases.GetDueChecks(now).Select(job => job.Id)];
        if (_refreshReleaseJobs.All(id => !_work.ContainsKey(id) && (!due.Contains(id) || !IsFree(id))))
        {
            Volatile.Write(ref _refreshStage, RefreshIdle);
        }
    }

    /// <summary>A release check reads the code host, so it runs as tracked work and the loop goes on. Each job waits the client's release interval between two checks.</summary>
    private void StartReleaseChecks(DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (JobRecord job in Releases.GetDueChecks(now).Where(job => IsFree(job.Id)))
        {
            StartWork(job.Id, holdsSlot: false, token => Releases.CheckAsync(job.Id, token), cancellationToken);
        }
    }

    private void RemoveFinishedWork()
    {
        foreach (string jobId in _work.Where(entry => entry.Value.Task.IsCompleted).Select(entry => entry.Key).ToList())
        {
            _work.TryRemove(jobId, out _);
        }
    }

    /// <summary>A job that parks again costs one short run or one script, so every paused job gets its try. A job with a running action waits, because the retry would stop the action. It gets its try at the next interval after the action stops.</summary>
    private void ReleasePausedJobs()
    {
        foreach (JobRecord job in Store.LoadAll().Where(job => job.ParkedFor is ParkReason.UsageLimit or ParkReason.Environment && !_work.ContainsKey(job.Id) && !Actions.HasRunningAction(job.Id)))
        {
            Stations.TryAgain(job.Id);
        }
    }

    /// <summary>A job that moved on can wait a long time for a slot, and its job action must not run on until then. <see cref="GuardAsync"/> does the stopping.</summary>
    private void StartActionStops(CancellationToken cancellationToken)
    {
        foreach (string jobId in Actions.GetJobsToStop().Where(IsFree))
        {
            StartWork(jobId, holdsSlot: false, _ => Task.CompletedTask, cancellationToken);
        }
    }

    private void StartDeliveries(CancellationToken cancellationToken)
    {
        foreach (JobRecord job in Delivery.GetPendingDeliveries().Where(job => IsFree(job.Id)))
        {
            StartWork(job.Id, holdsSlot: false, token => Delivery.DeliverAsync(job.Id, token), cancellationToken);
        }
    }

    /// <summary>A wrap-up can hold a findings run for its whole time limit, so it runs as tracked work and the loop goes on. It starts on the change poll's interval, so a step that keeps failing waits that long.</summary>
    private void StartWrapUps(CancellationToken cancellationToken)
    {
        foreach (JobRecord job in Delivery.GetPendingWrapUps().Where(job => IsFree(job.Id)))
        {
            StartWork(job.Id, holdsSlot: false, token => Delivery.WrapUpAsync(job.Id, token), cancellationToken);
        }
    }

    /// <summary>A job that already left the queue goes first, because the queue counts it as running. A job back at Build can exceed the queue's count, so the loop counts its own runs too.</summary>
    private void StartStations(CancellationToken cancellationToken)
    {
        int free = _concurrency - _work.Values.Count(work => work.HoldsSlot);
        if (free <= 0)
        {
            return;
        }

        IEnumerable<JobRecord> underway = Store.LoadAll().Where(job => job is { ParkedFor: null, IsRejected: false, Station: Station.Spec or Station.Build or Station.Verify or Station.Review });
        foreach (JobRecord job in underway.Concat(Queue.GetStartable()).Where(job => IsFree(job.Id)).Take(free))
        {
            StartWork(job.Id, holdsSlot: true, token => Stations.RunAsync(job.Id, token), cancellationToken);
        }
    }

    private bool IsFree(string jobId)
    {
        return !_work.ContainsKey(jobId) && !(_faults.TryGetValue(jobId, out JobFault? fault) && fault.RetryAt > DateTimeOffset.UtcNow);
    }

    private void StartWork(string jobId, bool holdsSlot, Func<CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        _work[jobId] = new RunningWork(Task.Run(() => GuardAsync(jobId, work, cancellationToken), CancellationToken.None), holdsSlot);
    }

    /// <summary>A job that moved on stops its job actions before anything else touches its worktree. Work that throws would otherwise restart at the next tick and spend a new run each time, so the job waits as a paused job does.</summary>
    private async Task GuardAsync(string jobId, Func<CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        try
        {
            await Actions.StopIfJobMovedOnAsync(jobId, cancellationToken);
            await work(cancellationToken);
            _faults.TryRemove(jobId, out _);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The engine stops, and the job stays at its station.
        }
        catch (Exception ex)
        {
            _faults[jobId] = new JobFault(ex.Message, DateTimeOffset.UtcNow + _timings.PausedRetry);
        }
    }

    private sealed record RunningWork(Task Task, bool HoldsSlot);
}
