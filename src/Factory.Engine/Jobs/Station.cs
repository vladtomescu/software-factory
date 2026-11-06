namespace Factory.Engine.Jobs;

/// <summary>One stage on the board. A job sits at exactly one station, also while it is parked.</summary>
public enum Station
{
    Queue,
    Spec,
    Build,
    Verify,
    Review,
    You,
    Deliver,
    Merged,
}

/// <summary>What a job in the parked lane waits for.</summary>
public enum ParkReason
{
    Blocker,
    Question,
    Command,
    UsageLimit,
    Environment,
}

/// <summary>The risk the spec writer gives a job. The client config routes models by it.</summary>
public enum JobRisk
{
    Low,
    Medium,
    High,
}
