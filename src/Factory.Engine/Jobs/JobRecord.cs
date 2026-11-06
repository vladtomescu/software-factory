namespace Factory.Engine.Jobs;

/// <summary>The engine's record of one ticket. Only <see cref="JobStateMachine"/> produces a new state from an existing one.</summary>
public sealed record JobRecord
{
    public required string Id { get; init; }

    public required string TicketId { get; init; }

    public required string TicketUrl { get; init; }

    public required string Title { get; init; }

    public Station Station { get; init; } = Station.Queue;

    /// <summary>What the job waits for while it is in the parked lane, otherwise null. The job keeps its <see cref="Station"/> and returns there.</summary>
    public ParkReason? ParkedFor { get; init; }

    /// <summary>Why the job parked, failed its round or returned to You. The next move clears it, so it always describes the latest move.</summary>
    public string? Reason { get; init; }

    /// <summary>The job's worktree, which the client's prepare script created. Null until the job starts.</summary>
    public string? WorktreeFolder { get; init; }

    /// <summary>The current round in this budget, counted from 1. At Spec it counts the spec writer's failed runs, so it stays 0 on a clean spec.</summary>
    public int Round { get; init; }

    /// <summary>The rounds of this budget the spec writer used. They do not count as failed builder rounds.</summary>
    public int SpecRounds { get; init; }

    /// <summary>The model the job's risk routes the builder to. Read the model of a round from <see cref="JobStateMachine.BuilderModel"/>.</summary>
    public string? RoutedBuilderModel { get; init; }

    /// <summary>True after Reject. The job stays off the board's stations until Retry.</summary>
    public bool IsRejected { get; init; }

    /// <summary>The address of the open change, otherwise null.</summary>
    public string? ChangeUrl { get; init; }

    /// <summary>The next step the client's deliver script returned for the open change, otherwise null.</summary>
    public string? ChangeNextStep { get; init; }
}
