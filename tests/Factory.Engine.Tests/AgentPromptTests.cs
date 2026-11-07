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
}
