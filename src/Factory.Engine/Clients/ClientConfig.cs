using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Factory.Engine.Jobs;
using Factory.Engine.Runs;

namespace Factory.Engine.Clients;

/// <summary>Thrown when a client folder cannot be used. The message names the missing or invalid field or file.</summary>
public sealed class ClientConfigException : Exception
{
    public ClientConfigException(string message)
        : base(message)
    {
    }

    public ClientConfigException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>The words the board shows for a work item and for a reviewed code change.</summary>
public sealed record DisplayNames(string Ticket, string Change);

/// <summary>A board panel: a collect script, a prompt and the file the run writes. <see cref="Prompt"/> and <see cref="OutputFile"/> are paths relative to the client folder. <see cref="OutputFile"/> holds <c>{date}</c> in its file name, which the engine replaces with the day as <c>yyyy-MM-dd</c>. A run uses <see cref="Model"/>. <see cref="TimeLimitMinutes"/> limits the collect script and the agent, each on its own.</summary>
public sealed record PanelConfig(string Name, string Title, string CollectScript, string Prompt, string OutputFile, string Model = PanelConfig.DefaultModel, double TimeLimitMinutes = PanelConfig.DefaultTimeLimitMinutes)
{
    public const string DefaultModel = "sonnet";
    public const double DefaultTimeLimitMinutes = 10;
    public const string DatePlaceholder = "{date}";
}

/// <summary>The project of a ticket and the ticket's number inside it. <see cref="Project"/> is null when the ticket id holds no project path, and <see cref="Number"/> is then the whole id.</summary>
public sealed record TicketProject(string? Project, string Number);

/// <summary>A job action, started and stopped by client scripts. Only jobs whose ticket lies in one of <see cref="Projects"/> offer it, and without that list every job does.</summary>
public sealed record JobActionConfig(string Name, string Label, string StartScript, string StopScript, IReadOnlyList<string>? Projects = null)
{
    /// <summary>Tells whether a job with this ticket id offers the action. Project paths match without regard to case.</summary>
    public bool IsOfferedFor(string ticketId)
    {
        return Projects is null || (ClientConfig.ProjectPathOf(ticketId) is { } path && Projects.Contains(path, StringComparer.OrdinalIgnoreCase));
    }
}

/// <summary>The model of one role per job risk. In <c>client.json</c> a role holds one model name for every risk, or an object with <c>low</c>, <c>medium</c> and <c>high</c>.</summary>
public sealed record RoleModel(string Low, string Medium, string High)
{
    public string For(JobRisk risk)
    {
        return risk switch
        {
            JobRisk.Low => Low,
            JobRisk.Medium => Medium,
            JobRisk.High => High,
            _ => throw new ArgumentOutOfRangeException(nameof(risk), risk, "Unknown risk."),
        };
    }
}

/// <summary>The settings of one client, read from <c>client.json</c> in the client folder.</summary>
public sealed partial record ClientConfig
{
    public const string ConfigFileName = "client.json";
    public const string ScriptsFolderName = "scripts";
    public const double DefaultScriptTimeLimitMinutes = 60;
    public const string DefaultBoardTitle = "Factory board";

    private const string ScriptTimeLimitField = "scriptTimeLimitMinutes";
    private const string DenyRulesField = "denyRules";
    private const string BoardTitleField = "boardTitle";
    private const string MergeScriptField = "mergeScript";
    private const string ReleaseScriptField = "releaseScript";
    private const string ReleasePollField = "releasePollMinutes";
    private const string ProjectNamesField = "projectNames";
    private const string RunnerField = "runner";
    private const string StepUpField = "stepUp";
    private const string PricesField = "prices";
    private const string SecurityPathsField = "securityPaths";
    private const string BaselineGateField = "baselineGate";
    private const string SpecApprovalField = "specApproval";
    private const char ProjectNumberSeparator = '#';
    private const char ProjectPathSeparator = '/';

    public const double DefaultReleasePollMinutes = 30;
    public const string DefaultRunner = ClaudeRunner.RunnerName;

    /// <summary>The runners a client can name in <c>runner</c>.</summary>
    public static readonly IReadOnlyList<string> Runners = [ClaudeRunner.RunnerName, CodexRunner.RunnerName, OpenCodeRunner.RunnerName, AntigravityRunner.RunnerName];

    /// <summary>The six scripts every client provides.</summary>
    public static readonly IReadOnlyList<string> RequiredScripts =
    [
        "tickets.ps1",
        "prepare.ps1",
        "checks.ps1",
        "deliver.ps1",
        "change-state.ps1",
        "cleanup.ps1",
    ];

    /// <summary>The roles the engine runs, named after their prompt files. Each needs a time limit, a model and an allow-list.</summary>
    public static readonly IReadOnlyList<string> RequiredRoles =
    [
        "spec-writer",
        "builder",
        "verifier",
        "reviewer-code",
        "reviewer-security",
        "summary-writer",
        "findings-writer",
    ];

    private static readonly string[] RequiredFields =
    [
        "rootFolder",
        "port",
        "concurrency",
        "rounds",
        "timeLimits",
        "models",
        "allowLists",
        "protectedPaths",
        "repoTargets",
        "displayNames.ticket",
        "displayNames.change",
    ];

    private static readonly string[] RequiredPanelFields = ["name", "title", "collectScript", "prompt", "outputFile"];
    private static readonly string[] RequiredActionFields = ["name", "label", "startScript", "stopScript"];
    private static readonly string[] RiskFields = ["low", "medium", "high"];
    private static readonly string[] StepUpFields = ["from", "to"];
    private static readonly string[] PriceFields = ["input", "cachedInput", "output"];

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter() } };

    /// <summary>The client's root folder: runs start here, and script paths stay inside it. In <c>client.json</c> it is absolute or relative to the client folder.</summary>
    public string RootFolder { get; init; } = string.Empty;

    public int Port { get; init; }

    public int Concurrency { get; init; }

    public int Rounds { get; init; }

    /// <summary>Minutes per agent role.</summary>
    public IReadOnlyDictionary<string, int> TimeLimits { get; init; } = new Dictionary<string, int>();

    /// <summary>The minutes any one client script may run, except a panel's collect script, which has the panel's limit. Optional in <c>client.json</c>.</summary>
    public double ScriptTimeLimitMinutes { get; init; } = DefaultScriptTimeLimitMinutes;

    /// <summary>Model per agent role and job risk.</summary>
    public IReadOnlyDictionary<string, RoleModel> Models { get; init; } = new Dictionary<string, RoleModel>();

    /// <summary>Tool allow-rules per agent role.</summary>
    public IReadOnlyDictionary<string, string[]> AllowLists { get; init; } = new Dictionary<string, string[]>();

    /// <summary>Tool deny-rules for every run of every role. Optional in <c>client.json</c>.</summary>
    public IReadOnlyList<string> DenyRules { get; init; } = [];

    public IReadOnlyList<string> ProtectedPaths { get; init; } = [];

    /// <summary>Path patterns with the syntax of <see cref="ProtectedPaths"/>. A job whose diff changes a matching path gets the security review, whatever its spec says. Optional in <c>client.json</c>.</summary>
    public IReadOnlyList<string> SecurityPaths { get; init; } = [];

    /// <summary>True runs the client's checks once on each job's fresh worktree, before the spec writer's first run. Optional in <c>client.json</c>.</summary>
    public bool BaselineGate { get; init; }

    /// <summary>The risks whose ready spec waits for a person's approval before the build. Optional in <c>client.json</c>.</summary>
    public IReadOnlyList<JobRisk> SpecApproval { get; init; } = [];

    /// <summary>Target branch per repo.</summary>
    public IReadOnlyDictionary<string, string> RepoTargets { get; init; } = new Dictionary<string, string>();

    public DisplayNames DisplayNames { get; init; } = new(string.Empty, string.Empty);

    public IReadOnlyList<PanelConfig> Panels { get; init; } = [];

    public IReadOnlyList<JobActionConfig> JobActions { get; init; } = [];

    /// <summary>MCP server file per agent role, relative to the client folder. A role with a file loads only its servers. Optional in <c>client.json</c>.</summary>
    public IReadOnlyDictionary<string, string> McpConfigs { get; init; } = new Dictionary<string, string>();

    /// <summary>Settings file per agent role, relative to the client folder, for example with hooks. Optional in <c>client.json</c>.</summary>
    public IReadOnlyDictionary<string, string> SettingsFiles { get; init; } = new Dictionary<string, string>();

    /// <summary>The name in the board's page title and header. Optional in <c>client.json</c>.</summary>
    public string BoardTitle { get; init; } = DefaultBoardTitle;

    /// <summary>The script that merges a job's open change on his Merge click, relative to the client folder. Optional in <c>client.json</c>: without it the board offers no Merge button.</summary>
    public string? MergeScript { get; init; }

    /// <summary>The script that tells whether a merged job's change reached a release, relative to the client folder. Optional in <c>client.json</c>: without it a merged job leaves the board once its wrap-up ends.</summary>
    public string? ReleaseScript { get; init; }

    /// <summary>The minutes between two release checks of one merged job. The first check runs at once. Optional in <c>client.json</c>.</summary>
    public double ReleasePollMinutes { get; init; } = DefaultReleasePollMinutes;

    /// <summary>Display name per project path. Optional in <c>client.json</c>: a project missing from it shows the last segment of its path.</summary>
    public IReadOnlyDictionary<string, string> ProjectNames { get; init; } = new Dictionary<string, string>();

    /// <summary>The agent runner of every run: <c>claude</c>, <c>codex</c>, <c>opencode</c> or <c>antigravity</c>. Optional in <c>client.json</c>.</summary>
    public string Runner { get; init; } = DefaultRunner;

    /// <summary>The builder's step-up after failed rounds. Optional in <c>client.json</c>.</summary>
    public BuilderStepUp StepUp { get; init; } = BuilderStepUp.Default;

    /// <summary>The list price per model name, used only for a reply that holds tokens but no cost. Optional in <c>client.json</c>.</summary>
    public IReadOnlyDictionary<string, ModelPrice> Prices { get; init; } = new Dictionary<string, ModelPrice>();

    /// <summary>The folder the config was loaded from.</summary>
    public string ClientFolder { get; init; } = string.Empty;

    public string ScriptsFolder => Path.Combine(ClientFolder, ScriptsFolderName);

    /// <summary>Reads and checks <c>client.json</c> and the six required scripts. Throws <see cref="ClientConfigException"/> naming the first problem.</summary>
    public static ClientConfig Load(string clientFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientFolder);
        string folder = Path.GetFullPath(clientFolder);
        string file = Path.Combine(folder, ConfigFileName);
        if (!File.Exists(file))
        {
            throw new ClientConfigException($"Client config file not found: {file}");
        }

        JsonObject root = ParseRoot(file);
        ValidateFields(root);
        ValidateRoles(root);
        ValidateDenyRules(root);
        ExpandSingleModels(root);

        ClientConfig config;
        try
        {
            config = root.Deserialize<ClientConfig>(JsonOptions)
                ?? throw new ClientConfigException($"Client config is empty: {file}");
        }
        catch (JsonException ex)
        {
            throw new ClientConfigException($"Client config field '{ex.Path}' is invalid: {ex.Message}", ex);
        }

        string rootFolder = Path.GetFullPath(Path.Combine(folder, config.RootFolder));
        if (!Directory.Exists(rootFolder))
        {
            throw new ClientConfigException($"Client config field 'rootFolder' names a folder that does not exist: {rootFolder}");
        }

        // Project paths ignore case, as the tracker's paths do.
        Dictionary<string, string> projectNames = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string path, string name) in config.ProjectNames)
        {
            if (!projectNames.TryAdd(path, name))
            {
                throw new ClientConfigException($"Client config field '{ProjectNamesField}' names the project '{path}' twice.");
            }
        }

        config = config with { ClientFolder = folder, RootFolder = rootFolder, ProjectNames = projectNames };
        config.ValidateScripts();
        config.ValidatePanels();
        config.ValidateRoleFiles(config.McpConfigs, "mcpConfigs");
        config.ValidateRoleFiles(config.SettingsFiles, "settingsFiles");

        return config;
    }

    /// <summary>Resolves a script path from the config against the client folder. Throws when it leaves the root folder.</summary>
    public string ResolveScript(string relativePath)
    {
        string full = Path.GetFullPath(Path.Combine(ClientFolder, relativePath));
        string root = Path.GetFullPath(RootFolder + Path.DirectorySeparatorChar);
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new ClientConfigException($"Client script '{relativePath}' lies outside the root folder {RootFolder}.");
        }

        return full;
    }

    /// <summary>Splits a ticket id such as <c>group/repo#3</c> at its last <c>#</c> into the project's display name and the number. An id without a project path keeps its whole text as the number.</summary>
    public TicketProject DescribeTicket(string ticketId)
    {
        if (ProjectPathOf(ticketId) is not { } path)
        {
            return new TicketProject(null, ticketId);
        }

        string name = ProjectNames.TryGetValue(path, out string? configured) ? configured : path[(path.LastIndexOf(ProjectPathSeparator) + 1)..];

        return new TicketProject(name, ticketId[(path.Length + 1)..]);
    }

    /// <summary>Returns the project path of a ticket id such as <c>group/repo#3</c>: the text before its last <c>#</c>. An id without a project path or without a number returns null.</summary>
    public static string? ProjectPathOf(string ticketId)
    {
        ArgumentNullException.ThrowIfNull(ticketId);
        int separator = ticketId.LastIndexOf(ProjectNumberSeparator);

        return separator <= 0 || separator == ticketId.Length - 1 ? null : ticketId[..separator];
    }

    private static JsonObject ParseRoot(string file)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(file)) as JsonObject
                ?? throw new ClientConfigException($"Client config must be a JSON object: {file}");
        }
        catch (JsonException ex)
        {
            throw new ClientConfigException($"Client config is not valid JSON: {ex.Message}", ex);
        }
    }

    private static void ValidateFields(JsonObject root)
    {
        foreach (string path in RequiredFields)
        {
            RequireField(root, path, path);
        }

        RequirePositive(root, "port");
        RequirePositive(root, "concurrency");
        RequirePositive(root, "rounds");
        if (root[ScriptTimeLimitField] is not null && !(root[ScriptTimeLimitField] is JsonValue limit && limit.TryGetValue(out double minutes) && minutes > 0))
        {
            throw new ClientConfigException($"Client config field '{ScriptTimeLimitField}' must be a number above 0.");
        }

        ValidateRunner(root);
        ValidateStepUp(root);
        ValidatePrices(root);
        ValidateSecurityPaths(root);
        ValidateBaselineGate(root);
        ValidateSpecApproval(root);
        RequireTextWhenPresent(root, BoardTitleField);
        RequireTextWhenPresent(root, MergeScriptField);
        RequireTextWhenPresent(root, ReleaseScriptField);
        ValidateProjectNames(root);
        if (root[ReleasePollField] is not null && !(root[ReleasePollField] is JsonValue poll && poll.TryGetValue(out double pollMinutes) && pollMinutes > 0))
        {
            throw new ClientConfigException($"Client config field '{ReleasePollField}' must be a number above 0.");
        }

        ValidateItems(root, "panels", RequiredPanelFields);
        ValidateItems(root, "jobActions", RequiredActionFields);
        ValidateActionProjects(root);
    }

    private static void ValidateActionProjects(JsonObject root)
    {
        JsonArray actions = root["jobActions"] as JsonArray ?? [];
        for (int i = 0; i < actions.Count; i++)
        {
            if (!actions[i]!.AsObject().TryGetPropertyValue("projects", out JsonNode? projects))
            {
                continue;
            }

            bool valid = projects is JsonArray { Count: > 0 } paths
                && paths.All(path => path is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text));
            if (!valid)
            {
                throw new ClientConfigException($"Client config field 'jobActions[{i}].projects' must be a list of project paths that is not empty.");
            }
        }
    }

    private static void ValidateRoles(JsonObject root)
    {
        foreach (string role in RequiredRoles)
        {
            bool hasLimit = RoleEntry(root, "timeLimits", role) is JsonValue limit && limit.TryGetValue(out int minutes) && minutes > 0;
            if (!hasLimit)
            {
                throw new ClientConfigException($"Client config role '{role}' needs a time limit above 0 in 'timeLimits'.");
            }

            ValidateModel(role, RoleEntry(root, "models", role));

            if (RoleEntry(root, "allowLists", role) is not JsonArray { Count: > 0 })
            {
                throw new ClientConfigException($"Client config role '{role}' needs a list with at least one rule in 'allowLists'.");
            }
        }

        bool isAntigravity = (root[RunnerField]?.GetValue<string>() ?? DefaultRunner) == AntigravityRunner.RunnerName;
        foreach ((string role, JsonNode? rules) in (root["allowLists"] as JsonObject) ?? [])
        {
            foreach (JsonNode? rule in (rules as JsonArray) ?? [])
            {
                string text = rule?.ToString() ?? string.Empty;
                string? problem = isAntigravity ? AntigravityRules.FindAllowProblem(text) : AllowListGuard.FindProblem(text);
                if (problem is not null)
                {
                    throw new ClientConfigException($"Client config role '{role}' has the allow rule '{text}', which is refused. {problem}");
                }
            }
        }
    }

    private static void ValidateDenyRules(JsonObject root)
    {
        if (!root.ContainsKey(DenyRulesField))
        {
            return;
        }

        if (root[DenyRulesField] is not JsonArray rules)
        {
            throw new ClientConfigException($"Client config field '{DenyRulesField}' must be an array.");
        }

        string runner = root[RunnerField]?.GetValue<string>() ?? DefaultRunner;
        Func<string, string?>? runnerCheck = runner switch
        {
            ClaudeRunner.RunnerName => ClaudeRunner.FindDenyProblem,
            CodexRunner.RunnerName => CodexRunner.FindDenyProblem,
            OpenCodeRunner.RunnerName => OpenCodeRunner.FindDenyProblem,
            AntigravityRunner.RunnerName => AntigravityRunner.FindDenyProblem,
            _ => null,
        };

        foreach (JsonNode? rule in rules)
        {
            string text = rule?.ToString() ?? string.Empty;
            string? problem = AllowListGuard.FindDenyProblem(text) ?? runnerCheck?.Invoke(text);
            if (problem is not null)
            {
                throw new ClientConfigException($"Client config field '{DenyRulesField}' has the rule '{text}', which is refused. {problem}");
            }
        }
    }

    private static JsonNode? RoleEntry(JsonObject root, string field, string role)
    {
        return (root[field] as JsonObject)?[role];
    }

    private static void ValidateModel(string role, JsonNode? model)
    {
        if (model is JsonObject perRisk)
        {
            foreach (string risk in RiskFields)
            {
                RequireField(perRisk, risk, $"models.{role}.{risk}");
            }

            return;
        }

        bool hasName = model is JsonValue value && value.TryGetValue(out string? name) && !string.IsNullOrWhiteSpace(name);
        if (!hasName)
        {
            throw new ClientConfigException($"Client config role '{role}' needs a model in 'models': one name, or an object with {string.Join(", ", RiskFields)}.");
        }
    }

    /// <summary>Turns each role's single model name into the object form, so one record shape holds both.</summary>
    private static void ExpandSingleModels(JsonObject root)
    {
        JsonObject models = root["models"]!.AsObject();
        foreach (string role in models.Select(entry => entry.Key).ToList())
        {
            if (models[role] is JsonValue single && single.TryGetValue(out string? name))
            {
                models[role] = new JsonObject { [RiskFields[0]] = name, [RiskFields[1]] = name, [RiskFields[2]] = name };
            }
        }
    }

    private static void ValidateItems(JsonObject root, string arrayName, string[] fields)
    {
        if (root[arrayName] is null)
        {
            return;
        }

        if (root[arrayName] is not JsonArray items)
        {
            throw new ClientConfigException($"Client config field '{arrayName}' must be an array.");
        }

        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is not JsonObject item)
            {
                throw new ClientConfigException($"Client config field '{arrayName}[{i}]' must be an object.");
            }

            foreach (string field in fields)
            {
                RequireField(item, field, $"{arrayName}[{i}].{field}");
            }
        }
    }

    private static void RequireField(JsonObject node, string path, string reportedPath)
    {
        JsonNode? current = node;
        foreach (string part in path.Split('.'))
        {
            current = (current as JsonObject)?[part];
        }

        bool missing = current is null
            || (current is JsonValue value && value.TryGetValue(out string? text) && string.IsNullOrWhiteSpace(text));
        if (missing)
        {
            throw new ClientConfigException($"Client config field '{reportedPath}' is missing.");
        }
    }

    private static void RequireTextWhenPresent(JsonObject root, string field)
    {
        if (root.ContainsKey(field) && !(root[field] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text)))
        {
            throw new ClientConfigException($"Client config field '{field}' must be text that is not blank.");
        }
    }

    private static void ValidateProjectNames(JsonObject root)
    {
        if (!root.ContainsKey(ProjectNamesField))
        {
            return;
        }

        if (root[ProjectNamesField] is not JsonObject names)
        {
            throw new ClientConfigException($"Client config field '{ProjectNamesField}' must be an object of project paths and names.");
        }

        foreach ((string path, JsonNode? name) in names)
        {
            if (!(name is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text)))
            {
                throw new ClientConfigException($"Client config field '{ProjectNamesField}.{path}' must be text that is not blank.");
            }
        }
    }

    private static void ValidateRunner(JsonObject root)
    {
        if (!root.ContainsKey(RunnerField))
        {
            return;
        }

        bool known = root[RunnerField] is JsonValue value && value.TryGetValue(out string? runner) && Runners.Contains(runner, StringComparer.Ordinal);
        if (!known)
        {
            throw new ClientConfigException($"Client config field '{RunnerField}' must be one of {string.Join(", ", Runners)}.");
        }
    }

    private static void ValidateStepUp(JsonObject root)
    {
        if (!root.ContainsKey(StepUpField))
        {
            return;
        }

        if (root[StepUpField] is not JsonObject stepUp)
        {
            throw new ClientConfigException($"Client config field '{StepUpField}' must be an object with {string.Join(" and ", StepUpFields)}.");
        }

        foreach (string field in StepUpFields)
        {
            RequireField(stepUp, field, $"{StepUpField}.{field}");
        }
    }

    private static void ValidatePrices(JsonObject root)
    {
        if (!root.ContainsKey(PricesField))
        {
            return;
        }

        if (root[PricesField] is not JsonObject prices)
        {
            throw new ClientConfigException($"Client config field '{PricesField}' must be an object of model names and prices.");
        }

        foreach ((string model, JsonNode? price) in prices)
        {
            foreach (string field in PriceFields)
            {
                bool valid = (price as JsonObject)?[field] is JsonValue value && value.TryGetValue(out decimal amount) && amount >= 0;
                if (!valid)
                {
                    throw new ClientConfigException($"Client config field '{PricesField}.{model}.{field}' must be a number of USD per million tokens, 0 or above.");
                }
            }
        }
    }

    private static void ValidateSecurityPaths(JsonObject root)
    {
        if (root.ContainsKey(SecurityPathsField) && !(root[SecurityPathsField] is JsonArray paths && paths.All(path => path is JsonValue value && value.TryGetValue(out string? _))))
        {
            throw new ClientConfigException($"Client config field '{SecurityPathsField}' must be an array of path patterns.");
        }
    }

    private static void ValidateBaselineGate(JsonObject root)
    {
        if (root.ContainsKey(BaselineGateField) && !(root[BaselineGateField] is JsonValue value && value.TryGetValue(out bool _)))
        {
            throw new ClientConfigException($"Client config field '{BaselineGateField}' must be true or false.");
        }
    }

    private static void ValidateSpecApproval(JsonObject root)
    {
        if (root.ContainsKey(SpecApprovalField) && !(root[SpecApprovalField] is JsonArray risks && risks.All(risk => risk is JsonValue value && value.TryGetValue(out string? text) && RiskFields.Contains(text, StringComparer.Ordinal))))
        {
            throw new ClientConfigException($"Client config field '{SpecApprovalField}' must be an array of risks: {string.Join(", ", RiskFields)}.");
        }
    }

    private static void RequirePositive(JsonObject root, string field)
    {
        bool valid = root[field] is JsonValue value && value.TryGetValue(out int number) && number > 0;
        if (!valid)
        {
            throw new ClientConfigException($"Client config field '{field}' must be a positive whole number.");
        }
    }

    private void ValidateScripts()
    {
        foreach (string script in RequiredScripts)
        {
            RequireScriptFile(Path.Combine(ScriptsFolder, script), $"{ScriptsFolderName}/{script}");
        }

        foreach (PanelConfig panel in Panels)
        {
            RequireScriptFile(ResolveScript(panel.CollectScript), panel.CollectScript);
        }

        foreach (JobActionConfig action in JobActions)
        {
            RequireScriptFile(ResolveScript(action.StartScript), action.StartScript);
            RequireScriptFile(ResolveScript(action.StopScript), action.StopScript);
        }

        if (MergeScript is not null)
        {
            RequireScriptFile(ResolveScript(MergeScript), MergeScript);
        }

        if (ReleaseScript is not null)
        {
            RequireScriptFile(ResolveScript(ReleaseScript), ReleaseScript);
        }
    }

    /// <summary>Resolves a panel's prompt or output path against the client folder. Throws when it leaves the root folder.</summary>
    public string ResolvePanelPath(string relativePath)
    {
        string full = Path.GetFullPath(Path.Combine(ClientFolder, relativePath));
        string root = Path.GetFullPath(RootFolder + Path.DirectorySeparatorChar);
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new ClientConfigException($"Client panel path '{relativePath}' lies outside the root folder {RootFolder}.");
        }

        return full;
    }

    private void ValidatePanels()
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (PanelConfig panel in Panels)
        {
            if (!PanelNamePattern().IsMatch(panel.Name))
            {
                throw new ClientConfigException($"Client panel name '{panel.Name}' must use lowercase letters, digits and hyphens only.");
            }

            if (!names.Add(panel.Name))
            {
                throw new ClientConfigException($"Client panel name '{panel.Name}' is used twice.");
            }

            string fileName = Path.GetFileName(panel.OutputFile);
            string folderPart = panel.OutputFile[..^fileName.Length];
            if (!fileName.Contains(PanelConfig.DatePlaceholder, StringComparison.Ordinal) || folderPart.Contains(PanelConfig.DatePlaceholder, StringComparison.Ordinal))
            {
                throw new ClientConfigException($"Client panel '{panel.Name}' needs {PanelConfig.DatePlaceholder} in the file name of 'outputFile', so each day keeps its own file.");
            }

            ResolvePanelPath(panel.OutputFile);
            RequireScriptFile(ResolvePanelPath(panel.Prompt), panel.Prompt);
            if (string.IsNullOrWhiteSpace(panel.Model) || panel.TimeLimitMinutes <= 0)
            {
                throw new ClientConfigException($"Client panel '{panel.Name}' needs a model and a time limit above 0.");
            }
        }
    }

    /// <summary>Resolves a role's MCP server or settings file against the client folder, or returns null when the role has none. <see cref="Load"/> has checked the path.</summary>
    public string? ResolveRoleFile(IReadOnlyDictionary<string, string> files, string role)
    {
        return files.TryGetValue(role, out string? relativePath) ? Path.GetFullPath(Path.Combine(ClientFolder, relativePath)) : null;
    }

    private void ValidateRoleFiles(IReadOnlyDictionary<string, string> files, string field)
    {
        foreach ((string role, string relativePath) in files)
        {
            if (!RequiredRoles.Contains(role))
            {
                throw new ClientConfigException($"Client config field '{field}' names the role '{role}', which the engine does not run.");
            }

            string full = Path.GetFullPath(Path.Combine(ClientFolder, relativePath));
            string root = Path.GetFullPath(RootFolder + Path.DirectorySeparatorChar);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                throw new ClientConfigException($"Client config field '{field}.{role}' names '{relativePath}', which lies outside the root folder {RootFolder}.");
            }

            if (!File.Exists(full))
            {
                throw new ClientConfigException($"Client config field '{field}.{role}' names a file that does not exist: {full}");
            }
        }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$")]
    private static partial Regex PanelNamePattern();

    private static void RequireScriptFile(string path, string name)
    {
        if (!File.Exists(path))
        {
            throw new ClientConfigException($"Client script '{name}' is missing: {path}");
        }
    }
}
