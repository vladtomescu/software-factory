namespace Factory.Engine.Runs;

/// <summary>The factory's rule format, the same for every runner: <c>Read</c>, <c>Write(path)</c>, <c>Edit(path)</c>, <c>Bash(command prefix)</c> and <c>mcp__server__tool</c>. Each runner translates the rules this class resolves and checks into its own permission format.</summary>
public static class RunRules
{
    public const string WorktreePlaceholder = "{worktree}";
    public const string JobFolderPlaceholder = "{jobFolder}";

    private static readonly string[] RemovedVariablePrefixes = ["ANTHROPIC", "OPENAI", "OPENROUTER", "AZURE_OPENAI", "GEMINI", "GOOGLE_GENERATIVE_AI", "OPENCODE_CONFIG", "OPENCODE_PERMISSION"];
    private static readonly string[] RemovedVariableSuffixes = ["_API_KEY", "_AUTH_TOKEN", "_ACCESS_KEY_ID", "_SECRET_ACCESS_KEY", "_SESSION_TOKEN"];

    /// <summary>Returns the role's allow rules with <c>{worktree}</c> and <c>{jobFolder}</c> replaced by those paths in forward slashes. Throws <see cref="ArgumentException"/> for a rule that <see cref="AllowListGuard"/> refuses.</summary>
    public static IReadOnlyList<string> ResolveAllowList(AgentRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        string worktree = ToForwardSlashes(request.WorktreeFolder);
        string jobFolder = ToForwardSlashes(request.JobFolder);
        string startFolder = ToForwardSlashes(request.ClientRoot);
        List<string> rules = [];
        foreach (string rule in request.AllowList)
        {
            string resolved = rule.Replace(WorktreePlaceholder, worktree, StringComparison.Ordinal).Replace(JobFolderPlaceholder, jobFolder, StringComparison.Ordinal).Trim();
            string? problem = AllowListGuard.FindProblem(rule) ?? AllowListGuard.FindProblem(resolved, jobFolder, startFolder);
            if (problem is not null)
            {
                throw new ArgumentException($"Allow rule '{rule}' is refused. {problem}", nameof(request));
            }

            rules.Add(resolved);
        }

        return rules;
    }

    /// <summary>Returns the client's deny rules, trimmed and each one once. Throws <see cref="ArgumentException"/> for a rule that <see cref="AllowListGuard"/> or the runner's own check refuses.</summary>
    /// <param name="request">The run.</param>
    /// <param name="runnerCheck">The runner's own check of one deny rule, which returns why the runner cannot enforce it, or null.</param>
    public static IReadOnlyList<string> CheckDenyRules(AgentRunRequest request, Func<string, string?>? runnerCheck = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        foreach (string rule in request.DenyRules)
        {
            string? problem = AllowListGuard.FindDenyProblem(rule) ?? runnerCheck?.Invoke(rule);
            if (problem is not null)
            {
                throw new ArgumentException($"Deny rule '{rule}' is refused. {problem}", nameof(request));
            }
        }

        return [.. request.DenyRules.Select(rule => rule.Trim()).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Replaces <c>{worktree}</c> and <c>{jobFolder}</c> in a client run file with those paths in forward slashes, so the text stays valid JSON.</summary>
    public static string ResolveRunFile(string text, AgentRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(request);

        return text
            .Replace(WorktreePlaceholder, ToForwardSlashes(request.WorktreeFolder), StringComparison.Ordinal)
            .Replace(JobFolderPlaceholder, ToForwardSlashes(request.JobFolder), StringComparison.Ordinal);
    }

    /// <summary>True for a variable that holds a provider key or overrides a run's config, so a child runner keeps only its stored login.</summary>
    public static bool IsRemovedVariable(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        return RemovedVariablePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            || RemovedVariableSuffixes.Any(suffix => name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    public static string ToForwardSlashes(string path)
    {
        return path.Replace('\\', '/').TrimEnd('/');
    }
}
