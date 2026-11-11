using System.Text.Json;
using System.Text.Json.Serialization;

namespace Factory.Engine.Jobs;

/// <summary>Writes <c>timeline.jsonl</c>: one line per move of the job and per start or stop of a job action. The report script <c>scripts/job-time.ps1</c> reads it to measure the time a job took.</summary>
public static class JobTimeline
{
    public const string FileName = "timeline.jsonl";

    private const string StateKind = "state";
    private const string ActionStartedKind = "action-started";
    private const string ActionStoppedKind = "action-stopped";

    /// <summary>The format of <c>timeline.jsonl</c>. Use it to read the lines back.</summary>
    public static readonly JsonSerializerOptions LineOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Adds a state line when the save changed a field the timeline tracks, or when the job had no <c>job.json</c> before. A save that changes none of them adds nothing.</summary>
    public static void AppendStateIfChanged(JobStore store, JobRecord? previous, JobRecord job)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        StateLine line = StateLine.Of(job, now);
        if (previous is not null && StateLine.Of(previous, now) == line)
        {
            return;
        }

        Append(store, job.Id, line);
    }

    /// <summary>Adds the line that says a job action started. The engine writes it when he clicks, before the start script runs.</summary>
    public static void AppendActionStarted(JobStore store, string jobId, string actionName)
    {
        Append(store, jobId, new ActionLine(DateTimeOffset.UtcNow, ActionStartedKind, actionName));
    }

    /// <summary>Adds the line that says a job action stopped. The engine writes it when it removes the action's marker.</summary>
    public static void AppendActionStopped(JobStore store, string jobId, string actionName)
    {
        Append(store, jobId, new ActionLine(DateTimeOffset.UtcNow, ActionStoppedKind, actionName));
    }

    private static void Append<T>(JobStore store, string jobId, T line)
    {
        store.AppendText(jobId, FileName, JsonSerializer.Serialize(line, LineOptions) + "\n");
    }

    private sealed record StateLine(DateTimeOffset At, string Kind, Station Station, int Round, ParkReason? ParkedFor, bool KeptLocal, bool Rejected, bool DeliveryPending, bool MergeSent, bool Released)
    {
        public static StateLine Of(JobRecord job, DateTimeOffset at)
        {
            return new StateLine(at, StateKind, job.Station, job.Round, job.ParkedFor, job.IsKeptLocal, job.IsRejected, job.IsDeliveryPending, job.MergeSentAt is not null, job.IsReleased);
        }
    }

    private sealed record ActionLine(DateTimeOffset At, string Kind, string Action);
}
