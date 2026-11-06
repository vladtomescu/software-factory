namespace Factory.Engine.Runs;

/// <summary>How one agent run ended. The job state machine acts on this, never on the raw reply.</summary>
public enum RunOutcome
{
    /// <summary>Exit code 0 and no error flag. Denied commands may still exist.</summary>
    Succeeded,

    /// <summary>The run failed for a reason other than a pause: a non-zero exit, an error flag, an unreadable reply or a failed start. It uses a round.</summary>
    Failed,

    /// <summary>The stored login expired or is missing. The job pauses, uses no round and the engine tries again later.</summary>
    LoginFailure,

    /// <summary>The session usage limit is reached. The job pauses, uses no round and the engine tries again later.</summary>
    SessionLimit,

    /// <summary>The weekly usage limit is reached. The job pauses, uses no round and the engine tries again later.</summary>
    WeeklyLimit,

    /// <summary>A usage limit is reached, and the reply does not say which one. The job pauses, uses no round and the engine tries again later.</summary>
    UsageLimit,
}

/// <summary>One call the permission mode refused.</summary>
/// <param name="ToolName">The tool that made the call, for example Bash or PowerShell.</param>
/// <param name="Command">The shell command, or the raw tool input when the call has no command.</param>
public sealed record DeniedCall(string ToolName, string Command);

/// <summary>What the engine keeps of one run.</summary>
public sealed record RunResult
{
    public required RunOutcome Outcome { get; init; }

    public required int ExitCode { get; init; }

    /// <summary>The reply text, or the reason the reply could not be read.</summary>
    public required string Message { get; init; }

    public string? SessionId { get; init; }

    public long DurationMilliseconds { get; init; }

    public long InputTokens { get; init; }

    public long OutputTokens { get; init; }

    public long CacheReadTokens { get; init; }

    public long CacheCreationTokens { get; init; }

    /// <summary>The list-price estimate the reply reports. It does not show subscription use.</summary>
    public decimal EstimatedCostUsd { get; init; }

    /// <summary>The calls the run made that were denied. A run with denials still exits 0.</summary>
    public IReadOnlyList<DeniedCall> DeniedCalls { get; init; } = [];

    /// <summary>True when the job pauses and the run uses no round.</summary>
    public bool PausesJob => Outcome is RunOutcome.LoginFailure or RunOutcome.SessionLimit or RunOutcome.WeeklyLimit or RunOutcome.UsageLimit;
}
