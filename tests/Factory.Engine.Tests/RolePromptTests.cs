using Factory.Engine.Clients;
using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

public sealed class RolePromptTests : IDisposable
{
    private const string ToolNote = "# Note\n\nIntro text.\n\n## shell\n\nUse the shell tool.\n\n## read\n\nthe read tool\n";

    private readonly string _worktree = Path.Combine(Path.GetTempPath(), "factory-roleprompt-" + Guid.NewGuid().ToString("N"));

    public RolePromptTests()
    {
        Directory.CreateDirectory(_worktree);
    }

    public void Dispose()
    {
        TestGit.DeleteFolder(_worktree);
    }

    private void WriteRulesFiles(string? agentsText, string? claudeText)
    {
        if (agentsText is not null)
        {
            File.WriteAllText(Path.Combine(_worktree, "AGENTS.md"), agentsText);
        }

        if (claudeText is not null)
        {
            File.WriteAllText(Path.Combine(_worktree, "CLAUDE.md"), claudeText);
        }
    }

    private static AgentRunRequest Request(string commonPrompt, string? clientAddition = null)
    {
        return new AgentRunRequest
        {
            ClientRoot = "C:/client",
            WorktreeFolder = "C:/work",
            JobFolder = "C:/job",
            CommonPrompt = commonPrompt,
            ClientAddition = clientAddition,
            Model = "sonnet",
            AllowList = ["Read"],
            TimeLimit = TimeSpan.FromMinutes(1),
        };
    }

    [Fact]
    public void ApplyToolNote_Markers_TakeTheirPartsAndKeepTheLineEndings()
    {
        string prompt = RolePrompt.ApplyToolNote("# Role\r\n- {tools:shell}\r\nOpen it with {tools:read}.\r\n", ToolNote, "note");

        Assert.Equal("# Role\r\n- Use the shell tool.\r\nOpen it with the read tool.\r\n", prompt);
    }

    [Fact]
    public void ApplyToolNote_UnknownPart_Throws()
    {
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => RolePrompt.ApplyToolNote("{tools:edit}", ToolNote, "note"));

        Assert.Contains("'edit'", ex.Message);
    }

    [Fact]
    public void ApplyToolNote_PartOfTwoLines_Throws()
    {
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => RolePrompt.ApplyToolNote("{tools:shell}", "## shell\none\ntwo\n", "note"));

        Assert.Contains("one line", ex.Message);
    }

    [Fact]
    public void Compose_NoMarker_NeedsNoToolNote()
    {
        string prompt = RolePrompt.Compose(Request("Common prompt.\n", "Client text.\n"), Path.Combine(Path.GetTempPath(), "missing-" + Guid.NewGuid().ToString("N") + ".md"));

        Assert.Equal("Common prompt.\n\nClient text.", prompt);
    }

    [Theory]
    [InlineData("Agents rules.\n", null, "AGENTS.md", "Agents rules.")]
    [InlineData(null, "Claude rules.\n", "CLAUDE.md", "Claude rules.")]
    [InlineData("Agents rules.\n", "Claude rules.\n", "AGENTS.md", "Agents rules.")]
    [InlineData(" \n", "Claude rules.\n", "CLAUDE.md", "Claude rules.")]
    public async Task AppendProjectRulesAsync_NoTargetBranch_AppendsTheWorkingCopyRules(string? agentsText, string? claudeText, string expectedFile, string expectedRules)
    {
        WriteRulesFiles(agentsText, claudeText);

        (string prompt, string? error) = await RolePrompt.AppendProjectRulesAsync("Role prompt.\n", _worktree, null);

        Assert.Null(error);
        Assert.Equal(["Role prompt.", string.Empty, "## Project rules", string.Empty, $"The rest of this prompt is the worktree's {expectedFile}. Follow its rules.", string.Empty, expectedRules], prompt.Split('\n'));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" \r\n\t\n")]
    public async Task AppendProjectRulesAsync_NoRulesText_ReturnsThePromptUnchanged(string? agentsText)
    {
        WriteRulesFiles(agentsText, null);

        (string prompt, string? error) = await RolePrompt.AppendProjectRulesAsync("Role prompt.\n", _worktree, null);

        Assert.Null(error);
        Assert.Equal("Role prompt.\n", prompt);
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData("Agents rules.\n", null, "AGENTS.md", "Agents rules.")]
    [InlineData(null, "Claude rules.\n", "CLAUDE.md", "Claude rules.")]
    [InlineData("Agents rules.\n", "Claude rules.\n", "AGENTS.md", "Agents rules.")]
    [InlineData(" \n", "Claude rules.\n", "CLAUDE.md", "Claude rules.")]
    public async Task AppendProjectRulesAsync_TargetBranch_AppendsTheRulesWhereTheJobLeftTheTarget(string? agentsText, string? claudeText, string expectedFile, string expectedRules)
    {
        TestGit.Init(_worktree);
        WriteRulesFiles(agentsText, claudeText);
        TestGit.Commit(_worktree, "base rules");
        TestGit.Run(_worktree, "checkout", "-q", "-b", "job");
        TestGit.Run(_worktree, "checkout", "-q", TestGit.Target);
        WriteRulesFiles("Later target rules.\n", "Later target rules.\n");
        TestGit.Commit(_worktree, "target moved");
        TestGit.Run(_worktree, "checkout", "-q", "job");
        WriteRulesFiles("Committed job rules.\n", "Committed job rules.\n");
        TestGit.Commit(_worktree, "job commit");
        WriteRulesFiles("Edited job rules.\n", "Edited job rules.\n");

        (string prompt, string? error) = await RolePrompt.AppendProjectRulesAsync("Role prompt.\n", _worktree, TestGit.Target);

        Assert.Null(error);
        Assert.Equal(["Role prompt.", string.Empty, "## Project rules", string.Empty, $"The rest of this prompt is {expectedFile} from the target branch. Follow its rules.", string.Empty, expectedRules], prompt.Split('\n'));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AppendProjectRulesAsync_RulesFilesAddedOnlyByTheJob_ReturnsThePromptUnchanged()
    {
        TestGit.Init(_worktree);
        TestGit.Run(_worktree, "checkout", "-q", "-b", "job");
        WriteRulesFiles("Committed job rules.\n", "Committed job rules.\n");
        TestGit.Commit(_worktree, "job commit");

        (string prompt, string? error) = await RolePrompt.AppendProjectRulesAsync("Role prompt.\n", _worktree, TestGit.Target);

        Assert.Null(error);
        Assert.Equal("Role prompt.\n", prompt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(TestGit.Target)]
    public async Task AppendProjectRulesAsync_WorktreeFolderMissing_ReturnsThePromptUnchanged(string? targetBranch)
    {
        (string prompt, string? error) = await RolePrompt.AppendProjectRulesAsync("Role prompt.\n", Path.Combine(_worktree, "gone"), targetBranch);

        Assert.Null(error);
        Assert.Equal("Role prompt.\n", prompt);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AppendProjectRulesAsync_TargetBranchNotFound_ReturnsAnErrorThatNamesTheCause()
    {
        TestGit.Init(_worktree);
        WriteRulesFiles("Worktree rules.\n", null);

        (string prompt, string? error) = await RolePrompt.AppendProjectRulesAsync("Role prompt.\n", _worktree, "no-such-branch");

        Assert.Equal("Role prompt.\n", prompt);
        Assert.NotNull(error);
        Assert.Contains("no-such-branch", error);
        Assert.Contains("git merge-base", error);
    }

    [Theory]
    [MemberData(nameof(ClaudeGoldenTests.Roles), MemberType = typeof(ClaudeGoldenTests))]
    public void CommonPrompt_EveryRole_NamesNoClaudeTool(string role)
    {
        string prompt = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "agents", role + ".md"));

        Assert.DoesNotContain("Bash", prompt);
        Assert.DoesNotContain("PowerShell tool", prompt);
        Assert.DoesNotContain("Read tool", prompt);
        Assert.DoesNotContain("failed Read", prompt);
        Assert.DoesNotContain("Edit tool", prompt);
        Assert.Contains("{tools:shell}", prompt);
    }

    [Theory]
    [InlineData(ClaudeRunner.RunnerName)]
    [InlineData(AntigravityRunner.RunnerName)]
    public void ToolNote_GivesEveryPartTheCommonPromptsName(string runnerName)
    {
        string noteFile = RolePrompt.DefaultToolNoteFile(runnerName);
        string note = File.ReadAllText(noteFile);

        foreach (string role in ClientConfig.RequiredRoles)
        {
            string prompt = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "agents", role + ".md"));
            Assert.DoesNotContain("{tools:", RolePrompt.ApplyToolNote(prompt, note, Path.GetFileName(noteFile)));
        }
    }
}
