using Xunit;

namespace Factory.Engine.Tests;

public sealed class AgentPromptTests
{
    [Fact]
    public void SummaryWriter_AfterAnEarlierDelivery_ReadsTheJobsCommit()
    {
        string prompt = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "agents", "summary-writer.md"));

        Assert.Contains("`<job folder>/delivery.json`, when it exists", prompt);
        Assert.Contains("`git -C <worktree> log --oneline -5`", prompt);
        Assert.Contains("`git -C <worktree> log --first-parent --no-merges -p -5`", prompt);
        Assert.Contains("It covers the whole job", prompt);
    }

    /// <summary>The engine reads an unchanged write time as no delivery text, so the writer must write the file on every run.</summary>
    [Fact]
    public void SummaryWriter_EveryRun_WritesDeliveryJsonAgain()
    {
        string prompt = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "agents", "summary-writer.md"));

        Assert.Contains("Write `delivery.json` again on every run, even when its text stays the same.", prompt);
    }

    /// <summary>The board pairs each feedback with its answer through the timestamp, so the heading must stay as the board reads it.</summary>
    [Fact]
    public void Builder_AfterFeedback_AnswersUnderTheFeedbackTimestamp()
    {
        string prompt = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "agents", "builder.md"));

        Assert.Contains("## Answers\n### Feedback at <timestamp>\n", prompt.ReplaceLineEndings("\n"));
        Assert.Contains("Keep every entry under `## Answers`", prompt);
    }
}
