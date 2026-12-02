namespace Factory.Engine.Runs;

/// <summary>What one agent run needs. Each runner builds its own arguments from it.</summary>
public sealed record AgentRunRequest
{
    /// <summary>The client's root folder. The run starts here, so the client's rules load.</summary>
    public required string ClientRoot { get; init; }

    /// <summary>The job's worktree. The run gets access to it.</summary>
    public required string WorktreeFolder { get; init; }

    /// <summary>The git reference the job's branch merges into. The Claude runner reads the project rules where the branch left it. Null reads them from the worktree as it stands.</summary>
    public string? TargetBranch { get; init; }

    /// <summary>The job's folder. The role prompt file stays here during the run.</summary>
    public required string JobFolder { get; init; }

    /// <summary>The role prompt kept in the common repo. Each <c>{tools:&lt;part&gt;}</c> in it takes that part of the runner's tool note, see <see cref="RolePrompt"/>.</summary>
    public required string CommonPrompt { get; init; }

    /// <summary>The client's text for the same role, appended after the common prompt. Null when the client adds none.</summary>
    public string? ClientAddition { get; init; }

    public required string Model { get; init; }

    /// <summary>Tool allow-rules of the role. The texts <c>{worktree}</c> and <c>{jobFolder}</c> in a rule become those paths with forward slashes. They do the same inside <see cref="McpConfigFile"/> and <see cref="SettingsFile"/>.</summary>
    public required IReadOnlyList<string> AllowList { get; init; }

    /// <summary>The client's tool deny-rules. They win over any allow rule.</summary>
    public IReadOnlyList<string> DenyRules { get; init; } = [];

    /// <summary>One extra line for this run, appended to the prompt. Null adds nothing.</summary>
    public string? TaskNote { get; init; }

    /// <summary>The client's MCP server file for this role. The run loads only these servers. Null loads none of the client's servers.</summary>
    public string? McpConfigFile { get; init; }

    /// <summary>The client's settings file for this role, for example with hooks. Null adds none.</summary>
    public string? SettingsFile { get; init; }

    /// <summary>The run and its child processes end after this time.</summary>
    public required TimeSpan TimeLimit { get; init; }
}

/// <summary>Runs one agent and reports how it ended.</summary>
public interface IAgentRunner
{
    /// <summary>Runs the agent. Cancelling <paramref name="cancellationToken"/> kills the run and throws; an expired time limit or a start failure returns a failed result. An allow or deny rule the guard refuses throws <see cref="ArgumentException"/> and starts nothing.</summary>
    Task<RunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken = default);
}
