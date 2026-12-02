using System.Text.RegularExpressions;
using Factory.Engine.Jobs;

namespace Factory.Engine.Orchestration;

/// <summary>How a spec writer's file ended.</summary>
public enum SpecResult
{
    /// <summary>The file has no result word on its last line.</summary>
    Missing,
    Ready,
    Question,
}

/// <summary>How a builder's file ended.</summary>
public enum BuildResult
{
    /// <summary>The file has no result word on its last line.</summary>
    Missing,
    Ready,
    Blocked,
    Environment,
    Command,
}

/// <summary>The verifier's verdict.</summary>
public enum VerifyVerdict
{
    /// <summary>The file has no verdict on its last line.</summary>
    Missing,
    Passed,
    GapsFound,
    RuntimeUnverified,
}

/// <summary>A reviewer's verdict.</summary>
public enum ReviewVerdict
{
    /// <summary>The file does not start with a verdict line.</summary>
    Missing,
    Pass,
    Changes,
}

/// <summary>What the engine reads from a spec file. <see cref="Risk"/> is <see cref="JobRisk.High"/> when the rating line is absent or unreadable, because the spec writer must choose the higher value when in doubt. <see cref="Security"/> is true when the surfaces line is absent or unreadable, so the engine fails closed.</summary>
public sealed record SpecOutcome(SpecResult Result, JobRisk Risk, bool Ui, bool Security);

/// <summary>What the engine reads from a build file. <see cref="Command"/> holds the exact command of a <see cref="BuildResult.Command"/> result, otherwise null.</summary>
public sealed record BuildOutcome(BuildResult Result, string? Command);

/// <summary>Reads the result words that agents write into their files. A missing or unknown word gives the <c>Missing</c> member, and the caller decides what that costs. It also checks a verifier's entries against the spec and the verdict.</summary>
public static partial class AgentOutcome
{
    private const string CommandPrefix = "COMMAND:";
    private const string ReviewPassLine = "VERDICT: PASS";
    private const string ReviewChangesLine = "VERDICT: CHANGES";
    private const string NoSurface = "none";
    private const string UiSurface = "ui";
    private const string SecuritySurface = "security";
    private const string CriteriaHeading = "Criteria";
    private const string AcceptanceCriteriaHeading = "Acceptance criteria";
    private const string FailedStatus = "failed";
    private const string UnverifiedStatus = "unverified";

    private static readonly char[] WordDecoration = [' ', '\t', '\r', '`', '*'];

    public static SpecOutcome ParseSpec(string text)
    {
        SpecResult result = LastWord(text) switch
        {
            "READY" => SpecResult.Ready,
            "QUESTION" => SpecResult.Question,
            _ => SpecResult.Missing,
        };

        JobRisk risk = RiskLine().Match(text) is { Success: true } riskMatch
            ? Enum.Parse<JobRisk>(riskMatch.Groups[1].Value, ignoreCase: true)
            : JobRisk.High;

        string[] surfaces = SurfacesLine().Match(text) is { Success: true } surfaceMatch
            ? surfaceMatch.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries)
            : [];

        return new SpecOutcome(
            result,
            risk,
            Ui: surfaces.Contains(UiSurface, StringComparer.OrdinalIgnoreCase),
            Security: !AreSurfacesReadable(surfaces) || surfaces.Contains(SecuritySurface, StringComparer.OrdinalIgnoreCase));
    }

    public static BuildOutcome ParseBuild(string text)
    {
        string lastLine = text.Split('\n').Select(line => line.Trim()).LastOrDefault(line => line.Length > 0) ?? string.Empty;
        if (lastLine.StartsWith(CommandPrefix, StringComparison.Ordinal))
        {
            string command = lastLine[CommandPrefix.Length..].Trim();
            return command.Length == 0 ? new BuildOutcome(BuildResult.Missing, null) : new BuildOutcome(BuildResult.Command, command);
        }

        BuildResult result = LastWord(text) switch
        {
            "READY" => BuildResult.Ready,
            "BLOCKED" => BuildResult.Blocked,
            "ENVIRONMENT" => BuildResult.Environment,
            _ => BuildResult.Missing,
        };

        return new BuildOutcome(result, null);
    }

    public static VerifyVerdict ParseVerify(string text)
    {
        return LastWord(text) switch
        {
            "passed" => VerifyVerdict.Passed,
            "gaps_found" => VerifyVerdict.GapsFound,
            "runtime-unverified" => VerifyVerdict.RuntimeUnverified,
            _ => VerifyVerdict.Missing,
        };
    }

    /// <summary>Checks the entries under <c>## Criteria</c> of a verifier's file against the spec's acceptance criteria and the verdict. Returns the mismatch, or null. A file with no verdict or with <c>gaps_found</c> fails the round anyway, so it gets no check.</summary>
    public static string? FindVerifyMismatch(string verifyText, string specText)
    {
        VerifyVerdict verdict = ParseVerify(verifyText);
        if (verdict is VerifyVerdict.Missing or VerifyVerdict.GapsFound)
        {
            return null;
        }

        List<Match> entries = TopLevelEntries(verifyText, CriteriaHeading);
        int specCriteria = TopLevelEntries(specText, AcceptanceCriteriaHeading).Count;
        if (entries.Count < specCriteria)
        {
            return $"The Criteria section has too few entries: {entries.Count} for the spec's {specCriteria} acceptance criteria.";
        }

        foreach (Match entry in entries)
        {
            string status = CriterionStatus().Match(entry.Groups["text"].Value).Groups["status"].Value.ToLowerInvariant();
            if (status == FailedStatus || (status == UnverifiedStatus && verdict == VerifyVerdict.Passed))
            {
                return $"Entry {entry.Groups["number"].Value} says {status}, but the verdict is {LastWord(verifyText)}.";
            }
        }

        return null;
    }

    /// <summary>Reads the first non-blank line, which a reviewer file must start with.</summary>
    public static ReviewVerdict ParseReview(string text)
    {
        string first = text.Split('\n').Select(line => line.Trim(WordDecoration)).FirstOrDefault(line => line.Length > 0) ?? string.Empty;

        return first switch
        {
            ReviewPassLine => ReviewVerdict.Pass,
            ReviewChangesLine => ReviewVerdict.Changes,
            _ => ReviewVerdict.Missing,
        };
    }

    /// <summary>A readable line holds <c>none</c> alone, or only the known surfaces.</summary>
    private static bool AreSurfacesReadable(string[] surfaces)
    {
        if (surfaces.Length == 1 && surfaces[0].Equals(NoSurface, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return surfaces.Length > 0 && surfaces.All(surface => surface.Equals(UiSurface, StringComparison.OrdinalIgnoreCase) || surface.Equals(SecuritySurface, StringComparison.OrdinalIgnoreCase));
    }

    private static string LastWord(string text)
    {
        return text.Split('\n').Select(line => line.Trim(WordDecoration)).LastOrDefault(line => line.Length > 0) ?? string.Empty;
    }

    /// <summary>Returns the numbered lines under a <c>## heading</c> that have the smallest indent. A deeper numbered line belongs to the entry above it.</summary>
    private static List<Match> TopLevelEntries(string text, string heading)
    {
        string[] lines = text.ReplaceLineEndings("\n").Split('\n');
        int start = Array.FindIndex(lines, line => line.Trim().Equals("## " + heading, StringComparison.OrdinalIgnoreCase));
        if (start < 0)
        {
            return [];
        }

        int next = Array.FindIndex(lines, start + 1, line => line.StartsWith("## ", StringComparison.Ordinal));
        List<Match> numbered = lines[(start + 1)..(next < 0 ? lines.Length : next)].Select(line => NumberedLine().Match(line)).Where(match => match.Success).ToList();
        int topIndent = numbered.Select(match => match.Groups["indent"].Length).DefaultIfEmpty().Min();

        return numbered.Where(match => match.Groups["indent"].Length == topIndent).ToList();
    }

    /// <summary>The board finds a criterion with the same pattern, <c>CRITERION</c> in <c>wwwroot/job.js</c>.</summary>
    [GeneratedRegex(@"^(?<indent>\s*)(?<number>[0-9]+)[.)]\s+(?<text>.*)$")]
    private static partial Regex NumberedLine();

    /// <summary>The board reads a status with the same pattern, <c>CRITERION_STATUS</c> in <c>wwwroot/job.js</c>. The engine and the board must agree on every line.</summary>
    [GeneratedRegex(@"^(.*):\s*[`*]*(?<status>proven|failed|unverified)[`*.]*(?:\s*\((.*)\))?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CriterionStatus();

    [GeneratedRegex(@"^RISK:[ \t]*(low|medium|high)[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex RiskLine();

    [GeneratedRegex(@"^SURFACES:[ \t]*([A-Za-z]+(?:[ \t]*,[ \t]*[A-Za-z]+)*)[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex SurfacesLine();
}
