using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Engine.Jobs;
using Factory.Engine.Orchestration;

namespace Factory.Engine.Board;

/// <summary>What the card's facts line shows. <see cref="Risk"/>, <see cref="Size"/> and <see cref="EstimatedHours"/> come from <c>spec.md</c> and stay null until the spec writes them. <see cref="ActualHours"/> counts agent, testing and answer time as <c>scripts/job-time.ps1</c> does. <see cref="StartedAt"/> is the first line of <c>timeline.jsonl</c>; <see cref="EndedAt"/> is when the job reached Merged or was rejected, and null while it is still open, so the board counts the elapsed time up to now.</summary>
public sealed record JobFacts(
    string? Risk,
    string? Size,
    double? EstimatedHours,
    double ActualHours,
    decimal CostUsd,
    decimal CostTodayUsd,
    int RunCount,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt);

/// <summary>Reads a job's facts from <c>spec.md</c>, <c>runs.jsonl</c> and <c>timeline.jsonl</c>. A missing or damaged file or line counts as nothing, so one bad line never hides the card.</summary>
public static partial class JobFactsReader
{
    /// <summary>Each stay parked for a question or a command counts up to this cap, as in <c>job-time.ps1</c>.</summary>
    public static readonly TimeSpan AnswerCap = TimeSpan.FromMinutes(30);

    private const string StateKind = "state";
    private const string ActionStartedKind = "action-started";
    private const string ActionStoppedKind = "action-stopped";

    private static readonly string[] AnswerParks = [nameof(ParkReason.Question), nameof(ParkReason.Command)];

    /// <param name="jobFolder">The job's folder.</param>
    /// <param name="today">The local date whose runs count in <see cref="JobFacts.CostTodayUsd"/>.</param>
    public static JobFacts Read(string jobFolder, DateOnly today)
    {
        string spec = ReadText(Path.Combine(jobFolder, StationRunner.SpecFileName));
        List<JsonElement> runs = ReadLines(Path.Combine(jobFolder, StationRunner.RunsFileName));
        List<JsonElement> timeline = [.. ReadLines(Path.Combine(jobFolder, JobTimeline.FileName)).Where(line => ReadTime(line, "at") is not null).OrderBy(line => ReadTime(line, "at"))];

        List<(DateTimeOffset At, decimal Cost)> costs = [.. runs.Select(run => (At: ReadTime(run, "at") ?? DateTimeOffset.MinValue, Cost: ReadDecimal(run, "estimatedCostUsd")))];

        return new JobFacts(
            FirstGroup(RiskLine(), spec)?.ToLowerInvariant(),
            FirstGroup(SizeLine(), spec),
            double.TryParse(FirstGroup(HoursLine(), spec), NumberStyles.Float, CultureInfo.InvariantCulture, out double hours) ? hours : null,
            AgentHours(runs) + TestingHours(timeline) + AnswerHours(timeline),
            costs.Sum(cost => cost.Cost),
            costs.Where(cost => DateOnly.FromDateTime(cost.At.LocalDateTime) == today).Sum(cost => cost.Cost),
            runs.Count,
            timeline.Count > 0 ? ReadTime(timeline[0], "at") : null,
            EndOf(timeline));
    }

    /// <summary>A run's line is written when the run ends, so it spans its duration before its time. The intervals merge first, because the two reviewers may run at the same time.</summary>
    private static double AgentHours(List<JsonElement> runs)
    {
        List<(DateTimeOffset Start, DateTimeOffset End)> intervals = [];
        foreach (JsonElement run in runs)
        {
            if (ReadTime(run, "at") is { } end)
            {
                intervals.Add((end.AddMilliseconds(-ReadLong(run, "durationMilliseconds")), end));
            }
        }

        TimeSpan total = TimeSpan.Zero;
        DateTimeOffset? start = null;
        DateTimeOffset? last = null;
        foreach ((DateTimeOffset intervalStart, DateTimeOffset intervalEnd) in intervals.OrderBy(interval => interval.Start))
        {
            if (last is not null && intervalStart <= last)
            {
                last = intervalEnd > last ? intervalEnd : last;
                continue;
            }

            if (start is not null && last is not null)
            {
                total += last.Value - start.Value;
            }

            start = intervalStart;
            last = intervalEnd;
        }

        if (start is not null && last is not null)
        {
            total += last.Value - start.Value;
        }

        return total.TotalHours;
    }

    /// <summary>Pairs each action-started line with the next action-stopped line of the same action. A start without a stop counts nothing.</summary>
    private static double TestingHours(List<JsonElement> timeline)
    {
        Dictionary<string, DateTimeOffset> open = [];
        double hours = 0;
        foreach (JsonElement line in timeline)
        {
            string? kind = ReadString(line, "kind");
            string action = ReadString(line, "action") ?? string.Empty;
            DateTimeOffset at = ReadTime(line, "at")!.Value;
            if (kind == ActionStartedKind)
            {
                open[action] = at;
            }
            else if (kind == ActionStoppedKind && open.Remove(action, out DateTimeOffset started))
            {
                hours += (at - started).TotalHours;
            }
        }

        return hours;
    }

    /// <summary>Each stay parked for a question or a command counts up to <see cref="AnswerCap"/>. A stay that has not ended counts nothing yet.</summary>
    private static double AnswerHours(List<JsonElement> timeline)
    {
        double hours = 0;
        string? parkedFor = null;
        DateTimeOffset? since = null;
        foreach (JsonElement line in timeline.Where(line => ReadString(line, "kind") == StateKind))
        {
            string? linePark = ReadString(line, "parkedFor");
            if (linePark == parkedFor)
            {
                continue;
            }

            DateTimeOffset at = ReadTime(line, "at")!.Value;
            if (since is not null)
            {
                hours += Math.Min((at - since.Value).TotalHours, AnswerCap.TotalHours);
            }

            parkedFor = linePark;
            since = AnswerParks.Contains(parkedFor) ? at : null;
        }

        return hours;
    }

    /// <summary>The first state line at Merged, or the latest state line of a rejected job. Null while the job is open.</summary>
    private static DateTimeOffset? EndOf(List<JsonElement> timeline)
    {
        List<JsonElement> states = [.. timeline.Where(line => ReadString(line, "kind") == StateKind)];
        int merged = states.FindIndex(line => ReadString(line, "station") == nameof(Station.Merged));
        if (merged >= 0)
        {
            return ReadTime(states[merged], "at");
        }

        return states.Count > 0 && states[^1].TryGetProperty("rejected", out JsonElement rejected) && rejected.ValueKind == JsonValueKind.True
            ? ReadTime(states[^1], "at")
            : null;
    }

    private static string ReadText(string path)
    {
        try
        {
            using FileStream stream = JobStore.OpenForRead(path);
            using StreamReader reader = new(stream);

            return reader.ReadToEnd();
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    private static List<JsonElement> ReadLines(string path)
    {
        List<JsonElement> lines = [];
        foreach (string line in ReadText(path).Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(line);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    lines.Add(document.RootElement.Clone());
                }
            }
            catch (JsonException)
            {
                // A line cut short by a crash counts as nothing.
            }
        }

        return lines;
    }

    private static string? FirstGroup(Regex pattern, string text)
    {
        Match match = pattern.Match(text);

        return match.Success ? match.Groups[1].Value : null;
    }

    private static string? ReadString(JsonElement line, string name)
    {
        return line.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static DateTimeOffset? ReadTime(JsonElement line, string name)
    {
        return line.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out DateTimeOffset at) ? at : null;
    }

    private static long ReadLong(JsonElement line, string name)
    {
        return line.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : 0;
    }

    private static decimal ReadDecimal(JsonElement line, string name)
    {
        return line.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal number) ? number : 0;
    }

    [GeneratedRegex(@"^RISK:[ \t]*(low|medium|high)[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex RiskLine();

    [GeneratedRegex(@"^SIZE:[ \t]*(XS|S|M|L|XL)[ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex SizeLine();

    [GeneratedRegex(@"^HOURS:[ \t]*(\d+(?:\.\d+)?)[ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex HoursLine();
}
