using Factory.Engine.Jobs;
using Factory.Engine.Orchestration;
using Xunit;

namespace Factory.Engine.Tests;

public class AgentOutcomeTests
{
    private static string Spec(string rating, string last)
    {
        return $"# Title\n\n## Summary\n- one\n\n## Rating\n{rating}\n\n## Context\ntext\n\n{last}\n";
    }

    [Theory]
    [InlineData("READY", SpecResult.Ready)]
    [InlineData("QUESTION", SpecResult.Question)]
    [InlineData("  `READY`  ", SpecResult.Ready)]
    [InlineData("ready", SpecResult.Missing)]
    [InlineData("DONE", SpecResult.Missing)]
    public void ParseSpec_LastLine_GivesTheResult(string last, SpecResult expected)
    {
        Assert.Equal(expected, AgentOutcome.ParseSpec(Spec("RISK: low\nSURFACES: none", last)).Result);
    }

    [Fact]
    public void ParseSpec_ResultWordOnlyInTheMiddle_IsMissing()
    {
        Assert.Equal(SpecResult.Missing, AgentOutcome.ParseSpec("RISK: low\nREADY\nmore text after it\n").Result);
    }

    [Fact]
    public void ParseSpec_EmptyText_IsMissing()
    {
        SpecOutcome outcome = AgentOutcome.ParseSpec(string.Empty);

        Assert.Equal(SpecResult.Missing, outcome.Result);
        Assert.Equal(JobRisk.High, outcome.Risk);
    }

    [Theory]
    [InlineData("RISK: low", JobRisk.Low)]
    [InlineData("RISK: medium", JobRisk.Medium)]
    [InlineData("RISK: high", JobRisk.High)]
    [InlineData("RISK: HIGH", JobRisk.High)]
    [InlineData("RISK:low\r", JobRisk.Low)]
    public void ParseSpec_RiskLine_GivesTheRisk(string rating, JobRisk expected)
    {
        Assert.Equal(expected, AgentOutcome.ParseSpec(Spec(rating + "\nSURFACES: none", "READY")).Risk);
    }

    [Theory]
    [InlineData("SURFACES: none\n")]
    [InlineData("RISK: low | medium | high\nSURFACES: none\n")]
    [InlineData("RISK: critical\nSURFACES: none\n")]
    [InlineData("")]
    public void ParseSpec_MissingOrUnreadableRisk_IsHigh(string rating)
    {
        Assert.Equal(JobRisk.High, AgentOutcome.ParseSpec(Spec(rating, "READY")).Risk);
    }

    [Theory]
    [InlineData("SURFACES: none", false, false)]
    [InlineData("SURFACES: ui", true, false)]
    [InlineData("SURFACES: security", false, true)]
    [InlineData("SURFACES: ui, security", true, true)]
    [InlineData("SURFACES: security,UI", true, true)]
    [InlineData("SURFACES: NONE", false, false)]
    public void ParseSpec_SurfacesLine_FlagsEachSurface(string surfaces, bool ui, bool security)
    {
        SpecOutcome outcome = AgentOutcome.ParseSpec(Spec("RISK: low\n" + surfaces, "READY"));

        Assert.Equal(ui, outcome.Ui);
        Assert.Equal(security, outcome.Security);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("SURFACES:", false)]
    [InlineData("**SURFACES:** none", false)]
    [InlineData("SURFACES: none | ui | security | ui, security", false)]
    [InlineData("SURFACES: maybe", false)]
    [InlineData("SURFACES: none, ui", true)]
    [InlineData("SURFACES: ui, payments", true)]
    public void ParseSpec_MissingOrMalformedSurfaces_CountsAsSecurity(string surfaces, bool ui)
    {
        SpecOutcome outcome = AgentOutcome.ParseSpec(Spec("RISK: low\n" + surfaces, "READY"));

        Assert.Equal(ui, outcome.Ui);
        Assert.True(outcome.Security);
    }

    [Theory]
    [InlineData("READY", BuildResult.Ready)]
    [InlineData("BLOCKED", BuildResult.Blocked)]
    [InlineData("ENVIRONMENT", BuildResult.Environment)]
    [InlineData("nothing useful", BuildResult.Missing)]
    [InlineData("", BuildResult.Missing)]
    public void ParseBuild_LastLine_GivesTheResult(string last, BuildResult expected)
    {
        BuildOutcome outcome = AgentOutcome.ParseBuild("## Result\ntext\n\n" + last + "\n");

        Assert.Equal(expected, outcome.Result);
        Assert.Null(outcome.Command);
    }

    [Fact]
    public void ParseBuild_CommandLine_HoldsTheExactCommand()
    {
        BuildOutcome outcome = AgentOutcome.ParseBuild("text\n\nCOMMAND: ssh user@host.test uptime\n");

        Assert.Equal(BuildResult.Command, outcome.Result);
        Assert.Equal("ssh user@host.test uptime", outcome.Command);
    }

    [Theory]
    [InlineData("ls logs/*")]
    [InlineData("echo `hostname`")]
    [InlineData("*/run --glob *.log*")]
    public void ParseBuild_CommandWithMarkdownCharacters_KeepsThemAll(string command)
    {
        BuildOutcome outcome = AgentOutcome.ParseBuild($"text\n\n  COMMAND: {command}  \r\n");

        Assert.Equal(BuildResult.Command, outcome.Result);
        Assert.Equal(command, outcome.Command);
    }

    [Theory]
    [InlineData("`READY`", BuildResult.Ready)]
    [InlineData("**BLOCKED**", BuildResult.Blocked)]
    public void ParseBuild_DecoratedResultWord_StillCounts(string last, BuildResult expected)
    {
        Assert.Equal(expected, AgentOutcome.ParseBuild("text\n\n" + last + "\n").Result);
    }

    [Fact]
    public void ParseBuild_CommandWithoutText_IsMissing()
    {
        Assert.Equal(BuildResult.Missing, AgentOutcome.ParseBuild("text\nCOMMAND:\n").Result);
    }

    [Theory]
    [InlineData("passed", VerifyVerdict.Passed)]
    [InlineData("gaps_found", VerifyVerdict.GapsFound)]
    [InlineData("runtime-unverified", VerifyVerdict.RuntimeUnverified)]
    [InlineData("runtime-unverified\r", VerifyVerdict.RuntimeUnverified)]
    [InlineData("all good", VerifyVerdict.Missing)]
    public void ParseVerify_LastLine_GivesTheVerdict(string last, VerifyVerdict expected)
    {
        Assert.Equal(expected, AgentOutcome.ParseVerify("## Criteria\n1. ok\n\n" + last + "\n"));
    }

    [Fact]
    public void ParseVerify_VerdictWordInTheBody_DoesNotCount()
    {
        Assert.Equal(VerifyVerdict.Missing, AgentOutcome.ParseVerify("passed\nbut then it kept writing\n"));
    }

    [Theory]
    [InlineData("VERDICT: PASS\n\n## Summary\n- ok", ReviewVerdict.Pass)]
    [InlineData("VERDICT: CHANGES\n\n## Findings\n1. a.cs:1 fix", ReviewVerdict.Changes)]
    [InlineData("\n\nVERDICT: PASS", ReviewVerdict.Pass)]
    [InlineData("## Summary\nVERDICT: PASS", ReviewVerdict.Missing)]
    [InlineData("VERDICT: MAYBE", ReviewVerdict.Missing)]
    [InlineData("", ReviewVerdict.Missing)]
    public void ParseReview_FirstLine_GivesTheVerdict(string text, ReviewVerdict expected)
    {
        Assert.Equal(expected, AgentOutcome.ParseReview(text));
    }
}
