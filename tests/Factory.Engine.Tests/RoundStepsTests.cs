using Factory.Engine.Board;
using Factory.Engine.Jobs;
using Factory.Engine.Orchestration;
using Xunit;

namespace Factory.Engine.Tests;

public sealed class RoundStepsTests : IDisposable
{
    private const string GatePassed = "# Gate: passed\n\n## Summary\n- The checks passed.\n";
    private const string GateFailed = "# Gate: failed\n\n## Summary\n- The checks failed.\n";
    private const string FailReason = "# Round 1 failed\n\n## Summary\n- Reason.\n";
    private const string NoSecuritySpec = "# Spec\n\nSURFACES: ui\nREADY\n";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "factory-rounds-" + Guid.NewGuid().ToString("N"));

    public RoundStepsTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void Read_BeforeRoundOne_GivesOnePassWithoutRounds()
    {
        IReadOnlyList<JobPass> passes = RoundSteps.Read(_folder, Job(Station.Spec, round: 0));

        Assert.Empty(Assert.Single(passes).Rounds);
    }

    [Fact]
    public void Read_GateFailedThenPassed_EndsTheFirstRowAtTheGate()
    {
        Write("round-1/gate.md", GateFailed);
        Write("round-1/fail-reason.md", FailReason);
        Write("round-2/gate.md", GatePassed);
        Write("round-2/verify.md", "# Verify\n\npassed\n");
        Write("round-2/review-code.md", "VERDICT: PASS\n");

        JobPass pass = Assert.Single(RoundSteps.Read(_folder, Job(Station.Merged, round: 2)));

        Assert.Equal([1, 2], pass.Rounds.Select(round => round.Number));
        Assert.Equal([("gate", StepState.Failed, "gate failed")], Chips(pass.Rounds[0]));
        Assert.Equal([("gate", StepState.Passed, null), ("verify", StepState.Passed, null), ("code", StepState.Passed, null)], Chips(pass.Rounds[1]));
        Assert.Equal("round-2/verify.md", pass.Rounds[1].Steps[1].File);
    }

    [Fact]
    public void Read_CodeChangesAndSecurityPass_ShowsBothReviewers()
    {
        Write("round-1/gate.md", GatePassed);
        Write("round-1/verify.md", "# Verify\n\n`runtime-unverified`\n");
        Write("round-1/review-code.md", "VERDICT: CHANGES\n\n## Findings\n");
        Write("round-1/review-security.md", "**VERDICT: PASS**\n");
        Write("round-1/fail-reason.md", FailReason);

        JobRound round = Assert.Single(Assert.Single(RoundSteps.Read(_folder, Job(Station.You, round: 1))).Rounds);

        Assert.Equal([("gate", StepState.Passed, null), ("verify", StepState.Partly, null), ("code", StepState.Changes, "changes asked"), ("sec", StepState.Passed, null)], Chips(round));
    }

    [Fact]
    public void Read_GapsFound_EndsTheRowAtVerify()
    {
        Write("round-1/gate.md", GatePassed);
        Write("round-1/verify.md", "# Verify\n\ngaps_found\n");
        Write("round-1/fail-reason.md", FailReason);

        JobRound round = Assert.Single(Assert.Single(RoundSteps.Read(_folder, Job(Station.Build, round: 2))).Rounds, round => round.Number == 1);

        Assert.Equal([("gate", StepState.Passed, null), ("verify", StepState.Failed, "gaps found")], Chips(round));
    }

    [Fact]
    public void Read_FailedRoundWithoutAVerifyFile_FailsVerifyWithNoResult()
    {
        Write("round-1/gate.md", GatePassed);
        Write("round-1/fail-reason.md", FailReason);

        JobRound round = Assert.Single(Assert.Single(RoundSteps.Read(_folder, Job(Station.Review, round: 2, parkedFor: ParkReason.UsageLimit))).Rounds, round => round.Number == 1);

        Assert.Equal([("gate", StepState.Passed, null), ("verify", StepState.Failed, "no result")], Chips(round));
    }

    [Fact]
    public void Read_RoundWithOnlyAFailReason_IsLeftOut()
    {
        Write("round-1/fail-reason.md", FailReason);

        IReadOnlyList<JobPass> passes = RoundSteps.Read(_folder, Job(Station.You, round: 2));

        Assert.Empty(Assert.Single(passes).Rounds);
    }

    [Fact]
    public void Read_AtVerifyAfterTheGate_RunsVerifyAndWaitsForTheReviewers()
    {
        Write("spec.md", "# Spec\n\nSURFACES: ui, security\nREADY\n");
        Write("round-1/gate.md", GatePassed);
        Write("round-1/verify.md", "# Verify\n\nhalf written");

        JobRound round = Assert.Single(Assert.Single(RoundSteps.Read(_folder, Job(Station.Verify, round: 1))).Rounds);

        Assert.Equal([("gate", StepState.Passed, null), ("verify", StepState.Running, null), ("code", StepState.Waiting, null), ("sec", StepState.Waiting, null)], Chips(round));
    }

    [Fact]
    public void Read_AtVerifyBeforeTheGate_RunsTheGate()
    {
        Write("spec.md", NoSecuritySpec);

        JobRound round = Assert.Single(Assert.Single(RoundSteps.Read(_folder, Job(Station.Verify, round: 1))).Rounds);

        Assert.Equal([("gate", StepState.Running, null), ("verify", StepState.Waiting, null), ("code", StepState.Waiting, null)], Chips(round));
    }

    [Fact]
    public void Read_AtReview_RunsTheReviewerWithoutAFile()
    {
        Write("spec.md", "# Spec\n\nSURFACES: security\nREADY\n");
        Write("round-1/gate.md", GatePassed);
        Write("round-1/verify.md", "passed\n");
        Write("round-1/review-code.md", "VERDICT: PASS\n");

        JobRound round = Assert.Single(Assert.Single(RoundSteps.Read(_folder, Job(Station.Review, round: 1))).Rounds);

        Assert.Equal([("gate", StepState.Passed, null), ("verify", StepState.Passed, null), ("code", StepState.Passed, null), ("sec", StepState.Running, null)], Chips(round));
    }

    [Fact]
    public void Read_AtReviewWithAPathTriggeredSecurityReview_RunsItWithoutAFile()
    {
        Write("spec.md", NoSecuritySpec);
        Write("round-1/gate.md", GatePassed);
        Write("round-1/verify.md", "passed\n");
        Write("round-1/review-code.md", "VERDICT: PASS\n");
        Write("round-1/" + StationRunner.SecurityTriggerFileName, "The diff changes a security path.\n");

        JobRound round = Assert.Single(Assert.Single(RoundSteps.Read(_folder, Job(Station.Review, round: 1))).Rounds);

        Assert.Equal([("gate", StepState.Passed, null), ("verify", StepState.Passed, null), ("code", StepState.Passed, null), ("sec", StepState.Running, null)], Chips(round));
    }

    [Fact]
    public void Read_AtVerifyWithAPathTriggeredSecurityReview_WaitsForIt()
    {
        Write("spec.md", NoSecuritySpec);
        Write("round-1/gate.md", GatePassed);
        Write("round-1/verify.md", "half written");
        Write("round-1/" + StationRunner.SecurityTriggerFileName, "The diff changes a security path.\n");

        JobRound round = Assert.Single(Assert.Single(RoundSteps.Read(_folder, Job(Station.Verify, round: 1))).Rounds);

        Assert.Equal([("gate", StepState.Passed, null), ("verify", StepState.Running, null), ("code", StepState.Waiting, null), ("sec", StepState.Waiting, null)], Chips(round));
    }

    [Fact]
    public void Read_FailedRoundWhosePathTriggeredSecurityReviewLeftNoFile_FailsItWithNoResult()
    {
        Write("spec.md", NoSecuritySpec);
        Write("round-1/gate.md", GatePassed);
        Write("round-1/verify.md", "passed\n");
        Write("round-1/review-code.md", "VERDICT: PASS\n");
        Write("round-1/" + StationRunner.SecurityTriggerFileName, "The diff changes a security path.\n");
        Write("round-1/fail-reason.md", FailReason);

        JobRound round = Assert.Single(Assert.Single(RoundSteps.Read(_folder, Job(Station.You, round: 1))).Rounds);

        Assert.Equal([("gate", StepState.Passed, null), ("verify", StepState.Passed, null), ("code", StepState.Passed, null), ("sec", StepState.Failed, "no result")], Chips(round));
    }

    [Fact]
    public void Read_ParkedAtBuild_WaitsOnEveryStep()
    {
        Write("spec.md", NoSecuritySpec);

        JobRound round = Assert.Single(Assert.Single(RoundSteps.Read(_folder, Job(Station.Build, round: 1, parkedFor: ParkReason.Question))).Rounds);

        Assert.Equal([("gate", StepState.Waiting, null), ("verify", StepState.Waiting, null), ("code", StepState.Waiting, null)], Chips(round));
    }

    [Fact]
    public void Read_FeedbackFolders_GiveOnePassEachInNumberOrderThenTheCurrentPass()
    {
        Write("feedback-2/round-1/gate.md", GateFailed);
        Write("feedback-1/round-1/gate.md", GatePassed);
        Write("feedback-1/round-1/verify.md", "passed\n");
        Write("feedback-1/round-1/review-code.md", "VERDICT: PASS\n");
        Write("feedback-images/ignored.png", string.Empty);
        Write("round-1/gate.md", GatePassed);

        IReadOnlyList<JobPass> passes = RoundSteps.Read(_folder, Job(Station.Verify, round: 1, parkedFor: ParkReason.Environment));

        Assert.Equal(3, passes.Count);
        Assert.Equal(3, passes[0].Rounds[0].Steps.Count);
        Assert.Equal("feedback-1/round-1/review-code.md", passes[0].Rounds[0].Steps[2].File);
        Assert.Equal([("gate", StepState.Failed, "gate failed")], Chips(passes[1].Rounds[0]));
        Assert.Equal(StepState.Waiting, passes[2].Rounds[0].Steps[1].State);
    }

    private void Write(string name, string text)
    {
        string path = Path.Combine(_folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static (string Name, StepState State, string? Reason)[] Chips(JobRound round)
    {
        return [.. round.Steps.Select(step => (step.Name, step.State, step.Reason))];
    }

    private static JobRecord Job(Station station, int round, ParkReason? parkedFor = null)
    {
        return new JobRecord { Id = "job-1", TicketId = "1", TicketUrl = "https://tracker.test/1", Station = station, Round = round, ParkedFor = parkedFor };
    }
}
