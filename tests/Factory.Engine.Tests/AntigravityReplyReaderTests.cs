using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

/// <summary>The fixtures are replies of <c>agy --output-format stream-json</c> v1.5.22, recorded by the headless probe. Paths and reply texts are neutral. The event shape, the token numbers and the error texts are as recorded.</summary>
public sealed class AntigravityReplyReaderTests
{
    private static string Fixture(string name)
    {
        return File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "antigravity", name));
    }

    [Fact]
    public void Read_SuccessfulRun_ReturnsReplySessionDurationAndTokens()
    {
        RunResult result = AntigravityReplyReader.Read(0, Fixture("success.jsonl"));

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Equal("The folder holds one file.\n\nDONE\n", result.Message);
        Assert.Equal("95f77d92-155a-4f75-b021-6314630e11a2", result.SessionId);
        Assert.Equal(3402, result.DurationMilliseconds);
        Assert.Equal(14045, result.InputTokens);
        Assert.Equal(281, result.OutputTokens);
        Assert.Equal(0, result.CacheReadTokens);
        Assert.Equal(0, result.CacheCreationTokens);
        Assert.Equal(0m, result.EstimatedCostUsd);
        Assert.Empty(result.DeniedCalls);
    }

    [Fact]
    public void Read_RunEndedByRefusedCommand_FailsAndNamesTheCommand()
    {
        RunResult result = AntigravityReplyReader.Read(0, Fixture("refused-command.jsonl"), Fixture("refused-command.err"));

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.False(result.PausesJob);
        Assert.Equal("The run ended at a call outside its rules: run_command git status.", result.Message);
        Assert.Equal(new DeniedCall("run_command", "git status"), Assert.Single(result.DeniedCalls));
        Assert.Equal("400eab2b-0206-4f31-92e5-aea321fca245", result.SessionId);
        Assert.Equal(17425, result.InputTokens);
        Assert.Equal(22071, result.CacheReadTokens);
    }

    [Fact]
    public void Read_RunEndedByRefusedWrite_FailsAndNamesThePath()
    {
        RunResult result = AntigravityReplyReader.Read(0, Fixture("refused-write.jsonl"), Fixture("refused-write.err"));

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Equal("The run ended at a call outside its rules: write_file C:/factory/worktree/new.txt.", result.Message);
        Assert.Equal(new DeniedCall("write_file", "C:/factory/worktree/new.txt"), Assert.Single(result.DeniedCalls));
    }

    [Fact]
    public void Read_RunEndedByRefusedMcpTool_FailsAndNamesServerAndTool()
    {
        RunResult result = AntigravityReplyReader.Read(0, Fixture("refused-mcp.jsonl"), Fixture("refused-mcp.err"));

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Equal("The run ended at a call outside its rules: call_mcp_tool probe/other_tool.", result.Message);
        Assert.Equal(new DeniedCall("call_mcp_tool", "probe/other_tool"), Assert.Single(result.DeniedCalls));
    }

    [Fact]
    public void Read_AutoDeniedNoticeOnStderr_FailsAsCallOutsideTheRules()
    {
        RunResult result = AntigravityReplyReader.Read(0, Fixture("auto-denied.jsonl"), Fixture("auto-denied.err"));

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.False(result.PausesJob);
        Assert.StartsWith("The run ended at a call outside its rules", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_DenyRuleHitWithReply_SucceedsAndListsTheRefusedCall()
    {
        RunResult result = AntigravityReplyReader.Read(0, Fixture("deny-rule.jsonl"));

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Contains("Matches user-configured deny rule", result.Message, StringComparison.Ordinal);
        Assert.Equal(new DeniedCall("write_file", @"C:\factory\worktree\new.txt"), Assert.Single(result.DeniedCalls));
        Assert.Equal(17527, result.InputTokens);
        Assert.Equal(469, result.OutputTokens);
        Assert.Equal(22113, result.CacheReadTokens);
    }

    [Fact]
    public void Read_FailedStart_FailsWithTheErrorText()
    {
        RunResult result = AntigravityReplyReader.Read(3, Fixture("failed-start.jsonl"), Fixture("failed-start.err"));

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.False(result.PausesJob);
        Assert.Equal(3, result.ExitCode);
        Assert.Equal("failed to construct executor: failed to resolve components: unknown component: tool \"call_mcp_tool\" not found in registry", result.Message);
        Assert.Equal("bc7a31ee-0d4c-4a8f-9208-18e0162558df", result.SessionId);
        Assert.Equal(0, result.InputTokens);
    }

    [Fact]
    public void Read_BadSettingsOnStderr_FailsWithTheStderrText()
    {
        RunResult result = AntigravityReplyReader.Read(1, string.Empty, Fixture("bad-settings.err"));

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("--settings must be a JSON object", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_EmptyOutput_FailsWithTheExitCode()
    {
        RunResult result = AntigravityReplyReader.Read(0, string.Empty);

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Contains("no readable JSON line", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_LinesThatAreNoJsonObject_AreSkipped()
    {
        RunResult result = AntigravityReplyReader.Read(0, "not json\n[1,2]\n" + Fixture("success.jsonl"));

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Equal(14045, result.InputTokens);
    }

    [Fact]
    public void Read_NoResultEvent_FailsWithTheStderrText()
    {
        string initOnly = Fixture("success.jsonl").Split('\n')[0];

        RunResult result = AntigravityReplyReader.Read(1, initOnly, "the process was stopped");

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Equal("The run ended with no result event. the process was stopped", result.Message);
        Assert.Equal("95f77d92-155a-4f75-b021-6314630e11a2", result.SessionId);
    }

    [Theory]
    [InlineData("Please sign in", "", RunOutcome.LoginFailure)]
    [InlineData("", "Please sign in to continue", RunOutcome.LoginFailure)]
    [InlineData("authentication required", "", RunOutcome.LoginFailure)]
    [InlineData("Authentication failed: token expired", "", RunOutcome.LoginFailure)]
    [InlineData("weekly usage limit reached", "", RunOutcome.WeeklyLimit)]
    [InlineData("5-hour usage limit reached", "", RunOutcome.SessionLimit)]
    [InlineData("session limit reached", "", RunOutcome.SessionLimit)]
    [InlineData("quota exceeded", "", RunOutcome.UsageLimit)]
    [InlineData("", "AGY_ERROR: {\"short_error\":\"Too Many Requests\"}", RunOutcome.UsageLimit)]
    [InlineData("internal error", "", RunOutcome.Failed)]
    public void Read_ErrorResult_MapsToItsOutcome(string error, string stderr, RunOutcome expected)
    {
        string line = $$$"""{"event":"result","result":{"conversation_id":"c","status":"ERROR","response":"","error":"{{{error}}}","finished_reason":"error"}}""";

        RunResult result = AntigravityReplyReader.Read(3, line, stderr);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(expected != RunOutcome.Failed, result.PausesJob);
    }

    [Fact]
    public void Read_QuotaReplyWithLongReset_IsWeeklyLimit()
    {
        RunResult result = AntigravityReplyReader.Read(1, Fixture("weekly-limit.jsonl"), Fixture("weekly-limit.err"));

        Assert.Equal(RunOutcome.WeeklyLimit, result.Outcome);
        Assert.True(result.PausesJob);
        Assert.Contains("Resets in 126h8m9s", result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Individual quota reached. Resets in 4h59m.", RunOutcome.SessionLimit)]
    [InlineData("Individual quota reached. Resets in 5h0m0s.", RunOutcome.SessionLimit)]
    [InlineData("Individual quota reached. Resets in 5h0m1s.", RunOutcome.WeeklyLimit)]
    [InlineData("Individual quota reached. Resets in 45m12s.", RunOutcome.SessionLimit)]
    [InlineData("Individual quota reached.", RunOutcome.UsageLimit)]
    [InlineData("Weekly usage limit reached. Resets in 2h.", RunOutcome.WeeklyLimit)]
    [InlineData("5-hour usage limit reached. Resets in 100h.", RunOutcome.SessionLimit)]
    [InlineData("quota reached. Resets in 300.", RunOutcome.UsageLimit)]
    [InlineData("quota reached. Resets in ５5h.", RunOutcome.UsageLimit)]
    [InlineData("internal error. Resets in 2h.", RunOutcome.Failed)]
    public void Read_LimitTextWithReset_MapsByResetTime(string text, RunOutcome expected)
    {
        string line = $$$"""{"event":"result","result":{"conversation_id":"c","status":"ERROR","response":"","error":"{{{text}}}","finished_reason":"error"}}""";

        RunResult result = AntigravityReplyReader.Read(3, line);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(expected != RunOutcome.Failed, result.PausesJob);
    }

    [Fact]
    public void Read_SignInTextOnStderrWithNoReply_IsLoginFailure()
    {
        RunResult result = AntigravityReplyReader.Read(1, string.Empty, "Please sign in");

        Assert.Equal(RunOutcome.LoginFailure, result.Outcome);
    }
}
