namespace Factory.Engine.Jobs;

/// <summary>One event that asks a job to change state. <see cref="JobStateMachine.Apply"/> decides whether the job's current state allows it.</summary>
public abstract record JobMove
{
    private JobMove()
    {
    }

    /// <summary>The client's prepare script created the job's worktree, so the spec can start.</summary>
    public sealed record Start(string WorktreeFolder, string TargetBranch) : JobMove;

    /// <summary>The spec is ready for the build. When <c>specApproval</c> lists its risk, a person approved it first. The risk the spec writer rated and the builder model that risk routes to stay on the job.</summary>
    public sealed record SpecReady(string BuilderModel, JobRisk Risk) : JobMove;

    public sealed record BuildReady : JobMove;

    public sealed record VerifyPassed : JobMove;

    /// <summary>The review passed and the job goes to You. <see cref="Reason"/> names a problem with the summary, which costs no round, because the builder cannot fix it.</summary>
    public sealed record ReviewPassed(string? Reason = null) : JobMove;

    /// <summary>The current round failed: the spec writer's run, the build, the gate, the verifier, a reviewer, or the gate or sync during delivery.</summary>
    public sealed record FailRound(string Reason) : JobMove;

    /// <summary>He posts the job from You or from the local shelf: sync, gate, push and change follow at Deliver.</summary>
    public sealed record Post : JobMove;

    /// <summary>He sends the job back to Build, from You or from Deliver once no delivery runs. An open change stays open, and the next delivery updates it.</summary>
    public sealed record Feedback : JobMove;

    public sealed record Reject : JobMove;

    /// <summary>He keeps the finished job at You on his machine. It moves to the local shelf, and nothing reaches the code host. Post, Back to review and Reject stay open there.</summary>
    public sealed record KeepLocal : JobMove;

    /// <summary>He allows the job at You, or on the local shelf, to change these protected paths. The gate then lets them pass.</summary>
    public sealed record AllowProtectedPaths(IReadOnlyList<string> Paths) : JobMove;

    /// <summary>He takes a job from the local shelf back to You, with nothing else changed.</summary>
    public sealed record BackToReview : JobMove;

    public sealed record Retry : JobMove;

    /// <summary>He asks to bring the moved target branch into the open change and push it.</summary>
    public sealed record Resync : JobMove;

    /// <summary>The deliver script took the commits that came into the job branch from outside the factory. The job returns to You for his review, and the open change stays open.</summary>
    public sealed record BranchTaken(string Reason) : JobMove;

    /// <summary>The deliver script opened or updated the change.</summary>
    public sealed record ChangeOpened(string Url, string NextStep) : JobMove;

    /// <summary>The client's merge script ran his merge. The job waits for the code host to confirm it.</summary>
    public sealed record MergeSent(DateTimeOffset At) : JobMove;

    /// <summary>The code host still shows the change open long after his merge, so the job waits for his merge again.</summary>
    public sealed record MergeUnconfirmed(string Reason) : JobMove;

    public sealed record ChangeMerged : JobMove;

    public sealed record ChangeClosed(string Reason) : JobMove;

    /// <summary>The merged change reached a release, as the client's release script read it.</summary>
    public sealed record Released : JobMove;

    /// <summary>The job parks. <paramref name="OpenBlockers"/> names what a job parked for a blocker waits on.</summary>
    public sealed record Park(ParkReason For, string Reason, bool IsLoginFailure = false, IReadOnlyList<BlockerLink>? OpenBlockers = null) : JobMove;

    public sealed record BlockersDone : JobMove;

    /// <summary>He asks for this queued job to take the next free slot.</summary>
    public sealed record RunNext(DateTimeOffset At) : JobMove;

    public sealed record Answer : JobMove;

    /// <summary>The engine tries again after a usage limit or an environment failure.</summary>
    public sealed record TryAgain : JobMove;
}

/// <summary>The job's current state does not allow the requested move.</summary>
public sealed class IllegalJobMoveException(JobRecord job, JobMove move)
    : InvalidOperationException($"Job {job.Id} at {job.Station} (parked for: {job.ParkedFor?.ToString() ?? "nothing"}, rejected: {job.IsRejected}, kept local: {job.IsKeptLocal}) refuses {move.GetType().Name}.");

/// <summary>The builder model a job steps up to after failed rounds: a job routed to <see cref="From"/> moves to <see cref="To"/>. In <c>client.json</c> it is <c>stepUp</c> with <c>from</c> and <c>to</c>.</summary>
public sealed record BuilderStepUp(string From, string To)
{
    public static readonly BuilderStepUp Default = new("sonnet", "opus");
}

/// <summary>The only place that decides how a job moves. It holds no I/O: callers save the returned record.</summary>
public sealed class JobStateMachine
{
    public const int DefaultMaxRounds = 3;

    private const int FailedRoundsBeforeStepUp = 2;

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
            JobMove.Start start when IsActiveAt(job, Station.Queue) => Enter(job, Station.Spec) with { WorktreeFolder = start.WorktreeFolder, TargetBranch = start.TargetBranch, RunNextAt = null },
            JobMove.SpecReady ready when IsActiveAt(job, Station.Spec) => Enter(job, Station.Build) with { Round = Math.Min(job.Round + 1, _maxRounds), SpecRounds = job.Round, RoutedBuilderModel = ready.BuilderModel, Risk = ready.Risk, SpecApproval = null },
            JobMove.BuildReady when IsActiveAt(job, Station.Build) => Enter(job, Station.Verify),
            JobMove.VerifyPassed when IsActiveAt(job, Station.Verify) => Enter(job, Station.Review),
            JobMove.ReviewPassed passed when IsActiveAt(job, Station.Review) => Enter(job, Station.You) with { Reason = passed.Reason },
            JobMove.FailRound failed when IsActiveAt(job, Station.Spec) => FailSpec(job, failed.Reason),
            JobMove.FailRound failed when IsActive(job) && job.Station is Station.Build or Station.Verify or Station.Review or Station.Deliver => FailRound(job, failed.Reason),
            JobMove.Post when IsActiveAt(job, Station.You) || IsKeptLocalAtYou(job) => Enter(job, Station.Deliver) with { IsDeliveryPending = true, IsKeptLocal = false },
            JobMove.Feedback when IsActiveAt(job, Station.You) || IsDelivered(job) => Enter(job, Station.Build) with { Round = 1, SpecRounds = 0, AllowedProtectedPaths = [], GateFingerprint = null },
            JobMove.Reject when (IsActiveAt(job, Station.You) || IsKeptLocalAtYou(job)) && job.ChangeUrl is null => job with { IsRejected = true, IsKeptLocal = false, Reason = null },
            JobMove.KeepLocal when IsActiveAt(job, Station.You) => job with { IsKeptLocal = true },
            JobMove.AllowProtectedPaths allowed when (IsActiveAt(job, Station.You) || IsKeptLocalAtYou(job)) && allowed.Paths.Count > 0 => job with { AllowedProtectedPaths = [.. job.AllowedProtectedPaths.Union(allowed.Paths, StringComparer.OrdinalIgnoreCase)], Reason = null },
            JobMove.BackToReview when job.IsKeptLocal => job with { IsKeptLocal = false },
            JobMove.Retry when job.IsRejected => Restart(job),
            JobMove.Resync when IsDelivered(job) && job.ChangeUrl is not null => job with { IsDeliveryPending = true, Reason = null },
            JobMove.BranchTaken taken when IsDelivered(job) && job.ChangeUrl is not null => job with { Station = Station.You, Reason = taken.Reason, ChangeNextStep = null, IsDeliveryPending = false },
            JobMove.ChangeOpened opened when IsActiveAt(job, Station.Deliver) => job with { ChangeUrl = opened.Url, ChangeNextStep = opened.NextStep, IsDeliveryPending = false, Reason = null },
            JobMove.MergeSent sent when IsDelivered(job) && job is { ChangeUrl: not null, ChangeNextStep: not null } => job with { MergeSentAt = sent.At, Reason = null },
            JobMove.MergeUnconfirmed unconfirmed when job is { Station: Station.Deliver, MergeSentAt: not null } => job with { MergeSentAt = null, Reason = unconfirmed.Reason },
            JobMove.ChangeMerged when HasOpenChange(job) => Enter(job, Station.Merged) with { ParkedFor = null, IsLoginFailure = false, IsDeliveryPending = false, IsKeptLocal = false, MergeSentAt = null },
            JobMove.ChangeClosed closed when HasOpenChange(job) => job with { Station = Station.You, ParkedFor = null, IsLoginFailure = false, IsDeliveryPending = false, IsKeptLocal = false, Reason = closed.Reason, ChangeUrl = null, ChangeNextStep = null, MergeSentAt = null },
            JobMove.Released when job is { Station: Station.Merged, IsReleased: false } => job with { IsReleased = true },
            JobMove.Park park when CanPark(job, park.For) => job with { ParkedFor = park.For, Reason = park.Reason, IsLoginFailure = park.IsLoginFailure, OpenBlockers = park.OpenBlockers ?? [] },
            JobMove.BlockersDone when job.ParkedFor is ParkReason.Blocker => Unpark(job),
            JobMove.RunNext next when IsActiveAt(job, Station.Queue) => job with { RunNextAt = next.At },
            JobMove.Answer when job.ParkedFor is ParkReason.Question or ParkReason.Command => Unpark(job),
            JobMove.TryAgain when job.ParkedFor is ParkReason.UsageLimit or ParkReason.Environment => Unpark(job),
            _ => null,
        };

        return moved ?? throw new IllegalJobMoveException(job, move);
    }

    /// <summary>Returns the job with the denied commands added, each one once. Denials change no station, so this is no move.</summary>
    public static JobRecord RecordDenied(JobRecord job, IEnumerable<string> commands)
    {
        return job with { DeniedCommands = [.. job.DeniedCommands.Union(commands)] };
    }

    /// <summary>Returns the job with the worktree fingerprint that later checks compare with. Null clears it. A fingerprint changes no station, so this is no move.</summary>
    public static JobRecord RecordGateFingerprint(JobRecord job, string? fingerprint)
    {
        return job with { GateFingerprint = fingerprint };
    }

    /// <summary>Returns the job with its baseline gate done, so the baseline never runs again for it. The flag changes no station, so this is no move.</summary>
    public static JobRecord RecordBaselineGateDone(JobRecord job)
    {
        return job with { IsBaselineGateDone = true };
    }

    /// <summary>Returns the job with its spec approval asked, approved or cleared. The approval changes no station, so this is no move.</summary>
    public static JobRecord RecordSpecApproval(JobRecord job, SpecApproval? approval)
    {
        return job with { SpecApproval = approval };
    }

    /// <summary>Returns the model for the job's current round: a job routed to the step-up's first model steps up to its second after two failed builder rounds in this budget. Rounds the spec writer used do not count.</summary>
    /// <param name="job">The job.</param>
    /// <param name="stepUp">The client's step-up. Null takes <see cref="BuilderStepUp.Default"/>.</param>
    /// <exception cref="InvalidOperationException">The job has no routed builder model yet, because its spec is not ready.</exception>
    public static string BuilderModel(JobRecord job, BuilderStepUp? stepUp = null)
    {
        string routedModel = job.RoutedBuilderModel ?? throw new InvalidOperationException($"Job {job.Id} has no routed builder model yet.");
        int failedBuilderRounds = job.Round - 1 - job.SpecRounds;
        BuilderStepUp rule = stepUp ?? BuilderStepUp.Default;

        return routedModel == rule.From && failedBuilderRounds >= FailedRoundsBeforeStepUp ? rule.To : routedModel;
    }

    /// <summary>Tells whether the job holds a change that he can still merge or close in the code host. A pushed change stays open while the job builds again, parks or waits at You, so a merge or a close counts at each of those states.</summary>
    public static bool HasOpenChange(JobRecord job)
    {
        return job is { ChangeUrl: not null, IsRejected: false, Station: Station.Build or Station.Verify or Station.Review or Station.You or Station.Deliver };
    }

    private JobRecord FailRound(JobRecord job, string reason)
    {
        return job.Round >= _maxRounds
            ? job with { Station = Station.You, IsDeliveryPending = false, Reason = reason }
            : job with { Station = Station.Build, Round = job.Round + 1, IsDeliveryPending = false, Reason = reason };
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
        return job with { ParkedFor = null, IsLoginFailure = false, Reason = null, OpenBlockers = [] };
    }

    private static JobRecord Restart(JobRecord job)
    {
        return job with { Station = Station.Queue, IsRejected = false, WorktreeFolder = null, TargetBranch = null, DeniedCommands = [], AllowedProtectedPaths = [], GateFingerprint = null, IsBaselineGateDone = false, SpecApproval = null, Round = 0, SpecRounds = 0, RoutedBuilderModel = null, Risk = null, ChangeUrl = null, ChangeNextStep = null, Reason = null };
    }

    private static bool IsActive(JobRecord job)
    {
        return job.ParkedFor is null && !job.IsRejected && !job.IsKeptLocal;
    }

    /// <summary>Tells whether the job waits on the local shelf at You, so Post, Back to review and Reject apply.</summary>
    private static bool IsKeptLocalAtYou(JobRecord job)
    {
        return job is { IsKeptLocal: true, Station: Station.You, ParkedFor: null, IsRejected: false };
    }

    private static bool IsActiveAt(JobRecord job, Station station)
    {
        return IsActive(job) && job.Station == station;
    }

    /// <summary>Tells whether the job waits at Deliver with no delivery to run and no merge sent, so he can test its change or send it back.</summary>
    public static bool IsDelivered(JobRecord job)
    {
        return IsActiveAt(job, Station.Deliver) && !job.IsDeliveryPending && job.MergeSentAt is null;
    }

    private static bool CanPark(JobRecord job, ParkReason reason)
    {
        return IsActive(job) && (reason, job.Station) is
            (ParkReason.Blocker, Station.Queue)
            or (ParkReason.Question, Station.Spec or Station.Build)
            or (ParkReason.Command, Station.Build)
            or (ParkReason.UsageLimit, Station.Spec or Station.Build or Station.Verify or Station.Review)
            or (ParkReason.Environment, Station.Queue or Station.Spec or Station.Build or Station.Verify or Station.Review or Station.Deliver);
    }
}
