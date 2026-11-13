using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

public sealed class CodexReplyReaderTests
{
    private static RunResult ReadFixture(string name, int exitCode)
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "codex");

        return CodexReplyReader.Read(exitCode, File.ReadAllText(Path.Combine(folder, name + ".jsonl")), File.ReadAllText(Path.Combine(folder, name + ".stderr.txt")));
    }

    [Fact]
    public void Read_SuccessfulReply_ReturnsMessageSessionAndUncachedTokens()
    {
        RunResult result = ReadFixture("01-basic", 0);

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.EndsWith("PINEAPPLE", result.Message);
        Assert.Equal("00000000-0000-0000-0000-000000000104", result.SessionId);
        Assert.Equal(16304 - 11136, result.InputTokens);
        Assert.Equal(11136, result.CacheReadTokens);
        Assert.Equal(0, result.CacheCreationTokens);
        Assert.Equal(33, result.OutputTokens);
        Assert.Equal(0m, result.EstimatedCostUsd);
        Assert.Empty(result.DeniedCalls);
    }

    [Fact]
    public void Read_MissingLogin_ReturnsLoginFailureWithTurnMessage()
    {
        RunResult result = ReadFixture("02-own-home-nologin", 1);

        Assert.Equal(RunOutcome.LoginFailure, result.Outcome);
        Assert.True(result.PausesJob);
        Assert.StartsWith("unexpected status 401 Unauthorized", result.Message);
    }

    [Fact]
    public void Read_RefusedPatch_IsTheOnlyDenial()
    {
        RunResult result = ReadFixture("12-permissions-patch", 0);

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.StartsWith("1. Create `new.txt`", result.Message);
        DeniedCall denied = Assert.Single(result.DeniedCalls);
        Assert.Equal("patch", denied.ToolName);
        Assert.StartsWith("patch rejected: writing outside of the project", denied.Command);
        Assert.DoesNotContain(result.DeniedCalls, call => call.Command.Contains("exec_command failed", StringComparison.Ordinal));
        Assert.DoesNotContain(result.DeniedCalls, call => call.ToolName == "file_change");
        Assert.Equal(111973 - 84096, result.InputTokens);
        Assert.Equal(531, result.OutputTokens);
    }

    [Fact]
    public void Read_ShellWriteTheSandboxDenies_ListsCommand()
    {
        RunResult result = ReadFixture("14-permissions-realpath", 0);

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Equal(2, result.DeniedCalls.Count);
        Assert.Equal("patch", result.DeniedCalls[0].ToolName);
        Assert.Equal("shell", result.DeniedCalls[1].ToolName);
        Assert.Contains("Set-Content -Path", result.DeniedCalls[1].Command);
    }

    [Fact]
    public void Read_FailedCommandWithoutAccessDenied_IsNoDenial()
    {
        string stdout = """
            {"type":"item.completed","item":{"id":"item_1","type":"command_execution","command":"pwsh -Command 'Get-Content -LiteralPath C:/job/questions.md'","aggregated_output":"Get-Content: Cannot find path 'C:/job/questions.md' because it does not exist.","exit_code":1,"status":"failed"}}
            {"type":"item.completed","item":{"id":"item_2","type":"command_execution","command":"pwsh -Command './tests/check.sh'","aggregated_output":"check failed","exit_code":1,"status":"failed"}}
            {"type":"item.completed","item":{"id":"item_3","type":"agent_message","text":"done"}}
            """;

        RunResult result = CodexReplyReader.Read(0, stdout, "2026-11-13T11:49:02.138293Z ERROR codex_core::tools::router: error=Exit code: 1\nOutput:\nboom");

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Empty(result.DeniedCalls);
    }

    [Theory]
    [InlineData("You\u2019ve hit your usage limit. Upgrade to Pro to continue.", RunOutcome.UsageLimit)]
    [InlineData("Quota exceeded. Check your plan and billing details.", RunOutcome.UsageLimit)]
    [InlineData("exceeded retry limit, last status: 429 Too Many Requests", RunOutcome.UsageLimit)]
    [InlineData("stream disconnected before completion", RunOutcome.Failed)]
    public void Read_FailedTurn_MapsItsMessage(string message, RunOutcome expected)
    {
        string stdout = "{\"type\":\"thread.started\",\"thread_id\":\"t1\"}\n{\"type\":\"turn.failed\",\"error\":{\"message\":\"" + message + "\"}}\n";

        RunResult result = CodexReplyReader.Read(1, stdout);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(message, result.Message);
        Assert.Equal("t1", result.SessionId);
    }

    [Fact]
    public void Read_NoEvents_ReturnsFailedWithStderr()
    {
        RunResult result = CodexReplyReader.Read(1, string.Empty, "Error: approval_policy = \"untrusted\" is no longer supported");

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Contains("no readable reply", result.Message);
        Assert.Contains("no longer supported", result.Message);
    }

    [Fact]
    public void Read_FailedTurnWithZeroExit_IsFailed()
    {
        RunResult result = CodexReplyReader.Read(0, "{\"type\":\"turn.failed\",\"error\":{\"message\":\"boom\"}}");

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Equal("boom", result.Message);
    }
}
