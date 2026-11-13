using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

/// <summary>The fixtures are replies of <c>opencode run --format json</c> v2.2.7 on <c>opencode/big-pickle</c>, recorded by the headless probe.</summary>
public sealed class OpenCodeReplyReaderTests
{
    private static string Fixture(string name)
    {
        return File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "opencode", name));
    }

    [Fact]
    public void Read_BasicReply_ReturnsTextSessionAndTokens()
    {
        RunResult result = OpenCodeReplyReader.Read(0, Fixture("basic.jsonl"));

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.StartsWith("My current working folder is", result.Message, StringComparison.Ordinal);
        Assert.Equal("ses_00000000000000000000000003", result.SessionId);
        Assert.Equal(8105, result.InputTokens);
        Assert.Equal(24, result.OutputTokens);
        Assert.Equal(1664, result.CacheReadTokens);
        Assert.Equal(0, result.CacheCreationTokens);
        Assert.Equal(0m, result.EstimatedCostUsd);
        Assert.Equal(179, result.DurationMilliseconds);
        Assert.Empty(result.DeniedCalls);
    }

    [Fact]
    public void Read_SeveralSteps_SumsTokensAndTakesTheLastText()
    {
        RunResult result = OpenCodeReplyReader.Read(0, Fixture("permissions.jsonl"));

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.StartsWith("Results, in order", result.Message, StringComparison.Ordinal);
        Assert.EndsWith("PINEAPPLE", result.Message, StringComparison.Ordinal);
        Assert.Equal(2700, result.InputTokens);
        Assert.Equal(552 + 241, result.OutputTokens);
        Assert.Equal(8064, result.CacheReadTokens);
    }

    [Fact]
    public void Read_RefusedCalls_ListsEachDenialWithItsInput()
    {
        RunResult result = OpenCodeReplyReader.Read(0, Fixture("permissions.jsonl"));

        Assert.Equal(3, result.DeniedCalls.Count);
        Assert.Equal(new DeniedCall("shell", "git log --oneline -1"), result.DeniedCalls[0]);
        Assert.Equal("write", result.DeniedCalls[1].ToolName);
        Assert.Contains("new.txt", result.DeniedCalls[1].Command, StringComparison.Ordinal);
        Assert.Contains("outside.txt", result.DeniedCalls[2].Command, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_CompletedToolCalls_AreNotDenials()
    {
        RunResult result = OpenCodeReplyReader.Read(0, Fixture("edit-relative.jsonl"));

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Empty(result.DeniedCalls);
        Assert.Equal(1841 + 147, result.InputTokens);
    }

    [Fact]
    public void Read_NoRouteError_IsLoginFailure()
    {
        RunResult result = OpenCodeReplyReader.Read(1, Fixture("no-route.jsonl"));

        Assert.Equal(RunOutcome.LoginFailure, result.Outcome);
        Assert.True(result.PausesJob);
        Assert.Contains("Model unavailable", result.Message, StringComparison.Ordinal);
        Assert.Equal("ses_00000000000000000000000004", result.SessionId);
    }

    [Theory]
    [InlineData("""{"type":"error","sessionID":"s","error":{"name":"APIError","data":{"message":"Too Many Requests","statusCode":429}}}""", RunOutcome.UsageLimit)]
    [InlineData("""{"type":"error","sessionID":"s","error":{"name":"APIError","data":{"message":"Unauthorized","statusCode":401}}}""", RunOutcome.LoginFailure)]
    [InlineData("""{"type":"error","sessionID":"s","error":{"name":"AuthError","data":{"message":"No credentials"}}}""", RunOutcome.LoginFailure)]
    [InlineData("""{"type":"error","sessionID":"s","error":{"name":"APIError","data":{"message":"Internal error","statusCode":500}}}""", RunOutcome.Failed)]
    public void Read_HandBuiltErrors_MapToTheirOutcome(string line, RunOutcome expected)
    {
        RunResult result = OpenCodeReplyReader.Read(1, line);

        Assert.Equal(expected, result.Outcome);
    }

    [Fact]
    public void Read_ErrorEventWithExitZero_Fails()
    {
        RunResult result = OpenCodeReplyReader.Read(0, Fixture("basic.jsonl") + """{"type":"error","sessionID":"s","error":{"type":"unknown","message":"boom"}}""");

        Assert.Equal(RunOutcome.Failed, result.Outcome);
    }

    [Fact]
    public void Read_NoJsonLine_FailsWithTheOutput()
    {
        RunResult result = OpenCodeReplyReader.Read(0, "not json", "some stderr");

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Contains("not json", result.Message, StringComparison.Ordinal);
        Assert.Contains("some stderr", result.Message, StringComparison.Ordinal);
    }
}
