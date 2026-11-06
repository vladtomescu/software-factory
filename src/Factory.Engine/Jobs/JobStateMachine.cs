namespace Factory.Engine.Jobs;

/// <summary>One event that asks a job to change state. <see cref="JobStateMachine.Apply"/> decides whether the job's current state allows it.</summary>
public abstract record JobMove
{
    private JobMove()
    {
    }

    /// <summary>The client's prepare script created the job's worktree, so the spec can start.</summary>
    public sealed record Start(string WorktreeFolder) : JobMove;

    public sealed record SpecReady(string BuilderModel) : JobMove;

    public sealed record BuildReady : JobMove;

    public sealed record VerifyPassed : JobMove;

    public sealed record ReviewPassed : JobMove;

    /// <summary>The current round failed: the spec writer's run, the build, the gate, the verifier, a reviewer, or the gate or sync during delivery.</summary>
    public sealed record FailRound(string Reason) : JobMove;

    public sealed record Approve : JobMove;

    public sealed record Feedback : JobMove;

    public sealed record Reject : JobMove;

    public sealed record Retry : JobMove;

    /// <summary>The deliver script opened or updated the change.</summary>
    public sealed record ChangeOpened(string Url, string NextStep) : JobMove;

    public sealed record ChangeMerged : JobMove;

    public sealed record ChangeClosed(string Reason) : JobMove;

    public sealed record Park(ParkReason For, string Reason) : JobMove;

    public sealed record BlockersDone : JobMove;

    public sealed record Answer : JobMove;

    /// <summary>The engine tries again after a usage limit or an environment failure.</summary>
    public sealed record TryAgain : JobMove;
}

/// <summary>The job's current state does not allow the requested move.</summary>
public sealed class IllegalJobMoveException(JobRecord job, JobMove move)
    : InvalidOperationException($"Job {job.Id} at {job.Station} (parked for: {job.ParkedFor?.ToString() ?? "nothing"}, rejected: {job.IsRejected}) refuses {move.GetType().Name}.");

/// <summary>The only place that decides how a job moves. It holds no I/O: callers save the returned record.</summary>
public sealed class JobStateMachine
{
    public const int DefaultMaxRounds = 3;

    private const string SonnetModel = "sonnet";
    private const string OpusModel = "opus";
    private const int FailedRoundsBeforeOpus = 2;

    private readonly int _maxRounds;

    public JobStateMachine(int maxRounds = DefaultMaxRounds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRounds, 1);
        _maxRounds = maxRounds;
    }

    /// <summary>Returns the job's state after the move.</summary>
    /// <exception cref="IllegalJobMoveException">The job's current state does not allow the move.</exception>
    public JobRecord Apply(JobRecord job, JobMove move)
    {
        JobRecord? moved = move switch
        {
            JobMove.Start start when IsActiveAt(job, Station.Queue) => Enter(job, Station.Spec) with { WorktreeFolder = start.WorktreeFolder },
            JobMove.SpecReady ready when IsActiveAt(job, Station.Spec) => Enter(job, Station.Build) with { Round = Math.Min(job.Round + 1, _maxRounds), SpecRounds = job.Round, RoutedBuilderModel = ready.BuilderModel },
            JobMove.BuildReady when IsActiveAt(job, Station.Build) => Enter(job, Station.Verify),
            JobMove.VerifyPassed when IsActiveAt(job, Station.Verify) => Enter(job, Station.Review),
            JobMove.ReviewPassed when IsActiveAt(job, Station.Review) => Enter(job, Station.You),
            JobMove.FailRound failed when IsActiveAt(job, Station.Spec) => FailSpec(job, failed.Reason),
            JobMove.FailRound failed when IsActive(job) && job.Station is Station.Build or Station.Verify or Station.Review or Station.Deliver => FailRound(job, failed.Reason),
            JobMove.Approve when IsActiveAt(job, Station.You) => Enter(job, Station.Deliver),
            JobMove.Feedback when IsActiveAt(job, Station.You) => Enter(job, Station.Build) with { Round = 1, SpecRounds = 0 },
            JobMove.Reject when IsActiveAt(job, Station.You) => job with { IsRejected = true, Reason = null },
            JobMove.Retry when job.IsRejected => Restart(job),
            JobMove.ChangeOpened opened when IsActiveAt(job, Station.Deliver) => job with { ChangeUrl = opened.Url, ChangeNextStep = opened.NextStep, Reason = null },
            JobMove.ChangeMerged when HasOpenChangeAtDeliver(job) => Enter(job, Station.Merged) with { ParkedFor = null },
            JobMove.ChangeClosed closed when IsActiveAt(job, Station.Deliver) && job.ChangeUrl is not null => job with { Station = Station.You, Reason = closed.Reason, ChangeUrl = null, ChangeNextStep = null },
            JobMove.Park park when CanPark(job, park.For) => job with { ParkedFor = park.For, Reason = park.Reason },
            JobMove.BlockersDone when job.ParkedFor is ParkReason.Blocker => Unpark(job),
            JobMove.Answer when job.ParkedFor is ParkReason.Question or ParkReason.Command => Unpark(job),
            JobMove.TryAgain when job.ParkedFor is ParkReason.UsageLimit or ParkReason.Environment => Unpark(job),
            _ => null,
        };

        return moved ?? throw new IllegalJobMoveException(job, move);
    }

    /// <summary>Returns the model for the job's current round: a job routed to sonnet steps up to opus after two failed builder rounds in this budget. Rounds the spec writer used do not count.</summary>
    /// <exception cref="InvalidOperationException">The job has no routed builder model yet, because its spec is not ready.</exception>
    public static string BuilderModel(JobRecord job)
    {
        string routedModel = job.RoutedBuilderModel ?? throw new InvalidOperationException($"Job {job.Id} has no routed builder model yet.");
        int failedBuilderRounds = job.Round - 1 - job.SpecRounds;

        return routedModel == SonnetModel && failedBuilderRounds >= FailedRoundsBeforeOpus ? OpusModel : routedModel;
    }

    private JobRecord FailRound(JobRecord job, string reason)
    {
        return job.Round >= _maxRounds
            ? job with { Station = Station.You, Reason = reason }
            : job with { Station = Station.Build, Round = job.Round + 1, Reason = reason };
    }

    /// <summary>A failed spec writer run uses a round. At the limit the job parks for his answer, because no build exists that could go to You.</summary>
    private JobRecord FailSpec(JobRecord job, string reason)
    {
        int round = Math.Min(job.Round + 1, _maxRounds);

        return round == _maxRounds
            ? job with { Round = round, ParkedFor = ParkReason.Question, Reason = reason }
            : job with { Round = round, Reason = reason };
    }

    private static JobRecord Enter(JobRecord job, Station station)
    {
        return job with { Station = station, Reason = null };
    }

    private static JobRecord Unpark(JobRecord job)
    {
        return job with { ParkedFor = null, Reason = null };
    }

    private static JobRecord Restart(JobRecord job)
    {
        return job with { Station = Station.Queue, IsRejected = false, WorktreeFolder = null, Round = 0, SpecRounds = 0, RoutedBuilderModel = null, ChangeUrl = null, ChangeNextStep = null, Reason = null };
    }

    private static bool IsActive(JobRecord job)
    {
        return job.ParkedFor is null && !job.IsRejected;
    }

    private static bool IsActiveAt(JobRecord job, Station station)
    {
        return IsActive(job) && job.Station == station;
    }

    /// <summary>A merge counts also while the job parks for an environment failure: he merges in the code host, whatever the engine's state.</summary>
    private static bool HasOpenChangeAtDeliver(JobRecord job)
    {
        return job.Station == Station.Deliver && !job.IsRejected && job.ChangeUrl is not null && job.ParkedFor is null or ParkReason.Environment;
    }

    private static bool CanPark(JobRecord job, ParkReason reason)
    {
        return IsActive(job) && (reason, job.Station) is
            (ParkReason.Blocker, Station.Queue)
            or (ParkReason.Question, Station.Spec or Station.Build)
            or (ParkReason.Command, Station.Build)
            or (ParkReason.UsageLimit, Station.Spec or Station.Build or Station.Verify or Station.Review)
            or (ParkReason.Environment, Station.Spec or Station.Verify or Station.Deliver);
    }
}
