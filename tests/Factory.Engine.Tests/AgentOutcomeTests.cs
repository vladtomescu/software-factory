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

    private static string SpecWithCriteria(int count)
    {
        string criteria = string.Concat(Enumerable.Range(1, count).Select(number => $"{number}. Behaviour {number} shows on the page.\n"));

        return $"# Title\n\n## Requirements\n1. One.\n2. Two.\n3. Three.\n4. Four.\n\n## Acceptance criteria\n{criteria}\n## Out of scope\n- more\n\nREADY\n";
    }

    private static string Verify(string criteria, string verdict)
    {
        return $"# Verify: Title\n\n## Summary\n- tested\n\n## Criteria\n{criteria}\n## Gaps\nNone.\n\n## Runtime-unverified\nNone.\n\n{verdict}\n";
    }

    [Theory]
    [InlineData(3, "1. A: proven\n2. B: proven\n", "passed", "too few entries: 2")]
    [InlineData(3, "1. A: proven\n2. B: unverified\n", "runtime-unverified", "spec's 3 acceptance criteria")]
    [InlineData(2, "1. A: proven\n2. B: unverified\n", "passed", "Entry 2 says unverified")]
    [InlineData(2, "1. A: failed\n2. B: proven\n", "passed", "Entry 1 says failed")]
    [InlineData(2, "1. A: unverified\n2. B: failed\n", "runtime-unverified", "Entry 2 says failed")]
    [InlineData(0, "1. A: failed\n", "passed", "verdict is passed")]
    public void FindVerifyMismatch_EntriesDisagreeWithSpecOrVerdict_NamesTheMismatch(int specCriteria, string criteria, string verdict, string expected)
    {
        string? mismatch = AgentOutcome.FindVerifyMismatch(Verify(criteria, verdict), SpecWithCriteria(specCriteria));

        Assert.NotNull(mismatch);
        Assert.Contains(expected, mismatch);
    }

    [Theory]
    [InlineData("1. A: proven\n2. B: proven\n", "passed")]
    [InlineData("1. A: proven\n2. B: unverified\n", "runtime-unverified")]
    [InlineData("1. A: failed\n2. B: unverified\n", "gaps_found")]
    [InlineData("1. A: proven\n", "gaps_found")]
    [InlineData("1. A: proven\n2. B: proven\n3. C: proven\n", "passed")]
    [InlineData("1. A: failed\n", "no verdict here")]
    public void FindVerifyMismatch_ConsistentOrUncheckedFile_FindsNothing(string criteria, string verdict)
    {
        Assert.Null(AgentOutcome.FindVerifyMismatch(Verify(criteria, verdict), SpecWithCriteria(2)));
    }

    /// <summary>Each line form that the board reads a status from. The verdict <c>passed</c> allows only <c>proven</c>.</summary>
    [Theory]
    [InlineData("1. The page shows the list: proven", false)]
    [InlineData("1) The page shows the list: proven", false)]
    [InlineData("1. The page shows the list (local): `proven`", false)]
    [InlineData("1. **The page shows the list**: **proven**.", false)]
    [InlineData("1. The page shows the list:proven  ", false)]
    [InlineData("1. The page shows the list: Proven (the list has 3 rows)", false)]
    [InlineData("1. The page shows the list: failed", true)]
    [InlineData("1) The page shows the list: FAILED", true)]
    [InlineData("1. The page shows the list: `failed`.", true)]
    [InlineData("1. The page shows the list: *unverified*", true)]
    [InlineData("1. The page shows the list: unverified (needs a live system)", true)]
    [InlineData("1. The page: list: **failed**`.", true)]
    [InlineData("  1. The page shows the list: failed\r", true)]
    public void FindVerifyMismatch_EveryLineFormOfTheBoard_ReadsTheStatus(string line, bool mismatch)
    {
        Assert.Equal(mismatch, AgentOutcome.FindVerifyMismatch(Verify(line + "\n", "passed"), SpecWithCriteria(1)) is not null);
    }

    /// <summary>The board reads no status from these lines. Each still counts as an entry, so the count passes.</summary>
    [Theory]
    [InlineData("1. The page shows the list: proven, with the default filters")]
    [InlineData("1. The page shows the list: partly proven")]
    [InlineData("1. The page shows the list")]
    public void FindVerifyMismatch_EntryWithoutReadableStatus_StillCounts(string line)
    {
        Assert.Null(AgentOutcome.FindVerifyMismatch(Verify(line + "\n", "passed"), SpecWithCriteria(1)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("# Title\n\n## Requirements\n1. One.\n\nREADY\n")]
    [InlineData("# Title\n\n## Acceptance criteria\nThe page shows the list.\n\nREADY\n")]
    [InlineData("# Title\n\n## Acceptance criteria\n- The page shows the list.\n- Save keeps it.\n\nREADY\n")]
    public void FindVerifyMismatch_SpecWithoutNumberedCriteria_SkipsTheCount(string spec)
    {
        Assert.Null(AgentOutcome.FindVerifyMismatch("# Verify\n\n## Summary\n- tested\n\npassed\n", spec));
    }

    [Theory]
    [InlineData("1. A: proven\n   - Did: opened the page\n   - Saw: the save failed: failed\n2. B: proven\n")]
    [InlineData("1. A: proven\n   1. First step: failed\n   2. Second step: unverified\n2. B: proven\n")]
    [InlineData("1. A: proven\n\tDid: ran it\n\t1) Step: failed\n2. B: proven\n")]
    [InlineData("1. A: proven\n2. B: proven\n\n## Notes\n1. C: failed\n2. D: unverified\n")]
    public void FindVerifyMismatch_SubBulletsNestedListsAndOtherSections_AreNoEntries(string criteria)
    {
        Assert.Null(AgentOutcome.FindVerifyMismatch(Verify(criteria, "passed"), SpecWithCriteria(2)));
    }

    [Fact]
    public void FindVerifyMismatch_NestedListInTheSpec_CountsOnlyTopLevelCriteria()
    {
        string spec = "# Title\n\n## Acceptance criteria\n1. The list shows.\n   1. It has rows.\n   2. It has a header.\n2. Save keeps the value.\n\nREADY\n";

        Assert.Null(AgentOutcome.FindVerifyMismatch(Verify("1. A: proven\n2. B: proven\n", "passed"), spec));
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
