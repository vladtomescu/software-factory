using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Engine.Clients;
using Factory.Engine.Jobs;
using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

public sealed class ClientScriptsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-client-" + Guid.NewGuid().ToString("N"));
    private readonly string _clientFolder;
    private readonly string _jobFolder;

    public ClientScriptsTests()
    {
        _clientFolder = Path.Combine(_root, "client");
        _jobFolder = Path.Combine(_root, "job");
        CopyFolder(Path.Combine(AppContext.BaseDirectory, "Fixtures", "client"), _clientFolder);
        Directory.CreateDirectory(_jobFolder);
    }

    public void Dispose()
    {
        foreach (string pidFile in Directory.GetFiles(_jobFolder, "*.pid"))
        {
            TestProcesses.Stop(pidFile);
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static void CopyFolder(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        }

        foreach (string folder in Directory.GetDirectories(source))
        {
            CopyFolder(folder, Path.Combine(target, Path.GetFileName(folder)));
        }
    }

    private ClientScripts LoadScripts()
    {
        return new ClientScripts(ClientConfig.Load(_clientFolder));
    }

    private void SetExitCode(int code)
    {
        File.WriteAllText(Path.Combine(_jobFolder, "exit.txt"), code.ToString());
    }

    private void EditConfig(Action<JsonObject> edit)
    {
        string file = Path.Combine(_clientFolder, ClientConfig.ConfigFileName);
        JsonObject root = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        edit(root);
        File.WriteAllText(file, root.ToJsonString());
    }

    [Fact]
    public void Load_ValidFolder_ReadsEveryField()
    {
        ClientConfig config = ClientConfig.Load(_clientFolder);

        Assert.Equal(_clientFolder, config.RootFolder, ignoreCase: true);
        Assert.Equal(5100, config.Port);
        Assert.Equal(1, config.Concurrency);
        Assert.Equal(3, config.Rounds);
        Assert.Equal(30, config.TimeLimits["builder"]);
        Assert.Equal(new RoleModel("sonnet", "sonnet", "sonnet"), config.Models["verifier"]);
        Assert.Equal(["Read", "Write({jobFolder}/spec.md)"], config.AllowLists["spec-writer"]);
        Assert.Equal(["secrets/", ".git/"], config.ProtectedPaths);
        Assert.Equal("main", config.RepoTargets["app"]);
        Assert.Equal(new DisplayNames("ticket", "change"), config.DisplayNames);
        Assert.Equal(new PanelConfig("brief", "Brief", "panels/collect.ps1", "prompts/brief.md", "out/brief-{date}.md"), Assert.Single(config.Panels));
        Assert.Equal(new JobActionConfig("sandbox", "Open sandbox", "actions/start.ps1", "actions/stop.ps1"), Assert.Single(config.JobActions));
    }

    [Fact]
    public void Load_ActionWithProjects_OffersItOnlyForThoseProjects()
    {
        EditConfig(root => root["jobActions"]![0]!.AsObject()["projects"] = new JsonArray("team/web-app"));

        JobActionConfig action = Assert.Single(ClientConfig.Load(_clientFolder).JobActions);

        Assert.Equal(["team/web-app"], action.Projects);
        Assert.True(action.IsOfferedFor("team/web-app#3"));
        Assert.True(action.IsOfferedFor("Team/Web-App#3"));
        Assert.False(action.IsOfferedFor("team/web-app.ui#3"));
        Assert.False(action.IsOfferedFor("team/web-app"));
        Assert.False(action.IsOfferedFor("web-app#3"));
    }

    [Fact]
    public void Load_ActionWithoutProjects_IsOfferedForEveryJob()
    {
        JobActionConfig action = Assert.Single(ClientConfig.Load(_clientFolder).JobActions);

        Assert.True(action.IsOfferedFor("team/web-app#3"));
        Assert.True(action.IsOfferedFor("job-1"));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"team/web-app\"")]
    [InlineData("[\" \"]")]
    public void Load_ActionProjectsNotAListOfPaths_NamesTheField(string projects)
    {
        EditConfig(root => root["jobActions"]![0]!.AsObject()["projects"] = JsonNode.Parse(projects));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'jobActions[0].projects'", ex.Message);
    }

    [Fact]
    public void Load_NoPanelsOrActions_StillLoads()
    {
        EditConfig(root =>
        {
            root.Remove("panels");
            root.Remove("jobActions");
        });

        ClientConfig config = ClientConfig.Load(_clientFolder);

        Assert.Empty(config.Panels);
        Assert.Empty(config.JobActions);
    }

    [Fact]
    public void Load_NoSecurityPaths_DefaultsToEmpty()
    {
        Assert.Empty(ClientConfig.Load(_clientFolder).SecurityPaths);
    }

    [Fact]
    public void Load_SecurityPaths_ReadsThePatterns()
    {
        EditConfig(root => root["securityPaths"] = new JsonArray("db/", "*.sql"));

        Assert.Equal(["db/", "*.sql"], ClientConfig.Load(_clientFolder).SecurityPaths);
    }

    [Theory]
    [InlineData("\"db/\"")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[1]")]
    [InlineData("[null]")]
    public void Load_SecurityPathsNotAListOfText_NamesTheField(string value)
    {
        EditConfig(root => root["securityPaths"] = JsonNode.Parse(value));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'securityPaths'", ex.Message);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void Load_BaselineGate_ReadsTheFlagAndDefaultsToFalse(string? value, bool expected)
    {
        if (value is not null)
        {
            EditConfig(root => root["baselineGate"] = JsonNode.Parse(value));
        }

        Assert.Equal(expected, ClientConfig.Load(_clientFolder).BaselineGate);
    }

    [Theory]
    [InlineData("\"true\"")]
    [InlineData("1")]
    [InlineData("null")]
    [InlineData("{}")]
    public void Load_BaselineGateNotABoolean_NamesTheField(string value)
    {
        EditConfig(root => root["baselineGate"] = JsonNode.Parse(value));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'baselineGate'", ex.Message);
    }

    [Theory]
    [InlineData(null, new JobRisk[] { })]
    [InlineData("[]", new JobRisk[] { })]
    [InlineData("[\"high\"]", new[] { JobRisk.High })]
    [InlineData("[\"low\",\"medium\",\"high\"]", new[] { JobRisk.Low, JobRisk.Medium, JobRisk.High })]
    public void Load_SpecApproval_ReadsTheRisksAndDefaultsToEmpty(string? value, JobRisk[] expected)
    {
        if (value is not null)
        {
            EditConfig(root => root["specApproval"] = JsonNode.Parse(value));
        }

        Assert.Equal(expected, ClientConfig.Load(_clientFolder).SpecApproval);
    }

    [Theory]
    [InlineData("\"high\"")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[\"severe\"]")]
    [InlineData("[\"High\"]")]
    [InlineData("[2]")]
    [InlineData("[null]")]
    public void Load_SpecApprovalNotAListOfRisks_NamesTheField(string value)
    {
        EditConfig(root => root["specApproval"] = JsonNode.Parse(value));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'specApproval'", ex.Message);
    }

    [Fact]
    public void Load_RoleRunFiles_ResolvesThemInTheClientFolder()
    {
        File.WriteAllText(Path.Combine(_clientFolder, "verifier.mcp.json"), "{}");
        File.WriteAllText(Path.Combine(_clientFolder, "verifier.settings.json"), "{}");
        EditConfig(root =>
        {
            root["mcpConfigs"] = new JsonObject { ["verifier"] = "verifier.mcp.json" };
            root["settingsFiles"] = new JsonObject { ["verifier"] = "verifier.settings.json" };
        });

        ClientConfig config = ClientConfig.Load(_clientFolder);

        Assert.Equal(Path.Combine(_clientFolder, "verifier.mcp.json"), config.ResolveRoleFile(config.McpConfigs, "verifier"), ignoreCase: true);
        Assert.Equal(Path.Combine(_clientFolder, "verifier.settings.json"), config.ResolveRoleFile(config.SettingsFiles, "verifier"), ignoreCase: true);
        Assert.Null(config.ResolveRoleFile(config.McpConfigs, "builder"));
    }

    [Fact]
    public void Load_RoleRunFileMissing_NamesTheField()
    {
        EditConfig(root => root["mcpConfigs"] = new JsonObject { ["verifier"] = "missing.mcp.json" });

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'mcpConfigs.verifier'", ex.Message);
    }

    [Fact]
    public void Load_RoleRunFileForUnknownRole_NamesTheRole()
    {
        File.WriteAllText(Path.Combine(_clientFolder, "x.json"), "{}");
        EditConfig(root => root["settingsFiles"] = new JsonObject { ["tester"] = "x.json" });

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'tester'", ex.Message);
    }

    [Fact]
    public void Load_RoleRunFileOutsideTheRoot_Refuses()
    {
        File.WriteAllText(Path.Combine(_root, "outside.json"), "{}");
        EditConfig(root => root["mcpConfigs"] = new JsonObject { ["verifier"] = "../outside.json" });

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("outside the root folder", ex.Message);
    }

    [Theory]
    [InlineData("rootFolder")]
    [InlineData("port")]
    [InlineData("concurrency")]
    [InlineData("rounds")]
    [InlineData("timeLimits")]
    [InlineData("models")]
    [InlineData("allowLists")]
    [InlineData("protectedPaths")]
    [InlineData("repoTargets")]
    [InlineData("displayNames")]
    public void Load_MissingTopLevelField_StopsAndNamesTheField(string field)
    {
        EditConfig(root => root.Remove(field));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains($"'{field}", ex.Message);
    }

    [Fact]
    public void Load_MissingChangeDisplayName_NamesTheNestedField()
    {
        EditConfig(root => root["displayNames"]!.AsObject().Remove("change"));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'displayNames.change'", ex.Message);
    }

    [Fact]
    public void Load_PanelWithoutPrompt_NamesTheIndexedField()
    {
        EditConfig(root => root["panels"]![0]!.AsObject().Remove("prompt"));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'panels[0].prompt'", ex.Message);
    }

    [Fact]
    public void Load_ActionWithoutStopScript_NamesTheIndexedField()
    {
        EditConfig(root => root["jobActions"]![0]!.AsObject().Remove("stopScript"));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'jobActions[0].stopScript'", ex.Message);
    }

    [Fact]
    public void Load_NonPositiveRounds_NamesTheField()
    {
        EditConfig(root => root["rounds"] = 0);

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'rounds'", ex.Message);
    }

    [Fact]
    public void Load_RequiredScriptMissing_NamesTheScript()
    {
        File.Delete(Path.Combine(_clientFolder, "scripts", "cleanup.ps1"));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("scripts/cleanup.ps1", ex.Message);
    }

    [Fact]
    public void Load_BoardTitleAndMergeScript_ReadsBoth()
    {
        ClientConfig config = ClientConfig.Load(_clientFolder);

        Assert.Equal("Test board", config.BoardTitle);
        Assert.Equal("actions/merge.ps1", config.MergeScript);
    }

    [Fact]
    public void Load_NoBoardTitleOrMergeScript_KeepsTheNeutralTitleAndOffersNoMerge()
    {
        EditConfig(root =>
        {
            root.Remove("boardTitle");
            root.Remove("mergeScript");
        });

        ClientConfig config = ClientConfig.Load(_clientFolder);

        Assert.Equal(ClientConfig.DefaultBoardTitle, config.BoardTitle);
        Assert.Null(config.MergeScript);
    }

    [Fact]
    public void Load_ProjectNames_ReadsTheMap()
    {
        ClientConfig config = ClientConfig.Load(_clientFolder);

        Assert.Equal("Web app", config.ProjectNames["team/web-app"]);
    }

    [Fact]
    public void Load_NoProjectNames_KeepsAnEmptyMap()
    {
        EditConfig(root => root.Remove("projectNames"));

        ClientConfig config = ClientConfig.Load(_clientFolder);

        Assert.Empty(config.ProjectNames);
        Assert.Equal(new TicketProject("web-app", "3"), config.DescribeTicket("team/web-app#3"));
    }

    [Fact]
    public void Load_ProjectNamesNotAnObject_NamesTheField()
    {
        EditConfig(root => root["projectNames"] = new JsonArray("team/web-app"));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'projectNames'", ex.Message);
    }

    [Fact]
    public void Load_ProjectNamedTwiceInOtherCase_NamesTheProject()
    {
        EditConfig(root => root["projectNames"] = new JsonObject { ["team/web-app"] = "Web app", ["Team/Web-App"] = "Web app" });

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'Team/Web-App' twice", ex.Message);
    }

    [Fact]
    public void Load_BlankProjectName_NamesTheProject()
    {
        EditConfig(root => root["projectNames"] = new JsonObject { ["team/web-app"] = " " });

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'projectNames.team/web-app'", ex.Message);
    }

    [Theory]
    [InlineData("team/web-app#3", "Web app", "3")]
    [InlineData("Team/Web-App#3", "Web app", "3")]
    [InlineData("team/sub/other-repo#12", "other-repo", "12")]
    [InlineData("repo#5", "repo", "5")]
    [InlineData("team/a#b#9", "a#b", "9")]
    [InlineData("ticket-7", null, "ticket-7")]
    [InlineData("#4", null, "#4")]
    [InlineData("team/web-app#", null, "team/web-app#")]
    public void DescribeTicket_TicketId_SplitsAtTheLastHashAndNamesTheProject(string ticketId, string? project, string number)
    {
        ClientConfig config = ClientConfig.Load(_clientFolder);

        Assert.Equal(new TicketProject(project, number), config.DescribeTicket(ticketId));
    }

    [Theory]
    [InlineData("boardTitle")]
    [InlineData("mergeScript")]
    public void Load_BlankOptionalText_NamesTheField(string field)
    {
        EditConfig(root => root[field] = " ");

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains($"'{field}'", ex.Message);
    }

    [Fact]
    public void Load_MergeScriptMissing_NamesTheScript()
    {
        File.Delete(Path.Combine(_clientFolder, "actions", "merge.ps1"));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("actions/merge.ps1", ex.Message);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task MergeAsync_ConfiguredScript_RunsItForTheJob()
    {
        ScriptResult result = await LoadScripts().MergeAsync(_jobFolder);

        Assert.Equal(ScriptOutcome.Success, result.Outcome);
        Assert.Equal("merge", result.Json!.Value.GetProperty("script").GetString());
        Assert.True(File.Exists(Path.Combine(_jobFolder, "merged.txt")));
    }

    [Fact]
    public void Load_ReleaseScript_ReadsItWithTheDefaultInterval()
    {
        ClientConfig config = ClientConfig.Load(_clientFolder);

        Assert.Equal("actions/release-state.ps1", config.ReleaseScript);
        Assert.Equal(ClientConfig.DefaultReleasePollMinutes, config.ReleasePollMinutes);
    }

    [Fact]
    public void Load_NoReleaseScript_HasNone()
    {
        EditConfig(root => root.Remove("releaseScript"));

        Assert.Null(ClientConfig.Load(_clientFolder).ReleaseScript);
    }

    [Fact]
    public void Load_ReleaseScriptMissing_NamesTheScript()
    {
        File.Delete(Path.Combine(_clientFolder, "actions", "release-state.ps1"));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("actions/release-state.ps1", ex.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Load_ReleasePollNotAboveZero_NamesTheField(double minutes)
    {
        EditConfig(root => root["releasePollMinutes"] = minutes);

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'releasePollMinutes'", ex.Message);
    }

    [Fact]
    public void Load_ReleasePoll_ReadsTheMinutes()
    {
        EditConfig(root => root["releasePollMinutes"] = 15);

        Assert.Equal(15, ClientConfig.Load(_clientFolder).ReleasePollMinutes);
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleaseStateAsync_ConfiguredScript_PrintsTheReleaseOfTheJob(bool released)
    {
        if (released)
        {
            File.WriteAllText(Path.Combine(_jobFolder, "released.txt"), "yes");
        }

        ScriptResult result = await LoadScripts().ReleaseStateAsync(_jobFolder);

        Assert.Equal(ScriptOutcome.Success, result.Outcome);
        Assert.Equal(released, result.Json!.Value.GetProperty("released").GetBoolean());
    }

    [Fact]
    public async Task ReleaseStateAsync_NoReleaseScript_Throws()
    {
        EditConfig(root => root.Remove("releaseScript"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => LoadScripts().ReleaseStateAsync(_jobFolder));
    }

    [Fact]
    public void Load_PanelScriptOutsideRootFolder_Throws()
    {
        EditConfig(root => root["panels"]![0]!["collectScript"] = "../outside.ps1");

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("outside the root folder", ex.Message);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Load_PanelScriptElsewhereInRootFolder_RunsIt()
    {
        string shared = Path.Combine(_root, "shared");
        Directory.CreateDirectory(shared);
        WriteScript(Path.Combine(shared, "collect.ps1"), "@{ items = 9 } | ConvertTo-Json -Compress");
        EditConfig(root =>
        {
            root["rootFolder"] = "..";
            root["panels"]![0]!["collectScript"] = "../shared/collect.ps1";
        });

        ClientConfig config = ClientConfig.Load(_clientFolder);
        ScriptResult result = await new ClientScripts(config).CollectPanelAsync(config.Panels[0]);

        Assert.Equal(_root, config.RootFolder, ignoreCase: true);
        Assert.Equal(9, result.Json!.Value.GetProperty("items").GetInt32());
    }

    [Fact]
    public void Load_AbsoluteRootFolder_IsKept()
    {
        EditConfig(root => root["rootFolder"] = _root);

        Assert.Equal(_root, ClientConfig.Load(_clientFolder).RootFolder, ignoreCase: true);
    }

    [Fact]
    public void Load_RootFolderDoesNotExist_NamesTheField()
    {
        EditConfig(root => root["rootFolder"] = "no-such-folder");

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'rootFolder'", ex.Message);
    }

    [Fact]
    public void Load_RoleModels_HoldEveryRiskRoute()
    {
        ClientConfig config = ClientConfig.Load(_clientFolder);

        Assert.Equal("opus", config.Models["spec-writer"].For(JobRisk.Low));
        Assert.Equal("sonnet", config.Models["verifier"].For(JobRisk.High));
        Assert.Equal("sonnet", config.Models["builder"].For(JobRisk.Low));
        Assert.Equal("sonnet", config.Models["builder"].For(JobRisk.Medium));
        Assert.Equal("opus", config.Models["builder"].For(JobRisk.High));
        Assert.Equal("sonnet", config.Models["reviewer-code"].For(JobRisk.Low));
        Assert.Equal("opus", config.Models["reviewer-code"].For(JobRisk.Medium));
        Assert.Equal("opus", config.Models["reviewer-code"].For(JobRisk.High));
        Assert.Equal("opus", config.Models["reviewer-security"].For(JobRisk.Low));
    }

    [Fact]
    public void Load_RoleModelMissesARisk_NamesRoleAndRisk()
    {
        EditConfig(root => root["models"]!["builder"]!.AsObject().Remove("high"));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'models.builder.high'", ex.Message);
    }

    public static TheoryData<string> Roles()
    {
        TheoryData<string> roles = [];
        foreach (string role in ClientConfig.RequiredRoles)
        {
            roles.Add(role);
        }

        return roles;
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public void Load_RoleMissesTimeLimit_NamesTheRole(string role)
    {
        EditConfig(root => root["timeLimits"]!.AsObject().Remove(role));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains($"'{role}'", ex.Message);
        Assert.Contains("timeLimits", ex.Message);
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public void Load_RoleTimeLimitNotAboveZero_NamesTheRole(string role)
    {
        EditConfig(root => root["timeLimits"]![role] = 0);

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains($"'{role}'", ex.Message);
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public void Load_RoleMissesModel_NamesTheRole(string role)
    {
        EditConfig(root => root["models"]!.AsObject().Remove(role));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains($"'{role}'", ex.Message);
        Assert.Contains("models", ex.Message);
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public void Load_RoleMissesAllowList_NamesTheRole(string role)
    {
        EditConfig(root => root["allowLists"]!.AsObject().Remove(role));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains($"'{role}'", ex.Message);
        Assert.Contains("allowLists", ex.Message);
    }

    [Theory]
    [InlineData("timeLimits")]
    [InlineData("models")]
    [InlineData("allowLists")]
    public void Load_EmptyRoleMap_NamesARole(string field)
    {
        EditConfig(root => root[field] = new JsonObject());

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains($"'{ClientConfig.RequiredRoles[0]}'", ex.Message);
    }

    [Fact]
    public void Load_EmptyAllowList_NamesTheRole()
    {
        EditConfig(root => root["allowLists"]!["builder"] = new JsonArray());

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'builder'", ex.Message);
    }

    [Theory]
    [MemberData(nameof(RefusedAllowRules.All), MemberType = typeof(RefusedAllowRules))]
    public void Load_RefusedAllowRule_StopsAndNamesRoleAndRule(string rule)
    {
        EditConfig(root => root["allowLists"]!["verifier"]!.AsArray().Add(rule));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'verifier'", ex.Message);
        Assert.Contains($"'{rule}'", ex.Message);
    }

    [Theory]
    [MemberData(nameof(RefusedAllowRules.Accepted), MemberType = typeof(RefusedAllowRules))]
    public void Load_AcceptedAllowRule_Loads(string rule)
    {
        EditConfig(root => root["allowLists"]!["verifier"]!.AsArray().Add(rule));

        Assert.Contains(rule, ClientConfig.Load(_clientFolder).AllowLists["verifier"]);
    }

    [Fact]
    public void Load_NoDenyRules_GivesAnEmptyList()
    {
        EditConfig(root => root.Remove("denyRules"));

        Assert.Empty(ClientConfig.Load(_clientFolder).DenyRules);
    }

    [Fact]
    public void Load_DenyRules_KeepsThemInOrder()
    {
        EditConfig(root => root["denyRules"] = new JsonArray("Read(//x/secrets/**)", "Bash(*secrets*)"));

        Assert.Equal(["Read(//x/secrets/**)", "Bash(*secrets*)"], ClientConfig.Load(_clientFolder).DenyRules);
    }

    [Theory]
    [InlineData("\"Read(//x/secrets/**)\"")]
    [InlineData("null")]
    public void Load_DenyRulesNotAList_NamesTheField(string value)
    {
        EditConfig(root => root["denyRules"] = JsonNode.Parse(value));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'denyRules'", ex.Message);
    }

    [Theory]
    [MemberData(nameof(DenyRuleCases.Refused), MemberType = typeof(DenyRuleCases))]
    public void Load_RefusedDenyRule_StopsAndNamesTheRule(string rule)
    {
        EditConfig(root => root["denyRules"] = new JsonArray(rule));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'denyRules'", ex.Message);
        Assert.Contains($"'{rule}'", ex.Message);
    }

    [Theory]
    [MemberData(nameof(DenyRuleCases.Accepted), MemberType = typeof(DenyRuleCases))]
    public void Load_AcceptedDenyRule_Loads(string rule)
    {
        EditConfig(root => root["denyRules"] = new JsonArray(rule));

        Assert.Equal([rule], ClientConfig.Load(_clientFolder).DenyRules);
    }

    [Fact]
    public void Load_NoRunnerStepUpOrPrices_TakesClaudeSonnetToOpusAndNoPrices()
    {
        ClientConfig config = ClientConfig.Load(_clientFolder);

        Assert.Equal("claude", config.Runner);
        Assert.Equal(new BuilderStepUp("sonnet", "opus"), config.StepUp);
        Assert.Empty(config.Prices);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("opencode")]
    [InlineData("antigravity")]
    public void Load_KnownRunner_ReadsIt(string runner)
    {
        EditConfig(root => root["runner"] = runner);

        Assert.Equal(runner, ClientConfig.Load(_clientFolder).Runner);
    }

    [Theory]
    [InlineData("\"gemini\"")]
    [InlineData("\"Claude\"")]
    [InlineData("\"\"")]
    [InlineData("3")]
    public void Load_UnknownRunner_NamesTheField(string value)
    {
        EditConfig(root => root["runner"] = JsonNode.Parse(value));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'runner'", ex.Message);
    }

    public static TheoryData<string, string, string> RunnerDenyRules => new()
    {
        { ClaudeRunner.RunnerName, "Write(secrets/**)", "Use Edit(path)" },
        { CodexRunner.RunnerName, "Write(secrets/**)", "Codex's sandbox" },
        { OpenCodeRunner.RunnerName, "PowerShell(Get-Date)", "OpenCode has one shell tool" },
        { AntigravityRunner.RunnerName, "Read(src/*.cs)", "trailing '/**'" },
    };

    [Theory]
    [MemberData(nameof(RunnerDenyRules))]
    public void Load_DenyRuleThatOnlyOneRunnerRefuses_IsRefusedForThatRunner(string runner, string rule, string expectedMessage)
    {
        EditConfig(root =>
        {
            root["runner"] = runner;
            root["denyRules"] = new JsonArray(rule);
        });

        ClientConfigException exception = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));
        Assert.Contains(expectedMessage, exception.Message);
    }

    [Theory]
    [InlineData("Read({worktree}/src/*.cs)", "file name")]
    [InlineData("Grep", "'Grep'")]
    public void Load_AllowRuleThatAntigravityRefuses_IsRefusedForAntigravity(string rule, string expectedMessage)
    {
        EditConfig(root =>
        {
            root["runner"] = AntigravityRunner.RunnerName;
            ((JsonArray)root["allowLists"]!["builder"]!).Add(rule);
        });

        ClientConfigException exception = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));
        Assert.Contains($"'{rule}'", exception.Message);
        Assert.Contains(expectedMessage, exception.Message);
    }

    [Fact]
    public void RunnerDenyRules_EveryRunnerWithFindDenyProblem_HasARow()
    {
        string[] runnersWithCheck = typeof(ClientConfig).Assembly.GetTypes()
            .Where(type => type.GetMethod("FindDenyProblem", [typeof(string)]) is { IsPublic: true, IsStatic: true } && type.GetField("RunnerName") is not null)
            .Select(type => (string)type.GetField("RunnerName")!.GetRawConstantValue()!)
            .ToArray();
        string[] rowRunners = RunnerDenyRules.Select(row => (string)row[0]).ToArray();

        Assert.Equal(runnersWithCheck.Order(), rowRunners.Order());
    }

    [Fact]
    public void Load_StepUp_ReadsBothModels()
    {
        EditConfig(root => root["stepUp"] = new JsonObject { ["from"] = "gpt-small", ["to"] = "gpt-large" });

        Assert.Equal(new BuilderStepUp("gpt-small", "gpt-large"), ClientConfig.Load(_clientFolder).StepUp);
    }

    [Theory]
    [InlineData("{\"from\":\"sonnet\"}", "'stepUp.to'")]
    [InlineData("{\"from\":\" \",\"to\":\"opus\"}", "'stepUp.from'")]
    [InlineData("\"opus\"", "'stepUp'")]
    public void Load_IncompleteStepUp_NamesTheField(string value, string namedField)
    {
        EditConfig(root => root["stepUp"] = JsonNode.Parse(value));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains(namedField, ex.Message);
    }

    [Fact]
    public void Load_Prices_ReadsEachModel()
    {
        EditConfig(root => root["prices"] = JsonNode.Parse("{\"gpt-small\":{\"input\":1.25,\"cachedInput\":0.125,\"output\":10}}"));

        Assert.Equal(new ModelPrice(1.25m, 0.125m, 10m), ClientConfig.Load(_clientFolder).Prices["gpt-small"]);
    }

    [Theory]
    [InlineData("{\"gpt-small\":{\"input\":1,\"output\":2}}", "'prices.gpt-small.cachedInput'")]
    [InlineData("{\"gpt-small\":{\"input\":-1,\"cachedInput\":0,\"output\":2}}", "'prices.gpt-small.input'")]
    [InlineData("{\"gpt-small\":{\"input\":\"1\",\"cachedInput\":0,\"output\":2}}", "'prices.gpt-small.input'")]
    [InlineData("{\"gpt-small\":3}", "'prices.gpt-small.input'")]
    [InlineData("[]", "'prices'")]
    public void Load_InvalidPrice_NamesTheField(string value, string namedField)
    {
        EditConfig(root => root["prices"] = JsonNode.Parse(value));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains(namedField, ex.Message);
    }

    [Fact]
    public void Load_NoConfigFile_Throws()
    {
        File.Delete(Path.Combine(_clientFolder, ClientConfig.ConfigFileName));

        Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData(0, ScriptOutcome.Success)]
    [InlineData(1, ScriptOutcome.Failure)]
    [InlineData(2, ScriptOutcome.EnvironmentFailure)]
    public async Task ChecksAsync_ExitCode_MapsToOutcomeAndKeepsJsonAndStderr(int exitCode, ScriptOutcome expected)
    {
        SetExitCode(exitCode);

        ScriptResult result = await LoadScripts().ChecksAsync(_jobFolder);

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(expected, result.Outcome);
        Assert.Equal("checks", result.Json!.Value.GetProperty("script").GetString());
        Assert.Equal(_jobFolder, result.Json.Value.GetProperty("jobFolder").GetString());
        Assert.Equal(exitCode == 0 ? string.Empty : $"checks exit {exitCode}", result.Stderr.Trim());
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData("prepare")]
    [InlineData("change-state")]
    [InlineData("cleanup")]
    public async Task JobScripts_ReceiveTheJobFolderAndMapExitCodes(string script)
    {
        SetExitCode(2);
        ClientScripts scripts = LoadScripts();

        ScriptResult result = script switch
        {
            "prepare" => await scripts.PrepareAsync(_jobFolder),
            "change-state" => await scripts.ChangeStateAsync(_jobFolder),
            _ => await scripts.CleanupAsync(_jobFolder),
        };

        Assert.Equal(ScriptOutcome.EnvironmentFailure, result.Outcome);
        Assert.Equal(script, result.Json!.Value.GetProperty("script").GetString());
        Assert.Equal(_jobFolder, result.Json.Value.GetProperty("jobFolder").GetString());
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData(DeliverStep.Sync, "Sync")]
    [InlineData(DeliverStep.Publish, "Publish")]
    [InlineData(DeliverStep.Take, "Take")]
    public async Task DeliverAsync_Step_PassesTheStepName(DeliverStep step, string expected)
    {
        ScriptResult result = await LoadScripts().DeliverAsync(_jobFolder, step);

        Assert.Equal(ScriptOutcome.Success, result.Outcome);
        Assert.Equal(expected, result.Json!.Value.GetProperty("step").GetString());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TicketsAsync_NoUrl_ReturnsTheTicketArray()
    {
        ScriptResult result = await LoadScripts().TicketsAsync(null);

        JsonElement tickets = result.Json!.Value;
        Assert.Equal(ScriptOutcome.Success, result.Outcome);
        Assert.Equal(JsonValueKind.Array, tickets.ValueKind);
        Assert.Equal("First", tickets[0].GetProperty("title").GetString());
        Assert.True(tickets[0].GetProperty("blockersDone").GetBoolean());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TicketsAsync_Url_ReturnsThatTicket()
    {
        ScriptResult result = await LoadScripts().TicketsAsync("https://tracker.test/7");

        Assert.Equal("https://tracker.test/7", result.Json!.Value.GetProperty("url").GetString());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TicketsAsync_RefusedUrl_MapsToFailureWithStderr()
    {
        ScriptResult result = await LoadScripts().TicketsAsync("refused");

        Assert.Equal(ScriptOutcome.Failure, result.Outcome);
        Assert.Null(result.Json);
        Assert.Equal("ticket refused", result.Stderr.Trim());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task CollectPanelAsync_RunsTheConfiguredScript()
    {
        ClientConfig config = ClientConfig.Load(_clientFolder);

        ScriptResult result = await new ClientScripts(config).CollectPanelAsync(config.Panels[0]);

        Assert.Equal(ScriptOutcome.Success, result.Outcome);
        Assert.Equal(3, result.Json!.Value.GetProperty("items").GetInt32());
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData(true, "start")]
    [InlineData(false, "stop")]
    public async Task RunJobActionAsync_StartOrStop_RunsTheMatchingScript(bool start, string expected)
    {
        ClientConfig config = ClientConfig.Load(_clientFolder);

        ScriptResult result = await new ClientScripts(config).RunJobActionAsync(config.JobActions[0], start, _jobFolder);

        Assert.Equal(expected, result.Json!.Value.GetProperty("action").GetString());
        Assert.Equal(_jobFolder, result.Json.Value.GetProperty("jobFolder").GetString());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ChecksAsync_StdoutNotJson_KeepsTextAndReportsParseError()
    {
        File.WriteAllText(
            Path.Combine(_clientFolder, "scripts", "checks.ps1"),
            "#Requires -Version 7\nparam([string]$JobFolder)\nWrite-Output 'not json'\n");

        ScriptResult result = await LoadScripts().ChecksAsync(_jobFolder);

        Assert.Equal(ScriptOutcome.Success, result.Outcome);
        Assert.Null(result.Json);
        Assert.NotNull(result.JsonError);
        Assert.Equal("not json", result.Stdout.Trim());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ChecksAsync_AccentedTextThroughARealScript_ArrivesIntact()
    {
        WriteChecksScript("@{ text = 'café' } | ConvertTo-Json -Compress");

        ScriptResult result = await LoadScripts().ChecksAsync(_jobFolder).WaitAsync(TestProcesses.Bound);

        Assert.Null(result.JsonError);
        Assert.Equal("café", result.Json!.Value.GetProperty("text").GetString());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ChecksAsync_ScriptBreaksTheEncodingContract_JsonErrorNamesTheProblem()
    {
        // The byte 0xE9 is "é" in a single-byte code page and invalid in UTF-8.
        WriteChecksScript("$out = [Console]::OpenStandardOutput(); [byte[]] $bytes = 0x22, 0x63, 0x61, 0x66, 0xE9, 0x22; $out.Write($bytes, 0, $bytes.Length); $out.Flush()");

        ScriptResult result = await LoadScripts().ChecksAsync(_jobFolder).WaitAsync(TestProcesses.Bound);

        Assert.Equal(ScriptOutcome.Success, result.Outcome);
        Assert.Null(result.Json);
        Assert.Contains("UTF-8", result.JsonError);
    }

    [Fact]
    public async Task ChecksAsync_PwshMissing_ReturnsEnvironmentFailure()
    {
        ClientScripts scripts = new(ClientConfig.Load(_clientFolder), Path.Combine(_root, "no-such-pwsh.exe"));

        ScriptResult result = await scripts.ChecksAsync(_jobFolder);

        Assert.Equal(ScriptOutcome.EnvironmentFailure, result.Outcome);
        Assert.Contains("no-such-pwsh", result.Stderr);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ChecksAsync_Cancelled_KillsTheScriptAndGrandchildWhoseParentExited()
    {
        string scriptPid = Path.Combine(_jobFolder, "script.pid");
        string grandchildPid = Path.Combine(_jobFolder, "grandchild.pid");
        WriteChecksScript(
            WritePidLine("$PID", scriptPid)
            + StartStubLine(["--spawn-sleeper", grandchildPid])
            + "$child.WaitForExit()\nStart-Sleep -Seconds 100\n");
        using CancellationTokenSource cancel = new();

        Task<ScriptResult> run = LoadScripts().ChecksAsync(_jobFolder, cancel.Token);
        int scriptId = await TestProcesses.WaitForPidAsync(scriptPid);
        int grandchildId = await TestProcesses.WaitForPidAsync(grandchildPid);
        Assert.True(TestProcesses.IsAlive(scriptId));
        Assert.True(TestProcesses.IsAlive(grandchildId));

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TestProcesses.Bound));
        await TestProcesses.AssertEndsAsync(scriptId);
        await TestProcesses.AssertEndsAsync(grandchildId);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task CollectPanelAsync_ScriptHangsPastThePanelLimit_KillsItAndItsChildWhileTheScriptLimitIsFarOff()
    {
        string childPid = Path.Combine(_jobFolder, "child.pid");
        WriteScript(Path.Combine(_clientFolder, "panels", "collect.ps1"), StartStubLine(["--sleep"]) + WritePidLine("$child.Id", childPid) + "Start-Sleep -Seconds 40\nexit 0\n");
        EditConfig(root => root["panels"]![0]!["timeLimitMinutes"] = 0.1);
        ClientConfig config = ClientConfig.Load(_clientFolder);

        ScriptResult result = await new ClientScripts(config).CollectPanelAsync(config.Panels[0]).WaitAsync(TestProcesses.Bound);

        Assert.Equal(60, config.ScriptTimeLimitMinutes);
        Assert.Equal(ScriptOutcome.EnvironmentFailure, result.Outcome);
        Assert.True(result.WasKilled);
        Assert.Contains("collect.ps1", result.Stderr);
        Assert.Contains("time limit of 0.1 minutes", result.Stderr);
        await TestProcesses.AssertEndsAsync(await TestProcesses.WaitForPidAsync(childPid));
    }

    [Theory]
    [InlineData("Bad Name")]
    [InlineData("UPPER")]
    [InlineData("../up")]
    [InlineData("-first")]
    public void Load_BadPanelName_NamesThePanel(string name)
    {
        EditConfig(root => root["panels"]![0]!["name"] = name);

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains($"panel name '{name}'", ex.Message);
    }

    [Theory]
    [InlineData("out/{date}/brief-{date}.md")]
    [InlineData("out/{date}/brief.md")]
    [InlineData("out/brief.md")]
    public void Load_DateNotOnlyInTheFileName_NamesThePanel(string outputFile)
    {
        EditConfig(root => root["panels"]![0]!["outputFile"] = outputFile);

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("needs {date} in the file name", ex.Message);
    }

    [Fact]
    public void Load_OutputOutsideTheRootFolder_NamesThePath()
    {
        EditConfig(root => root["panels"]![0]!["outputFile"] = "../outside/brief-{date}.md");

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'../outside/brief-{date}.md' lies outside the root folder", ex.Message);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ChecksAsync_ScriptPassesItsTimeLimit_KillsItAndItsChildAndReportsAnEnvironmentFailure()
    {
        string childPid = Path.Combine(_jobFolder, "child.pid");
        WriteChecksScript(StartStubLine(["--sleep"]) + WritePidLine("$child.Id", childPid) + "Start-Sleep -Seconds 40\nexit 0\n");
        EditConfig(root => root["scriptTimeLimitMinutes"] = 0.1);

        ScriptResult result = await LoadScripts().ChecksAsync(_jobFolder).WaitAsync(TestProcesses.Bound);

        Assert.Equal(ScriptOutcome.EnvironmentFailure, result.Outcome);
        Assert.True(result.WasKilled);
        Assert.Contains("checks.ps1", result.Stderr);
        Assert.Contains("time limit", result.Stderr);
        await TestProcesses.AssertEndsAsync(await TestProcesses.WaitForPidAsync(childPid));
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData(0, ScriptOutcome.Success)]
    [InlineData(1, ScriptOutcome.Failure)]
    [InlineData(2, ScriptOutcome.EnvironmentFailure)]
    public async Task ChecksAsync_ScriptEndsByItself_IsNotKilled(int exitCode, ScriptOutcome outcome)
    {
        WriteChecksScript($"exit {exitCode}\n");

        ScriptResult result = await LoadScripts().ChecksAsync(_jobFolder).WaitAsync(TestProcesses.Bound);

        Assert.Equal(outcome, result.Outcome);
        Assert.False(result.WasKilled);
    }

    [Fact]
    public void Load_NoScriptTimeLimit_UsesSixtyMinutes()
    {
        Assert.Equal(60, ClientConfig.Load(_clientFolder).ScriptTimeLimitMinutes);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("\"soon\"")]
    public void Load_BadScriptTimeLimit_NamesTheField(string value)
    {
        EditConfig(root => root["scriptTimeLimitMinutes"] = JsonNode.Parse(value));

        ClientConfigException ex = Assert.Throws<ClientConfigException>(() => ClientConfig.Load(_clientFolder));

        Assert.Contains("'scriptTimeLimitMinutes'", ex.Message);
    }

    /// <summary>The child of a packaged pwsh leaves the job object, so this and the next test need an unpackaged pwsh on the machine's path.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task ChecksAsync_PwshByName_RunsAnUnpackagedCopy()
    {
        WriteChecksScript("@{ path = [Environment]::ProcessPath } | ConvertTo-Json -Compress");

        ScriptResult result = await LoadScripts().ChecksAsync(_jobFolder).WaitAsync(TestProcesses.Bound);

        Assert.DoesNotContain("WindowsApps", result.Json!.Value.GetProperty("path").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ChecksAsync_Cancelled_KillsTheChildOfANestedPwsh()
    {
        string childPid = Path.Combine(_jobFolder, "child.pid");
        string inner = Path.Combine(_jobFolder, "inner.ps1");
        WriteScript(inner, StartStubLine(["--sleep"]) + WritePidLine("$child.Id", childPid) + "Start-Sleep -Seconds 100\n");
        WriteChecksScript($"& pwsh -NoProfile -File '{inner}' -JobFolder '{_jobFolder}'\n");
        using CancellationTokenSource cancel = new();

        Task<ScriptResult> run = LoadScripts().ChecksAsync(_jobFolder, cancel.Token);
        int childId = await TestProcesses.WaitForPidAsync(childPid);

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TestProcesses.Bound));
        await TestProcesses.AssertEndsAsync(childId);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ChecksAsync_DescendantHoldsThePipeAfterExit_ReturnsAndEndsTheDescendant()
    {
        string childPid = Path.Combine(_jobFolder, "child.pid");
        WriteChecksScript(
            StartStubLine(["--sleep"])
            + WritePidLine("$child.Id", childPid)
            + "@{ done = $true } | ConvertTo-Json -Compress\n");

        ScriptResult result = await LoadScripts().ChecksAsync(_jobFolder).WaitAsync(TestProcesses.Bound);

        Assert.Equal(ScriptOutcome.Success, result.Outcome);
        Assert.True(result.Json!.Value.GetProperty("done").GetBoolean());
        await TestProcesses.AssertEndsAsync(await TestProcesses.WaitForPidAsync(childPid));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunJobActionAsync_StartLeavesAServerBehind_ReturnsAndTheServerKeepsRunning()
    {
        ClientConfig config = ClientConfig.Load(_clientFolder);
        string serverPid = Path.Combine(_jobFolder, "server.pid");
        WriteScript(
            Path.Combine(_clientFolder, "actions", "start.ps1"),
            StartStubLine(["--sleep"]) + WritePidLine("$child.Id", serverPid) + "@{ started = $true } | ConvertTo-Json -Compress\n");

        ScriptResult result = await new ClientScripts(config).RunJobActionAsync(config.JobActions[0], true, _jobFolder).WaitAsync(TestProcesses.Bound);

        Assert.True(result.Json!.Value.GetProperty("started").GetBoolean());
        int serverId = await TestProcesses.WaitForPidAsync(serverPid);
        await Task.Delay(500);
        Assert.True(TestProcesses.IsAlive(serverId));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RunJobActionAsync_Cancelled_KillsGrandchildWhoseParentExited()
    {
        ClientConfig config = ClientConfig.Load(_clientFolder);
        string grandchildPid = Path.Combine(_jobFolder, "server.pid");
        WriteScript(
            Path.Combine(_clientFolder, "actions", "start.ps1"),
            StartStubLine(["--spawn-sleeper", grandchildPid]) + "$child.WaitForExit()\nStart-Sleep -Seconds 100\n");
        using CancellationTokenSource cancel = new();

        Task<ScriptResult> run = new ClientScripts(config).RunJobActionAsync(config.JobActions[0], true, _jobFolder, cancel.Token);
        int grandchildId = await TestProcesses.WaitForPidAsync(grandchildPid);

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TestProcesses.Bound));
        await TestProcesses.AssertEndsAsync(grandchildId);
    }

    private void WriteChecksScript(string body)
    {
        WriteScript(Path.Combine(_clientFolder, "scripts", "checks.ps1"), body);
    }

    private static void WriteScript(string path, string body)
    {
        File.WriteAllText(path, $"#Requires -Version 7\nparam([string]$JobFolder)\n[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)\n{body}\n", new UTF8Encoding(false));
    }

    private static string WritePidLine(string value, string pidFile)
    {
        return $"Set-Content -LiteralPath '{pidFile}' -Value {value}\n";
    }

    /// <summary>A script line that starts the stub with handle inheritance, so the child holds the script's pipes.</summary>
    private static string StartStubLine(string[] arguments)
    {
        string added = string.Concat(arguments.Select(argument => $"$start.ArgumentList.Add('{argument}'); "));

        return $"$start = [Diagnostics.ProcessStartInfo]::new('{TestProcesses.StubPath}'); $start.UseShellExecute = $false; {added}$child = [Diagnostics.Process]::Start($start)\n";
    }
}
