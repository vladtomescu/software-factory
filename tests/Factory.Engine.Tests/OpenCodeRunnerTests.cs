using System.Text.Json.Nodes;
using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

public sealed class OpenCodeRunnerTests
{
    private const string ClientRoot = "C:/sf/client";
    private const string JobFolder = "C:/sf/client/jobs/7";
    private const string Worktree = "C:/sf/client/jobs/7/worktree";

    private static AgentRunRequest CreateRequest(string[] allowList, string[]? denyRules = null, string model = "opencode/big-pickle", string? settingsFile = null)
    {
        return new AgentRunRequest
        {
            ClientRoot = ClientRoot,
            WorktreeFolder = Worktree,
            JobFolder = JobFolder,
            CommonPrompt = "Common prompt.",
            Model = model,
            AllowList = allowList,
            DenyRules = denyRules ?? [],
            SettingsFile = settingsFile,
            TimeLimit = TimeSpan.FromMinutes(1),
        };
    }

    private static List<string> Rules(AgentRunRequest request)
    {
        return [.. OpenCodeRunner.BuildPermissions(request).Select(rule => $"{rule!["effect"]} {rule["action"]} {rule["resource"]}")];
    }

    [Fact]
    public void BuildArguments_UsesTheMeasuredStartLineWithoutAuto()
    {
        IReadOnlyList<string> arguments = OpenCodeRunner.BuildArguments(CreateRequest(["Read"]));

        Assert.Equal(["run", "--standalone", "--format", "json", "-m", "opencode/big-pickle", "--agent", OpenCodeRunner.AgentName], arguments.Take(8));
        Assert.StartsWith("Do the work your role prompt describes.", arguments[8], StringComparison.Ordinal);
        Assert.DoesNotContain("--auto", arguments);
        Assert.Equal(9, arguments.Count);
    }

    [Fact]
    public void BuildArguments_ModelWithoutProvider_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => OpenCodeRunner.BuildArguments(CreateRequest(["Read"], model: "sonnet")));
    }

    [Fact]
    public void BuildArguments_SettingsFile_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => OpenCodeRunner.BuildArguments(CreateRequest(["Read"], settingsFile: "C:/sf/client/settings.json")));
    }

    [Fact]
    public void BuildPermissions_StartsWithDenyOfEverything()
    {
        Assert.Equal("deny * *", Rules(CreateRequest(["Read"]))[0]);
    }

    [Fact]
    public void BuildPermissions_TranslatesTheBuilderRules()
    {
        List<string> rules = Rules(CreateRequest(["Read", "Write({worktree}/**)", "Edit({worktree}/**)", "Write({jobFolder}/build.md)", "Bash({worktree}/tests/check.sh)"]));

        Assert.Equal(
        [
            "deny * *",
            "allow read *",
            "allow glob *",
            "allow grep *",
            "allow external_directory *",
            "allow edit **",
            "allow external_directory C:/sf/client/jobs/7/*",
            "allow edit C:/sf/client/jobs/7/build.md",
            "allow shell C:/sf/client/jobs/7/worktree/tests/check.sh",
        ], rules);
    }

    [Fact]
    public void BuildPermissions_WildcardFolderAndRelativePath_GetTheirExternalFolder()
    {
        List<string> rules = Rules(CreateRequest(["Write({jobFolder}/round-*/verify.md)", "Write(knowledge/**)"]));

        Assert.Contains("allow external_directory C:/sf/client/jobs/7/*", rules);
        Assert.Contains("allow edit C:/sf/client/jobs/7/round-*/verify.md", rules);
        Assert.Contains("allow external_directory C:/sf/client/knowledge/*", rules);
        Assert.Contains("allow edit C:/sf/client/knowledge/**", rules);
    }

    [Theory]
    [InlineData("Bash(git -C {worktree} show:*)", "allow shell git -C C:/sf/client/jobs/7/worktree show*")]
    [InlineData("Bash(git status)", "allow shell git status")]
    [InlineData("Bash(git status:*)", "allow shell git status*")]
    [InlineData("Bash(git status*)", "allow shell git status*")]
    [InlineData("mcp__tracker__get_issue", "allow tracker_get_issue *")]
    [InlineData("mcp__tracker", "allow tracker_* *")]
    [InlineData("WebFetch", "allow webfetch *")]
    public void BuildPermissions_TranslatesOtherRules(string rule, string expected)
    {
        Assert.Equal(expected, Rules(CreateRequest([rule]))[1]);
    }

    [Theory]
    [InlineData("PowerShell(dotnet test)")]
    [InlineData("TodoWrite")]
    [InlineData("WebFetch(domain:example.com)")]
    [InlineData("Write(~/notes/**)")]
    public void BuildPermissions_RuleOpenCodeCannotEnforce_IsRefused(string rule)
    {
        Assert.Throws<ArgumentException>(() => OpenCodeRunner.BuildPermissions(CreateRequest(["Read", rule])));
    }

    [Fact]
    public void BuildPermissions_DenyRulesComeLast()
    {
        List<string> rules = Rules(CreateRequest(["Read", "Bash(git push:*)"], ["Bash(git push --force)", "Edit(C:/sf/client/jobs/7/worktree/secrets/**)", "WebSearch"]));

        Assert.Equal(["deny shell git push --force", "deny edit secrets/**", "deny websearch *"], rules[^3..]);
    }

    [Fact]
    public void BuildPermissions_DenyRuleOpenCodeCannotEnforce_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => OpenCodeRunner.BuildPermissions(CreateRequest(["Read"], ["Frobnicate"])));
    }

    [Fact]
    public void BuildConfig_DefinesThePrimaryAgentWithRoleTextAndPermissions()
    {
        JsonArray permissions = OpenCodeRunner.BuildPermissions(CreateRequest(["Read"]));
        JsonObject config = JsonNode.Parse(OpenCodeRunner.BuildConfig("Role text.", permissions))!.AsObject();

        JsonNode agent = config["agents"]![OpenCodeRunner.AgentName]!;
        Assert.Equal("primary", agent["mode"]!.GetValue<string>());
        Assert.Equal("Role text.", agent["system"]!.GetValue<string>());
        Assert.Equal(5, agent["permissions"]!.AsArray().Count);
        Assert.Null(config["mcp"]);
    }

    [Fact]
    public void TranslateMcpServers_MapsLocalAndRemoteServers()
    {
        string claudeFile = """
            {"mcpServers": {
              "tracker": {"command": "node", "args": ["server.js", "--port", "1"], "env": {"A": "1"}},
              "docs": {"type": "http", "url": "https://docs.invalid/mcp", "headers": {"X": "y"}}
            }}
            """;

        JsonObject servers = OpenCodeRunner.TranslateMcpServers(claudeFile, "mcp.json");

        Assert.Equal("""{"type":"local","command":["node","server.js","--port","1"],"environment":{"A":"1"}}""", servers["tracker"]!.ToJsonString());
        Assert.Equal("""{"type":"remote","url":"https://docs.invalid/mcp","headers":{"X":"y"}}""", servers["docs"]!.ToJsonString());
    }

    [Fact]
    public void TranslateMcpServers_UnknownSetting_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => OpenCodeRunner.TranslateMcpServers("""{"mcpServers": {"x": {"command": "node", "alwaysAllow": ["a"]}}}""", "mcp.json"));
    }

    [Theory]
    [InlineData("OPENROUTER_API_KEY", true)]
    [InlineData("ANTHROPIC_BASE_URL", true)]
    [InlineData("OPENAI_ORG_ID", true)]
    [InlineData("GROQ_API_KEY", true)]
    [InlineData("AWS_SECRET_ACCESS_KEY", true)]
    [InlineData("OPENCODE_CONFIG_CONTENT", true)]
    [InlineData("OPENCODE_PERMISSION", true)]
    [InlineData("PATH", false)]
    [InlineData("USERPROFILE", false)]
    public void RunRulesIsRemovedVariable_RemovesKeysAndConfigOverrides(string name, bool removed)
    {
        Assert.Equal(removed, RunRules.IsRemovedVariable(name));
    }
}
