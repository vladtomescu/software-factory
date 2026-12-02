using System.Text.Json.Serialization;

namespace Factory.Engine.Jobs;

/// <summary>The engine's record of one ticket. Only <see cref="JobStateMachine"/> produces a new state from an existing one. It holds no ticket text, because agents read this file: the title stays on the first quoted line of <c>ticket.md</c>.</summary>
public sealed record JobRecord
{
    public required string Id { get; init; }

    public required string TicketId { get; init; }

    public required string TicketUrl { get; init; }

    public Station Station { get; init; } = Station.Queue;

    /// <summary>What the job waits for while it is in the parked lane, otherwise null. The job keeps its <see cref="Station"/> and returns there.</summary>
    public ParkReason? ParkedFor { get; init; }

    /// <summary>True while the job waits at <see cref="ParkReason.UsageLimit"/> because the login failed, and not because a usage limit is reached.</summary>
    public bool IsLoginFailure { get; init; }

    /// <summary>Why the job parked, failed its round or returned to You. The next move clears it, so it always describes the latest move.</summary>
    public string? Reason { get; init; }

    /// <summary>The blockers a job parked for <see cref="ParkReason.Blocker"/> waits on, as the client's tickets script named them. Empty otherwise, and empty when the script names none.</summary>
    public IReadOnlyList<BlockerLink> OpenBlockers { get; init; } = [];

    /// <summary>When he asked this queued job to start before the others, otherwise null. The latest ask starts first.</summary>
    public DateTimeOffset? RunNextAt { get; init; }

    /// <summary>The job's worktree, which the client's prepare script created. Null until the job starts.</summary>
    public string? WorktreeFolder { get; init; }

    /// <summary>The git reference the job's change targets, as the client's prepare script named it. Null until the job starts. The engine reads the job's diff against it.</summary>
    public string? TargetBranch { get; init; }

    /// <summary>The current round in this budget, counted from 1. At Spec it counts the spec writer's failed runs, so it stays 0 on a clean spec.</summary>
    public int Round { get; init; }

    /// <summary>The rounds of this budget the spec writer used. They do not count as failed builder rounds.</summary>
    public int SpecRounds { get; init; }

    /// <summary>The model the job's risk routes the builder to. Read the model of a round from <see cref="JobStateMachine.BuilderModel"/>.</summary>
    public string? RoutedBuilderModel { get; init; }

    /// <summary>The risk the spec writer rated, which routes the reviewer and verifier models. Null until the spec is ready. It survives a restart and a Feedback round.</summary>
    public JobRisk? Risk { get; init; }

    /// <summary>Each command the job's runs were denied, once. <c>runs.jsonl</c> holds them per run.</summary>
    public IReadOnlyList<string> DeniedCommands { get; init; } = [];

    /// <summary>The protected paths he allowed this job to change, as the diff named them at his click. The gate lets these exact paths pass. Feedback and Retry clear them.</summary>
    public IReadOnlyList<string> AllowedProtectedPaths { get; init; } = [];

    /// <summary>The worktree's fingerprint at the last gate that passed, or at the Post he repeated after a refusal. Later checks compare the worktree with it. Null means no check, and a builder run, Feedback and Retry clear it.</summary>
    public string? GateFingerprint { get; init; }

    /// <summary>True once the client's checks ran on the job's fresh worktree before its spec and passed or failed the work. That baseline then never runs again for the job. Retry clears it, and Feedback keeps it.</summary>
    public bool IsBaselineGateDone { get; init; }

    /// <summary>Where the ready spec stands in its approval, while the client's <c>specApproval</c> lists its risk. Null means no approval is open. The move to Build and Retry clear it.</summary>
    public SpecApproval? SpecApproval { get; init; }

    /// <summary>True while he keeps the finished job local, on the "Finished, not posted" shelf. It keeps its station at You, its worktree, branch and proofs, and nothing reaches the code host until Post.</summary>
    public bool IsKeptLocal { get; init; }

    /// <summary>Reads the flag of a <c>job.json</c> written before Keep local replaced Hold, so a held job lands on the local shelf. The engine never writes it.</summary>
    [JsonPropertyName("IsOnHold")]
    public bool WasOnHold
    {
        init => IsKeptLocal |= value;
    }

    /// <summary>True after Reject. The job stays off the board's stations until Retry.</summary>
    public bool IsRejected { get; init; }

    /// <summary>True from Post or Resync until the deliver script opened or updated the change, or the delivery failed its round. A restart continues a pending delivery.</summary>
    public bool IsDeliveryPending { get; init; }

    /// <summary>The address of the open change, otherwise null.</summary>
    public string? ChangeUrl { get; init; }

    /// <summary>The next step the client's deliver script returned for the open change, otherwise null.</summary>
    public string? ChangeNextStep { get; init; }

    /// <summary>When his Merge click ran the client's merge script with success, otherwise null. The job waits for the code host to confirm the merge, so Merge, Send back and job actions wait. The next move of the change clears it.</summary>
    public DateTimeOffset? MergeSentAt { get; init; }

    /// <summary>True once the client's release script says the merged change reached a release. The job then leaves the board, and its folder stays.</summary>
    public bool IsReleased { get; init; }
}

/// <summary>One open blocker of a ticket: its reference and the address of its issue. <see cref="Url"/> is null for text that is no reference.</summary>
public sealed record BlockerLink(string Ref, string? Url);
