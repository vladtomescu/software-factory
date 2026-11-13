using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

public sealed class PricedRunnerTests
{
    private static readonly ModelPrice Price = new(Input: 2m, CachedInput: 0.5m, Output: 10m);

    private static AgentRunRequest Request(string model)
    {
        return new AgentRunRequest
        {
            ClientRoot = "C:/client",
            WorktreeFolder = "C:/work",
            JobFolder = "C:/job",
            CommonPrompt = "Common prompt.",
            Model = model,
            AllowList = ["Read"],
            TimeLimit = TimeSpan.FromMinutes(1),
        };
    }

    private static RunResult Reply(decimal cost, long input = 1_000_000, long cacheRead = 2_000_000, long cacheWrite = 500_000, long output = 100_000)
    {
        return new RunResult
        {
            Outcome = RunOutcome.Succeeded,
            ExitCode = 0,
            Message = "done",
            InputTokens = input,
            CacheReadTokens = cacheRead,
            CacheCreationTokens = cacheWrite,
            OutputTokens = output,
            EstimatedCostUsd = cost,
        };
    }

    [Fact]
    public void AddMissingCost_TokensAndNoCost_ComputesTheCostFromThePrice()
    {
        RunResult result = PricedRunner.AddMissingCost(Reply(cost: 0), Price);

        // 1.5 million input tokens at 2, 2 million cached at 0.5 and 0.1 million output at 10.
        Assert.Equal(5m, result.EstimatedCostUsd);
    }

    [Fact]
    public void AddMissingCost_ReplyWithItsOwnCost_KeepsThatCost()
    {
        RunResult result = PricedRunner.AddMissingCost(Reply(cost: 0.42m), Price);

        Assert.Equal(0.42m, result.EstimatedCostUsd);
    }

    [Fact]
    public void AddMissingCost_NoTokens_StaysWithoutCost()
    {
        RunResult result = PricedRunner.AddMissingCost(Reply(cost: 0, input: 0, cacheRead: 0, cacheWrite: 0, output: 0), Price);

        Assert.Equal(0m, result.EstimatedCostUsd);
    }

    [Fact]
    public async Task RunAsync_ModelWithAPrice_AddsTheMissingCost()
    {
        PricedRunner runner = new(new FixedRunner(Reply(cost: 0)), new Dictionary<string, ModelPrice> { ["gpt-small"] = Price });

        RunResult result = await runner.RunAsync(Request("gpt-small"));

        Assert.Equal(5m, result.EstimatedCostUsd);
    }

    [Fact]
    public async Task RunAsync_ModelWithoutAPrice_ReturnsTheReplyUnchanged()
    {
        RunResult reply = Reply(cost: 0);
        PricedRunner runner = new(new FixedRunner(reply), new Dictionary<string, ModelPrice> { ["gpt-small"] = Price });

        RunResult result = await runner.RunAsync(Request("sonnet"));

        Assert.Same(reply, result);
    }

    private sealed class FixedRunner(RunResult result) : IAgentRunner
    {
        public Task<RunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(result);
        }
    }
}
