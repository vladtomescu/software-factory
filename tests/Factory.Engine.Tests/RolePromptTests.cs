using Factory.Engine.Clients;
using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

public sealed class RolePromptTests
{
    private const string ToolNote = "# Note\n\nIntro text.\n\n## shell\n\nUse the shell tool.\n\n## read\n\nthe read tool\n";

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

    [Fact]
    public void ClaudeToolNote_GivesEveryPartTheCommonPromptsName()
    {
        string note = File.ReadAllText(RolePrompt.DefaultToolNoteFile(ClaudeRunner.RunnerName));

        foreach (string role in ClientConfig.RequiredRoles)
        {
            string prompt = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "agents", role + ".md"));
            Assert.DoesNotContain("{tools:", RolePrompt.ApplyToolNote(prompt, note, "tools-claude.md"));
        }
    }
}
