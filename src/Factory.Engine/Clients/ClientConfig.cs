using System.Text.Json;
using System.Text.Json.Nodes;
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

/// <summary>A job action offered for one surface, started and stopped by client scripts.</summary>
public sealed record JobActionConfig(string Surface, string Name, string Label, string StartScript, string StopScript);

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

    private const string ScriptTimeLimitField = "scriptTimeLimitMinutes";
    private const string DenyRulesField = "denyRules";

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
    private static readonly string[] RequiredActionFields = ["surface", "name", "label", "startScript", "stopScript"];
    private static readonly string[] RiskFields = ["low", "medium", "high"];

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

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

    /// <summary>Target branch per repo.</summary>
    public IReadOnlyDictionary<string, string> RepoTargets { get; init; } = new Dictionary<string, string>();

    public DisplayNames DisplayNames { get; init; } = new(string.Empty, string.Empty);

    public IReadOnlyList<PanelConfig> Panels { get; init; } = [];

    public IReadOnlyList<JobActionConfig> JobActions { get; init; } = [];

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

        config = config with { ClientFolder = folder, RootFolder = rootFolder };
        config.ValidateScripts();
        config.ValidatePanels();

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

        ValidateItems(root, "panels", RequiredPanelFields);
        ValidateItems(root, "jobActions", RequiredActionFields);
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

        foreach ((string role, JsonNode? rules) in (root["allowLists"] as JsonObject) ?? [])
        {
            foreach (JsonNode? rule in (rules as JsonArray) ?? [])
            {
                string text = rule?.ToString() ?? string.Empty;
                string? problem = AllowListGuard.FindProblem(text);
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

        foreach (JsonNode? rule in rules)
        {
            string text = rule?.ToString() ?? string.Empty;
            string? problem = AllowListGuard.FindDenyProblem(text);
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
