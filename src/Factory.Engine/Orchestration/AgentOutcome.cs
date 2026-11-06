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

/// <summary>Reads the result words that agents write into their files. A missing or unknown word gives the <c>Missing</c> member, and the caller decides what that costs.</summary>
public static partial class AgentOutcome
{
    private const string CommandPrefix = "COMMAND:";
    private const string ReviewPassLine = "VERDICT: PASS";
    private const string ReviewChangesLine = "VERDICT: CHANGES";
    private const string NoSurface = "none";
    private const string UiSurface = "ui";
    private const string SecuritySurface = "security";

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

    /// <summary>Returns the surfaces on the spec's rating line, in lower case. An absent line gives none.</summary>
    public static IReadOnlyList<string> ParseSurfaces(string text)
    {
        return SurfacesLine().Match(text) is { Success: true } match
            ? [.. match.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries).Select(surface => surface.ToLowerInvariant())]
            : [];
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

    [GeneratedRegex(@"^RISK:[ \t]*(low|medium|high)[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex RiskLine();

    [GeneratedRegex(@"^SURFACES:[ \t]*([A-Za-z]+(?:[ \t]*,[ \t]*[A-Za-z]+)*)[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex SurfacesLine();
}
