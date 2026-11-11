using Factory.Engine.Board;
using Xunit;

namespace Factory.Engine.Tests;

public sealed class JobFactsReaderTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 11, 11);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "factory-facts-" + Guid.NewGuid().ToString("N"));

    public JobFactsReaderTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void Read_EmptyFolder_GivesOnlyZeros()
    {
        JobFacts facts = JobFactsReader.Read(_folder, Today);

        Assert.Equal(new JobFacts(null, null, null, 0, 0, 0, 0, null, null), facts);
    }

    [Fact]
    public void Read_SpecLines_GivesRiskSizeAndEstimate()
    {
        File.WriteAllText(Path.Combine(_folder, "spec.md"), "# Spec\r\n\r\nRISK: Medium\r\nSIZE: S\r\nHOURS: 1.5\r\n");

        JobFacts facts = JobFactsReader.Read(_folder, Today);

        Assert.Equal("medium", facts.Risk);
        Assert.Equal("S", facts.Size);
        Assert.Equal(1.5, facts.EstimatedHours);
    }

    [Fact]
    public void Read_Runs_SumsTheCostAndMergesOverlappingAgentTime()
    {
        // The second run lies inside the first, so agent time is 09:00-10:00 plus 11:30-12:00.
        WriteLines("runs.jsonl",
            Run("2026-11-11T09:00:00+00:00", minutes: 60, cost: 1.25m),
            Run("2026-11-11T09:45:00+00:00", minutes: 15, cost: 0.5m),
            Run("2026-11-11T11:30:00+00:00", minutes: 30, cost: 0.25m),
            Run("2026-11-09T11:30:00+00:00", minutes: 0, cost: 2m),
            "{ broken");

        JobFacts facts = JobFactsReader.Read(_folder, Today);

        Assert.Equal(4, facts.RunCount);
        Assert.Equal(4m, facts.CostUsd);
        Assert.Equal(2m, facts.CostTodayUsd);
        Assert.Equal(1.5, facts.ActualHours, precision: 6);
    }

    [Fact]
    public void Read_Timeline_AddsTestingPairsAndCappedAnswerParksAndEndsAtMerged()
    {
        WriteLines("timeline.jsonl",
            State("2026-11-11T08:00:00+00:00", "Spec", parkedFor: null),
            State("2026-11-11T08:10:00+00:00", "Spec", parkedFor: "Question"),
            State("2026-11-11T10:10:00+00:00", "Spec", parkedFor: null),
            State("2026-11-11T10:20:00+00:00", "Build", parkedFor: "Command"),
            State("2026-11-11T10:30:00+00:00", "Build", parkedFor: null),
            Action("2026-11-11T11:00:00+00:00", "action-started", "open-check"),
            Action("2026-11-11T11:45:00+00:00", "action-stopped", "open-check"),
            Action("2026-11-11T12:00:00+00:00", "action-started", "open-check"),
            State("2026-11-11T13:00:00+00:00", "Merged", parkedFor: null),
            State("2026-11-11T14:00:00+00:00", "Merged", parkedFor: null));

        JobFacts facts = JobFactsReader.Read(_folder, Today);

        // A question park of two hours counts 30 minutes, the command park 10 minutes, the closed test 45 minutes; the open test counts nothing.
        Assert.Equal((30 + 10 + 45) / 60.0, facts.ActualHours, precision: 6);
        Assert.Equal(DateTimeOffset.Parse("2026-11-11T08:00:00+00:00"), facts.StartedAt);
        Assert.Equal(DateTimeOffset.Parse("2026-11-11T13:00:00+00:00"), facts.EndedAt);
    }

    [Fact]
    public void Read_OpenJob_HasNoEnd()
    {
        WriteLines("timeline.jsonl", State("2026-11-11T08:00:00+00:00", "You", parkedFor: null));

        Assert.Null(JobFactsReader.Read(_folder, Today).EndedAt);
    }

    private void WriteLines(string name, params string[] lines)
    {
        File.WriteAllText(Path.Combine(_folder, name), string.Join("\n", lines) + "\n");
    }

    private static string Run(string at, int minutes, decimal cost)
    {
        DateTimeOffset end = DateTimeOffset.Parse(at).AddMinutes(minutes);

        return $$"""{"at":"{{end:O}}","agent":"builder","durationMilliseconds":{{minutes * 60_000}},"estimatedCostUsd":{{cost.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}""";
    }

    private static string State(string at, string station, string? parkedFor)
    {
        string park = parkedFor is null ? "null" : $"\"{parkedFor}\"";

        return $$"""{"at":"{{at}}","kind":"state","station":"{{station}}","round":1,"parkedFor":{{park}},"keptLocal":false,"rejected":false}""";
    }

    private static string Action(string at, string kind, string action)
    {
        return $$"""{"at":"{{at}}","kind":"{{kind}}","action":"{{action}}"}""";
    }
}
