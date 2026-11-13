namespace Factory.Engine.Runs;

/// <summary>The list price of one model in USD per million tokens.</summary>
public sealed record ModelPrice(decimal Input, decimal CachedInput, decimal Output);

/// <summary>Adds a cost to a reply that holds tokens but no cost, from the client's price table. A reply with its own cost stays as it is.</summary>
public sealed class PricedRunner : IAgentRunner
{
    private const decimal TokensPerPriceUnit = 1_000_000m;

    private readonly IAgentRunner _inner;
    private readonly IReadOnlyDictionary<string, ModelPrice> _prices;

    /// <param name="inner">The runner that starts the agent.</param>
    /// <param name="prices">The price per model name.</param>
    public PricedRunner(IAgentRunner inner, IReadOnlyDictionary<string, ModelPrice> prices)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(prices);
        _inner = inner;
        _prices = prices;
    }

    public async Task<RunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
    {
        RunResult result = await _inner.RunAsync(request, cancellationToken);

        return _prices.TryGetValue(request.Model, out ModelPrice? price) ? AddMissingCost(result, price) : result;
    }

    /// <summary>Returns the result with a cost from the price, when it has tokens and no cost. Uncached input and cache writes use the input price, cache reads the cached input price.</summary>
    public static RunResult AddMissingCost(RunResult result, ModelPrice price)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(price);
        long tokens = result.InputTokens + result.CacheCreationTokens + result.CacheReadTokens + result.OutputTokens;
        if (result.EstimatedCostUsd != 0 || tokens == 0)
        {
            return result;
        }

        decimal cost = ((result.InputTokens + result.CacheCreationTokens) * price.Input
            + result.CacheReadTokens * price.CachedInput
            + result.OutputTokens * price.Output) / TokensPerPriceUnit;

        return result with { EstimatedCostUsd = cost };
    }
}
