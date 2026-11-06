using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

public sealed class RunClassifierTests
{
    private static string Fixture(string name)
    {
        return File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "runs", name));
    }

    [Fact]
    public void Classify_SuccessfulReply_ReturnsSucceededWithUsage()
    {
        RunResult result = RunClassifier.Classify(0, Fixture("success.json"));

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.False(result.PausesJob);
        Assert.Equal("ZEBRAQUILL7", result.Message);
        Assert.Equal("00000000-0000-0000-0000-000000000201", result.SessionId);
        Assert.Equal(3503, result.DurationMilliseconds);
        Assert.Equal(2, result.InputTokens);
        Assert.Equal(13, result.OutputTokens);
        Assert.Equal(0.052236099999999994m, result.EstimatedCostUsd);
        Assert.Empty(result.DeniedCalls);
    }

    [Fact]
    public void Classify_DeniedCalls_SucceedsAndListsEveryDenial()
    {
        RunResult result = RunClassifier.Classify(0, Fixture("denial.json"));

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Equal(2, result.DeniedCalls.Count);
        Assert.Equal(new DeniedCall("Bash", "ssh -V 2>&1"), result.DeniedCalls[0]);
        Assert.Equal(new DeniedCall("PowerShell", "ssh -V 2>&1"), result.DeniedCalls[1]);
        Assert.Equal(6, result.InputTokens);
        Assert.Equal(504, result.OutputTokens);
    }

    [Fact]
    public void Classify_ErrorFlagWithSubtypeSuccess_ReturnsFailed()
    {
        RunResult result = RunClassifier.Classify(0, Fixture("hand-built-error-subtype-success.json"));

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.False(result.PausesJob);
    }

    [Theory]
    [InlineData("login-failure.json", RunOutcome.LoginFailure)]
    [InlineData("hand-built-login-failure.json", RunOutcome.LoginFailure)]
    [InlineData("hand-built-not-logged-in.json", RunOutcome.LoginFailure)]
    [InlineData("hand-built-status-401.json", RunOutcome.LoginFailure)]
    [InlineData("hand-built-session-limit.json", RunOutcome.SessionLimit)]
    [InlineData("hand-built-weekly-limit.json", RunOutcome.WeeklyLimit)]
    [InlineData("hand-built-status-429.json", RunOutcome.UsageLimit)]
    [InlineData("hand-built-terminal-usage-limit.json", RunOutcome.UsageLimit)]
    public void Classify_FailedRunWithPauseSignal_PausesJob(string fixture, RunOutcome expected)
    {
        RunResult result = RunClassifier.Classify(1, Fixture(fixture));

        Assert.Equal(expected, result.Outcome);
        Assert.True(result.PausesJob);
    }

    [Theory]
    [InlineData("You've hit your weekly limit", RunOutcome.WeeklyLimit)]
    [InlineData("You've hit your session limit", RunOutcome.SessionLimit)]
    [InlineData("Not logged in. Please run /login.", RunOutcome.LoginFailure)]
    [InlineData("OAuth session expired and could not be refreshed", RunOutcome.LoginFailure)]
    [InlineData("You've hit your limit", RunOutcome.UsageLimit)]
    [InlineData("Claude usage limit reached", RunOutcome.UsageLimit)]
    [InlineData("Something else broke", RunOutcome.Failed)]
    public void Classify_PauseTextOnStderrWithUnreadableReply_PausesJob(string stderr, RunOutcome expected)
    {
        RunResult result = RunClassifier.Classify(1, string.Empty, stderr);

        Assert.Equal(expected, result.Outcome);
        Assert.Contains(stderr, result.Message);
    }

    [Fact]
    public void Classify_PauseTextInUnreadableStdout_PausesJob()
    {
        RunResult result = RunClassifier.Classify(1, "You've hit your weekly limit");

        Assert.Equal(RunOutcome.WeeklyLimit, result.Outcome);
    }

    [Fact]
    public void Classify_PauseTextOnStderrWithReadableFailedReply_PausesJob()
    {
        RunResult result = RunClassifier.Classify(1, "{\"is_error\":true,\"result\":\"\"}", "You've hit your session limit");

        Assert.Equal(RunOutcome.SessionLimit, result.Outcome);
        Assert.Equal("You've hit your session limit", result.Message);
    }

    [Fact]
    public void Classify_PauseTextOnStderrOfSuccessfulRun_StaysSucceeded()
    {
        RunResult result = RunClassifier.Classify(0, Fixture("success.json"), "You've hit your weekly limit");

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
    }

    [Fact]
    public void Classify_Status429OnSuccessfulRun_StaysSucceeded()
    {
        RunResult result = RunClassifier.Classify(0, "{\"is_error\":false,\"result\":\"done\",\"api_error_status\":429}");

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
    }

    [Fact]
    public void Classify_SuccessfulReply_ReportsCacheTokens()
    {
        RunResult result = RunClassifier.Classify(0, Fixture("success.json"));

        Assert.Equal(30861, result.CacheReadTokens);
        Assert.Equal(12254, result.CacheCreationTokens);
    }

    [Fact]
    public void Classify_FractionalNumbers_KeepsTheRunResult()
    {
        const string reply = "{\"is_error\":false,\"result\":\"done\",\"session_id\":\"s\",\"duration_ms\":3503.7,\"usage\":{\"input_tokens\":2.5,\"output_tokens\":1e30,\"cache_read_input_tokens\":7},\"total_cost_usd\":1e400}";

        RunResult result = RunClassifier.Classify(0, reply);

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Equal("done", result.Message);
        Assert.Equal(3503, result.DurationMilliseconds);
        Assert.Equal(2, result.InputTokens);
        Assert.Equal(0, result.OutputTokens);
        Assert.Equal(7, result.CacheReadTokens);
        Assert.Equal(0m, result.EstimatedCostUsd);
    }

    [Fact]
    public void Classify_NonZeroExitWithoutReply_ReturnsFailed()
    {
        RunResult result = RunClassifier.Classify(1, string.Empty);

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Equal(1, result.ExitCode);
        Assert.False(result.PausesJob);
    }

    [Fact]
    public void Classify_NonZeroExitWithCleanFlag_ReturnsFailed()
    {
        RunResult result = RunClassifier.Classify(2, Fixture("success.json"));

        Assert.Equal(RunOutcome.Failed, result.Outcome);
    }

    [Fact]
    public void Classify_LimitTextInSuccessfulReply_StaysSucceeded()
    {
        const string reply = "{\"is_error\":false,\"result\":\"The docs say you've hit your weekly limit appears in the client.\"}";

        RunResult result = RunClassifier.Classify(0, reply);

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
    }

    [Fact]
    public void Classify_ExitZeroWithUnreadableReply_ReturnsFailed()
    {
        RunResult result = RunClassifier.Classify(0, "not json");

        Assert.Equal(RunOutcome.Failed, result.Outcome);
    }
}
