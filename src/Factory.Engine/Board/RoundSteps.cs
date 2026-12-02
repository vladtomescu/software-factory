using Factory.Engine.Jobs;
using Factory.Engine.Orchestration;

namespace Factory.Engine.Board;

/// <summary>How one step of a round stands. <see cref="Partly"/> is a verify that passed with runtime-unverified criteria. <see cref="Changes"/> is a review that asks for changes.</summary>
public enum StepState
{
    Passed,
    Partly,
    Changes,
    Failed,
    Running,
    Waiting,
}

/// <summary>One chip of a round row. <see cref="Name"/> is <c>gate</c>, <c>verify</c>, <c>code</c> or <c>sec</c>. <see cref="Reason"/> is the short reason of a failed step or of changes asked. <see cref="File"/> is the step's file inside the job folder, or null while the step has none.</summary>
public sealed record RoundStep(string Name, StepState State, string? Reason, string? File);

public sealed record JobRound(int Number, IReadOnlyList<RoundStep> Steps);

/// <summary>The rounds of one pass. The first pass ends at his first Feedback, and the last pass is the current one.</summary>
public sealed record JobPass(IReadOnlyList<JobRound> Rounds);

/// <summary>Reads each round's steps from its files: <c>gate.md</c>, <c>verify.md</c>, the review files, <c>security-trigger.md</c> and <c>fail-reason.md</c>. The steps the current round has not written yet take their state from the job's station. A round with no step file is left out, because the spec writer or the builder ended it.</summary>
public static class RoundSteps
{
    public const string GateStep = "gate";
    public const string VerifyStep = "verify";
    public const string CodeStep = "code";
    public const string SecurityStep = "sec";

    public const string GateFailedReason = "gate failed";
    public const string GapsFoundReason = "gaps found";
    public const string ChangesReason = "changes asked";
    public const string NoVerdictReason = "no verdict";
    public const string NoResultReason = "no result";

    /// <summary>The first line of a <c>gate.md</c> that <see cref="StationRunner"/> wrote. An environment failure is no result of the job's work.</summary>
    private const string GatePassedLine = "# Gate: passed";
    private const string GateFailedLine = "# Gate: failed";

    private const string RoundFolderPrefix = "round-";

    /// <summary>Reads every pass: one per <c>feedback-&lt;n&gt;</c> folder in order, then the current one. The list always ends with the current pass, which has no rounds before round 1 starts.</summary>
    public static IReadOnlyList<JobPass> Read(string jobFolder, JobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);

        List<JobPass> passes = [.. NumberedFolders(jobFolder, DeliveryService.FeedbackFolderPrefix).Select(feedback => ReadPass(jobFolder, Path.GetFileName(feedback.Folder), live: null))];
        passes.Add(ReadPass(jobFolder, folderName: null, LiveRound.Of(jobFolder, job)));

        return passes;
    }

    private static JobPass ReadPass(string jobFolder, string? folderName, LiveRound? live)
    {
        string passFolder = folderName is null ? jobFolder : Path.Combine(jobFolder, folderName);
        SortedSet<int> numbers = [.. NumberedFolders(passFolder, RoundFolderPrefix).Select(round => round.Number)];
        if (live is not null)
        {
            numbers.Add(live.Number);
        }

        List<JobRound> rounds = [];
        foreach (int number in numbers)
        {
            string roundName = StationRunner.RoundFolderName(number);
            string relative = folderName is null ? roundName : $"{folderName}/{roundName}";
            IReadOnlyList<RoundStep> steps = ReadRound(Path.Combine(passFolder, roundName), relative, live?.Number == number ? live : null);
            if (steps.Count > 0)
            {
                rounds.Add(new JobRound(number, steps));
            }
        }

        return new JobPass(rounds);
    }

    /// <summary>The steps run in order, and a failed step ends the row. The reviewers run together, so both show. A step without a file runs or waits in the live round, fails in a failed round, and is left out otherwise. The security step shows when the spec flags it or the round holds the engine's security trigger file.</summary>
    private static List<RoundStep> ReadRound(string roundFolder, string relative, LiveRound? live)
    {
        bool failed = File.Exists(Path.Combine(roundFolder, StationRunner.FailReasonFileName));
        List<Found> found = [ReadGate(roundFolder), ReadVerify(roundFolder), ReadReview(roundFolder, ModelRouter.CodeReviewFileName, CodeStep)];
        Found security = ReadReview(roundFolder, ModelRouter.SecurityReviewFileName, SecurityStep);
        if (security.State is not null || live?.HasSecurity == true || File.Exists(Path.Combine(roundFolder, StationRunner.SecurityTriggerFileName)))
        {
            found.Add(security);
        }

        if (live is null && found.All(step => step.State is null))
        {
            return [];
        }

        List<RoundStep> steps = [];
        foreach (Found step in found)
        {
            string? file = step.State is null ? null : $"{relative}/{step.FileName}";
            if (step.State is { } state && (live is null || step.HasVerdict))
            {
                steps.Add(new RoundStep(step.Name, state, step.Reason, file));
                if (state == StepState.Failed)
                {
                    break;
                }

                continue;
            }

            if (live is not null)
            {
                steps.Add(new RoundStep(step.Name, live.IsRunning(step.Name, steps) ? StepState.Running : StepState.Waiting, null, file));
            }
            else if (failed)
            {
                steps.Add(new RoundStep(step.Name, StepState.Failed, step.State is null ? NoResultReason : step.Reason, file));
                break;
            }
            else
            {
                break;
            }
        }

        return steps;
    }

    private static Found ReadGate(string roundFolder)
    {
        string text = ReadStepFile(roundFolder, StationRunner.GateFileName, out _);
        string first = text.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? string.Empty;

        return first switch
        {
            GatePassedLine => new Found(GateStep, StationRunner.GateFileName, StepState.Passed, null, HasVerdict: true),
            GateFailedLine => new Found(GateStep, StationRunner.GateFileName, StepState.Failed, GateFailedReason, HasVerdict: true),
            _ => new Found(GateStep, StationRunner.GateFileName, null, null, HasVerdict: false),
        };
    }

    private static Found ReadVerify(string roundFolder)
    {
        string text = ReadStepFile(roundFolder, StationRunner.VerifyFileName, out bool exists);
        if (!exists)
        {
            return new Found(VerifyStep, StationRunner.VerifyFileName, null, null, HasVerdict: false);
        }

        return AgentOutcome.ParseVerify(text) switch
        {
            VerifyVerdict.Passed => new Found(VerifyStep, StationRunner.VerifyFileName, StepState.Passed, null, HasVerdict: true),
            VerifyVerdict.RuntimeUnverified => new Found(VerifyStep, StationRunner.VerifyFileName, StepState.Partly, null, HasVerdict: true),
            VerifyVerdict.GapsFound => new Found(VerifyStep, StationRunner.VerifyFileName, StepState.Failed, GapsFoundReason, HasVerdict: true),
            _ => new Found(VerifyStep, StationRunner.VerifyFileName, StepState.Failed, NoVerdictReason, HasVerdict: false),
        };
    }

    private static Found ReadReview(string roundFolder, string fileName, string name)
    {
        string text = ReadStepFile(roundFolder, fileName, out bool exists);
        if (!exists)
        {
            return new Found(name, fileName, null, null, HasVerdict: false);
        }

        return AgentOutcome.ParseReview(text) switch
        {
            ReviewVerdict.Pass => new Found(name, fileName, StepState.Passed, null, HasVerdict: true),
            ReviewVerdict.Changes => new Found(name, fileName, StepState.Changes, ChangesReason, HasVerdict: true),
            _ => new Found(name, fileName, StepState.Failed, NoVerdictReason, HasVerdict: false),
        };
    }

    private static string ReadStepFile(string roundFolder, string fileName, out bool exists)
    {
        string path = Path.Combine(roundFolder, fileName);
        exists = File.Exists(path);

        return exists ? JobFactsReader.ReadText(path) : string.Empty;
    }

    /// <summary>The folders named <paramref name="prefix"/> and a number, in number order.</summary>
    private static IEnumerable<(int Number, string Folder)> NumberedFolders(string parent, string prefix)
    {
        if (!Directory.Exists(parent))
        {
            return [];
        }

        return Directory.GetDirectories(parent, prefix + "*")
            .Select(folder => (Parsed: int.TryParse(Path.GetFileName(folder).AsSpan(prefix.Length), out int number), Number: number, Folder: folder))
            .Where(entry => entry.Parsed)
            .Select(entry => (entry.Number, entry.Folder))
            .OrderBy(entry => entry.Number);
    }

    /// <summary>What a step's file says. <see cref="State"/> is null when the file is missing or holds no result. <see cref="HasVerdict"/> is false for a file the running agent may still be writing.</summary>
    private sealed record Found(string Name, string FileName, StepState? State, string? Reason, bool HasVerdict);

    /// <summary>The round the job works in now: the job stands at Build, Verify or Review. <see cref="Working"/> is false while the job is parked or rejected, so its open steps wait.</summary>
    private sealed record LiveRound(int Number, Station Station, bool Working, bool HasSecurity)
    {
        public static LiveRound? Of(string jobFolder, JobRecord job)
        {
            if (job.Round < 1 || job.Station is not (Station.Build or Station.Verify or Station.Review))
            {
                return null;
            }

            // As the station runner decides from the spec: a job without a spec fails closed and gets the security review. The trigger file covers a review that the paths ask for.
            string specFile = Path.Combine(jobFolder, StationRunner.SpecFileName);
            bool security = !File.Exists(specFile) || AgentOutcome.ParseSpec(JobFactsReader.ReadText(specFile)).Security;

            return new LiveRound(job.Round, job.Station, job is { ParkedFor: null, IsRejected: false }, security);
        }

        /// <summary>At Verify the gate runs first, then the verifier. At Review both reviewers run at once. At Build every step waits.</summary>
        public bool IsRunning(string step, List<RoundStep> before)
        {
            if (!Working)
            {
                return false;
            }

            return Station switch
            {
                Station.Verify => step == GateStep || (step == VerifyStep && before.Any(earlier => earlier is { Name: GateStep, State: StepState.Passed })),
                Station.Review => step is CodeStep or SecurityStep,
                _ => false,
            };
        }
    }
}
