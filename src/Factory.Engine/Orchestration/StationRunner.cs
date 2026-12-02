using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Factory.Engine.Clients;
using Factory.Engine.Jobs;
using Factory.Engine.Processes;
using Factory.Engine.Runs;

namespace Factory.Engine.Orchestration;

/// <summary>How one gate ended.</summary>
public enum GateOutcome
{
    Passed,

    /// <summary>The checks failed or the branch changes a protected path. The job's work is at fault.</summary>
    Failed,

    /// <summary>The gate could not run, so the job is not at fault and uses no round.</summary>
    EnvironmentFailure,
}

/// <summary>The result of one gate. <see cref="Reason"/> says why it did not pass, and the round's <c>gate.md</c> holds the log. A passed gate carries the worktree's <see cref="Fingerprint"/>.</summary>
public sealed record GateResult(GateOutcome Outcome, string? Reason, string? Fingerprint = null);

/// <summary>One line of <c>runs.jsonl</c>: what the engine keeps of one run.</summary>
public sealed record RunLogEntry
{
    public required DateTimeOffset At { get; init; }

    public required string Agent { get; init; }

    public required string Model { get; init; }

    public required Station Station { get; init; }

    public required int Round { get; init; }

    public required RunOutcome Outcome { get; init; }

    public required int ExitCode { get; init; }

    public string? SessionId { get; init; }

    public long DurationMilliseconds { get; init; }

    public long InputTokens { get; init; }

    public long OutputTokens { get; init; }

    public long CacheReadTokens { get; init; }

    public long CacheCreationTokens { get; init; }

    public decimal EstimatedCostUsd { get; init; }

    public IReadOnlyList<DeniedCall> DeniedCalls { get; init; } = [];

    /// <summary>The reply of a run that did not succeed, otherwise null.</summary>
    public string? Message { get; init; }
}

/// <summary>Takes a job from the client's prepare script to the You station. Each step reads the job's station, so a restart continues where the job stands, and a job leaves the loop when it parks or reaches You.</summary>
/// <remarks>An agent only gets the text of its role, the two folders and its allow-list: ticket text stays in <c>ticket.md</c>. The engine reads only the role's named output file, and it counts a file the run did not write as no result, so an older file can never decide a round.</remarks>
public sealed class StationRunner
{
    public const string SpecFileName = "spec.md";
    public const string BuildFileName = "build.md";
    public const string GateFileName = "gate.md";
    public const string BaselineGateFileName = "baseline-gate.md";
    public const string FailReasonFileName = "fail-reason.md";
    public const string VerifyFileName = "verify.md";
    public const string SummaryFileName = "summary.md";
    public const string DeliveryFileName = "delivery.json";
    public const string QuestionsFileName = "questions.md";
    public const string RunsFileName = "runs.jsonl";
    public const string SecurityTriggerFileName = "security-trigger.md";
    public const string SummaryWriterRole = "summary-writer";

    /// <summary>The answer that approves a spec that waits for approval.</summary>
    private const string ApprovalWord = "approve";

    /// <summary>The fields of <c>delivery.json</c>, which the client's deliver script reads.</summary>
    private static readonly string[] DeliveryFields = ["commitMessage", "changeTitle", "changeDescription"];

    /// <summary>The format of <c>runs.jsonl</c>. Use it to read the lines back.</summary>
    public static readonly JsonSerializerOptions RunLogOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ClientConfig _config;
    private readonly JobStore _store;
    private readonly JobStateMachine _machine;
    private readonly IAgentRunner _runner;
    private readonly ModelRouter _router;
    private readonly Func<string, CancellationToken, Task<ScriptResult>> _prepare;
    private readonly Func<string, CancellationToken, Task<ScriptResult>> _checks;
    private readonly string _commonAgentsFolder;
    private readonly Lock _fileLock = new();

    /// <summary>The commits whose baseline gate passed in this engine process. The host creates one station runner, so all its jobs share them.</summary>
    private readonly ConcurrentDictionary<string, byte> _passedBaselineCommits = new();

    /// <param name="config">The client's settings.</param>
    /// <param name="store">The job folders.</param>
    /// <param name="machine">Decides every move.</param>
    /// <param name="runner">Starts every agent run.</param>
    /// <param name="prepare">Calls the client's prepare script for a job folder. Pass <c>ClientScripts.PrepareAsync</c>. It prints the worktree path in <c>worktree</c> and the git reference of the target branch in <c>target</c>.</param>
    /// <param name="checks">Calls the client's checks script for a job folder. Pass <c>ClientScripts.ChecksAsync</c>.</param>
    /// <param name="commonAgentsFolder">The folder of the common role prompts.</param>
    /// <exception cref="ClientConfigException">A role has no common prompt.</exception>
    public StationRunner(
        ClientConfig config,
        JobStore store,
        JobStateMachine machine,
        IAgentRunner runner,
        Func<string, CancellationToken, Task<ScriptResult>> prepare,
        Func<string, CancellationToken, Task<ScriptResult>> checks,
        string commonAgentsFolder)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(prepare);
        ArgumentNullException.ThrowIfNull(checks);
        ArgumentException.ThrowIfNullOrWhiteSpace(commonAgentsFolder);

        foreach (string role in ClientConfig.RequiredRoles)
        {
            string prompt = Path.Combine(commonAgentsFolder, role + ".md");
            if (!File.Exists(prompt))
            {
                throw new ClientConfigException($"The common prompt of role '{role}' is missing: {prompt}");
            }
        }

        _config = config;
        _store = store;
        _machine = machine;
        _runner = runner;
        _router = new ModelRouter(config);
        _prepare = prepare;
        _checks = checks;
        _commonAgentsFolder = commonAgentsFolder;
    }

    /// <summary>The name of a round's folder inside the job folder.</summary>
    public static string RoundFolderName(int round)
    {
        return $"round-{round}";
    }

    /// <summary>Moves the job until it parks, or until it stands at You or later. A parked or finished job returns as it is. Cancelling kills the running agent and throws, and the job stays at its station.</summary>
    public async Task<JobRecord> RunAsync(string jobId, CancellationToken cancellationToken = default)
    {
        JobRecord job = _store.Load(jobId) ?? throw new InvalidOperationException($"Job {jobId} has no {JobStore.JobFileName}.");
        while (job is { ParkedFor: null, IsRejected: false, Station: Station.Queue or Station.Spec or Station.Build or Station.Verify or Station.Review })
        {
            job = job.Station switch
            {
                Station.Queue => await PrepareAsync(job, cancellationToken),
                Station.Spec => await RunSpecAsync(job, cancellationToken),
                Station.Build => await RunBuildAsync(job, cancellationToken),
                Station.Verify => await RunVerifyAsync(job, cancellationToken),
                _ => await RunReviewAsync(job, cancellationToken),
            };
        }

        return job;
    }

    /// <summary>Stores the answer in <c>questions.md</c> and releases a job parked for a question or a command. <see cref="RunAsync"/> then runs its station again, with no round used. An answer to the spec approval question approves the spec or corrects it.</summary>
    /// <exception cref="IllegalJobMoveException">The job waits for no answer.</exception>
    public JobRecord Answer(string jobId, string answer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(answer);
        JobRecord job = _store.Load(jobId) ?? throw new InvalidOperationException($"Job {jobId} has no {JobStore.JobFileName}.");
        JobRecord moved = _machine.Apply(job, new JobMove.Answer());
        if (job.SpecApproval == SpecApproval.Asked)
        {
            moved = JobStateMachine.RecordSpecApproval(moved, IsApproval(answer) ? SpecApproval.Approved : null);
        }

        AppendQuestions(job, $"### Answer\n\n{answer.Trim()}\n\n");
        _store.Save(moved);

        return moved;
    }

    /// <summary>Releases a job parked for a usage limit, a login failure or an environment failure. <see cref="RunAsync"/> then runs its station again, with no round used.</summary>
    /// <exception cref="IllegalJobMoveException">The job waits for neither.</exception>
    public JobRecord TryAgain(string jobId)
    {
        JobRecord job = _store.Load(jobId) ?? throw new InvalidOperationException($"Job {jobId} has no {JobStore.JobFileName}.");

        return Move(job, new JobMove.TryAgain());
    }

    /// <summary>Runs one role outside the stations, on the model of the job's risk, and logs it like any run. The output is empty when the run did not write <paramref name="outputFile"/>.</summary>
    public Task<(JobRecord Job, RunResult Result, string Output)> RunRoleAsync(JobRecord job, string role, string outputFile, CancellationToken cancellationToken = default)
    {
        return RunAgentAsync(job, role, _router.ModelFor(role, job.Risk), outputFile, cancellationToken);
    }

    /// <summary>Returns the protected paths the job's diff changes and that he did not allow for this job, or why git could not tell.</summary>
    /// <exception cref="InvalidOperationException">The job has no worktree or target branch yet.</exception>
    public async Task<ChangedPathsResult> ReadProtectedChangesAsync(JobRecord job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.WorktreeFolder is null || job.TargetBranch is null)
        {
            throw new InvalidOperationException($"Job {job.Id} has no worktree or target branch yet.");
        }

        ChangedPathsResult changed = await ChangedPaths.ReadAsync(job.WorktreeFolder, job.TargetBranch, cancellationToken);

        return changed.Error is not null
            ? changed
            : new ChangedPathsResult(ChangedPaths.ProtectedNotAllowed(changed.Paths, _config.ProtectedPaths, job.AllowedProtectedPaths), null);
    }

    /// <summary>Runs the gate on the job's current code and writes the round's <c>gate.md</c>. The protected paths come from the job's diff, so a failure there skips the client's checks. The paths he allowed for this job pass. After passed checks the engine takes the worktree's fingerprint, and a fingerprint git cannot take is an environment failure.</summary>
    public async Task<GateResult> RunGateAsync(JobRecord job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.WorktreeFolder is null || job.TargetBranch is null)
        {
            return WriteGate(job, GateOutcome.EnvironmentFailure, "The job has no worktree or target branch yet.", string.Empty);
        }

        ChangedPathsResult protectedChanges = await ReadProtectedChangesAsync(job, cancellationToken);
        if (protectedChanges.Error is not null)
        {
            return WriteGate(job, GateOutcome.EnvironmentFailure, $"The engine could not read the job's diff: {protectedChanges.Error}", string.Empty);
        }

        if (protectedChanges.Paths.Count > 0)
        {
            return WriteGate(job, GateOutcome.Failed, $"The branch changes protected paths: {string.Join(", ", protectedChanges.Paths)}.", string.Empty);
        }

        ScriptResult checks = await _checks(_store.GetJobFolder(job.Id), cancellationToken);
        string log = ReadChecksLog(checks);

        return checks.Outcome switch
        {
            ScriptOutcome.Success => await PassGateAsync(job, job.WorktreeFolder, log, cancellationToken),
            ScriptOutcome.Failure => WriteGate(job, GateOutcome.Failed, $"The checks failed. The log is in {RoundFolderName(job.Round)}/{GateFileName}.", log),
            _ => WriteGate(job, GateOutcome.EnvironmentFailure, $"The checks could not run (exit code {checks.ExitCode}): {checks.Stderr.Trim()}", log),
        };
    }

    /// <summary>The fingerprint comes after the checks, so a file the checks write counts as part of what they passed.</summary>
    private async Task<GateResult> PassGateAsync(JobRecord job, string worktree, string log, CancellationToken cancellationToken)
    {
        FingerprintResult fingerprint = await WorktreeFingerprint.TakeAsync(worktree, cancellationToken);

        return fingerprint.Error is null
            ? WriteGate(job, GateOutcome.Passed, null, log) with { Fingerprint = fingerprint.Fingerprint }
            : WriteGate(job, GateOutcome.EnvironmentFailure, $"The engine could not take the worktree's fingerprint: {fingerprint.Error}", log);
    }

    /// <summary>Writes why the job's current round failed into its round folder. A later park or try again changes the job's reason, and this file keeps the text for the builder and the summary writer.</summary>
    public void WriteFailReason(JobRecord job, string reason)
    {
        ArgumentNullException.ThrowIfNull(job);
        File.WriteAllText(Path.Combine(RoundFolder(job), FailReasonFileName), $"# Round {job.Round} failed\n\n## Summary\n- {reason}\n", new UTF8Encoding(false));
    }

    private async Task<JobRecord> PrepareAsync(JobRecord job, CancellationToken cancellationToken)
    {
        ScriptResult result = await _prepare(_store.GetJobFolder(job.Id), cancellationToken);
        if (result.Outcome != ScriptOutcome.Success)
        {
            return Move(job, new JobMove.Park(ParkReason.Environment, $"The prepare script failed with exit code {result.ExitCode}: {result.Stderr.Trim()}"));
        }

        string? worktree = ReadString(result, "worktree");
        string? target = ReadString(result, "target");
        if (worktree is null || target is null || !Directory.Exists(worktree))
        {
            return Move(job, new JobMove.Park(ParkReason.Environment, $"The prepare script must print an existing folder in 'worktree' and a git reference in 'target'. It printed: {result.Stdout.Trim()}"));
        }

        return Move(job, new JobMove.Start(Path.GetFullPath(worktree), target));
    }

    private async Task<JobRecord> RunSpecAsync(JobRecord job, CancellationToken cancellationToken)
    {
        if (_config.BaselineGate && !job.IsBaselineGateDone)
        {
            job = await RunBaselineGateAsync(job, cancellationToken);
            if (job.ParkedFor is not null)
            {
                return job;
            }
        }

        string specFile = Path.Combine(_store.GetJobFolder(job.Id), SpecFileName);
        if (job.SpecApproval == SpecApproval.Approved)
        {
            // A second spec writer run could change the approved spec. So the build starts from the file as it stands.
            SpecOutcome approved = AgentOutcome.ParseSpec(File.Exists(specFile) ? await File.ReadAllTextAsync(specFile, cancellationToken) : string.Empty);
            if (approved.Result == SpecResult.Ready)
            {
                return MoveSpecReady(job, approved.Risk);
            }

            job = JobStateMachine.RecordSpecApproval(job, null);
            _store.Save(job);
        }

        string role = ModelRouter.SpecWriterRole;
        (job, RunResult result, string output) = await RunAgentAsync(job, role, _router.ModelFor(role, job.Risk), specFile, cancellationToken);
        if (result.Outcome != RunOutcome.Succeeded)
        {
            return await StopForRunProblemAsync(job, role, result, cancellationToken);
        }

        SpecOutcome outcome = AgentOutcome.ParseSpec(output);

        return outcome.Result switch
        {
            SpecResult.Ready when _config.SpecApproval.Contains(outcome.Risk) => AskForSpecApproval(job, outcome.Risk),
            SpecResult.Ready => MoveSpecReady(job, outcome.Risk),
            SpecResult.Question => ParkWithQuestion(job, ParkReason.Question, role, ReadSection(output, "Questions", $"The spec writer asked a question. See {SpecFileName}.")),
            _ => await FailRoundAsync(job, $"The {role} wrote no result word in {SpecFileName}.", cancellationToken),
        };
    }

    private JobRecord MoveSpecReady(JobRecord job, JobRisk risk)
    {
        return Move(job, new JobMove.SpecReady(_router.RoutedBuilderModel(risk), risk));
    }

    /// <summary>Parks a ready spec whose risk <c>specApproval</c> lists, so a person reads it before the build. The flag tells <see cref="Answer"/> that the answer approves or corrects the spec.</summary>
    private JobRecord AskForSpecApproval(JobRecord job, JobRisk risk)
    {
        string question = $"The spec is ready in `{SpecFileName}`. The spec writer rated its risk {risk.ToString().ToLowerInvariant()}. The answer `{ApprovalWord}` starts the build with this spec. Any other answer goes to the spec writer as a correction.";
        AppendQuestions(job, $"## Question: the spec waits for approval\n\n{question}\n\n");

        return Move(JobStateMachine.RecordSpecApproval(job, SpecApproval.Asked), new JobMove.Park(ParkReason.Question, question));
    }

    /// <summary>Tells whether an answer approves the spec: the approval word alone, in any case, with an optional dot at the end.</summary>
    private static bool IsApproval(string answer)
    {
        string word = answer.Trim();
        word = word.EndsWith('.') ? word[..^1] : word;

        return word.Equals(ApprovalWord, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Runs the client's checks on the fresh worktree, so a target branch that already fails them never blames the builder. A failure of the work writes <see cref="BaselineGateFileName"/> and parks the job for an answer with the flag set. The answer then goes on to the spec. A pass counts for every later job on the same commit.</summary>
    private async Task<JobRecord> RunBaselineGateAsync(JobRecord job, CancellationToken cancellationToken)
    {
        string? commit = job.WorktreeFolder is null ? null : await ReadHeadCommitAsync(job.WorktreeFolder, cancellationToken);
        if (commit is not null && _passedBaselineCommits.ContainsKey(commit))
        {
            return KeepBaselineGateDone(job);
        }

        string jobFolder = _store.GetJobFolder(job.Id);
        ScriptResult checks = await _checks(jobFolder, cancellationToken);
        switch (checks.Outcome)
        {
            case ScriptOutcome.Success:
                if (commit is not null)
                {
                    _passedBaselineCommits.TryAdd(commit, 0);
                }

                return KeepBaselineGateDone(job);
            case ScriptOutcome.Failure:
                string text = $"# Baseline gate: failed\n\n## Summary\n- The target branch fails the client's checks before the job changes anything.\n\n## Log\n\n```text\n{ReadChecksLog(checks)}\n```\n";
                File.WriteAllText(Path.Combine(jobFolder, BaselineGateFileName), text, new UTF8Encoding(false));

                // The engine tries an environment park again by itself, so the job waits for an answer instead.
                string question = $"The target branch fails the client's checks before the job changes anything. The log is in {BaselineGateFileName}. Answer to build on it anyway, and say what the job must do about these failures.";
                AppendQuestions(job, $"## Question: the target branch fails the checks\n\n{question}\n\n");

                return Move(JobStateMachine.RecordBaselineGateDone(job), new JobMove.Park(ParkReason.Question, question));
            default:
                return Move(job, new JobMove.Park(ParkReason.Environment, $"The baseline checks could not run (exit code {checks.ExitCode}): {checks.Stderr.Trim()}"));
        }
    }

    /// <summary>Returns the commit the worktree stands on, or null when git cannot tell. A fresh worktree stands on the target commit.</summary>
    private static async Task<string?> ReadHeadCommitAsync(string worktree, CancellationToken cancellationToken)
    {
        (string output, string? error) = await Git.RunAsync(worktree, ["rev-parse", "--verify", "HEAD"], cancellationToken);

        return error is null ? output.Trim() : null;
    }

    private JobRecord KeepBaselineGateDone(JobRecord job)
    {
        JobRecord updated = JobStateMachine.RecordBaselineGateDone(job);
        _store.Save(updated);

        return updated;
    }

    private async Task<JobRecord> RunBuildAsync(JobRecord job, CancellationToken cancellationToken)
    {
        string role = ModelRouter.BuilderRole;
        job = KeepFingerprint(job, null);
        (job, RunResult result, string output) = await RunAgentAsync(job, role, JobStateMachine.BuilderModel(job, _config.StepUp), Path.Combine(_store.GetJobFolder(job.Id), BuildFileName), cancellationToken);
        if (result.Outcome != RunOutcome.Succeeded)
        {
            return await StopForRunProblemAsync(job, role, result, cancellationToken);
        }

        BuildOutcome outcome = AgentOutcome.ParseBuild(output);

        return outcome.Result switch
        {
            BuildResult.Ready => Move(job, new JobMove.BuildReady()),
            BuildResult.Blocked => ParkWithQuestion(job, ParkReason.Question, role, ReadSection(output, "Blocked", $"The builder is blocked. See {BuildFileName}.")),
            BuildResult.Environment => Move(job, new JobMove.Park(ParkReason.Environment, ReadSection(output, "Environment", $"The builder found a setup failure. See {BuildFileName}."))),
            BuildResult.Command => ParkForCommand(job, role, outcome.Command!, ReadSection(output, "Command", "The builder gave no reason.")),
            _ => await FailRoundAsync(job, $"The {role} wrote no result word in {BuildFileName}.", cancellationToken),
        };
    }

    private async Task<JobRecord> RunVerifyAsync(JobRecord job, CancellationToken cancellationToken)
    {
        GateResult gate = await RunGateAsync(job, cancellationToken);
        switch (gate.Outcome)
        {
            case GateOutcome.EnvironmentFailure:
                return Move(job, new JobMove.Park(ParkReason.Environment, gate.Reason!));
            case GateOutcome.Failed:
                return await FailRoundAsync(KeepFingerprint(job, null), gate.Reason!, cancellationToken);
        }

        job = KeepFingerprint(job, gate.Fingerprint);
        string role = ModelRouter.VerifierRole;
        string model = _router.ModelFor(role, job.Risk);
        string outputFile = Path.Combine(RoundFolder(job), VerifyFileName);
        string specFile = Path.Combine(_store.GetJobFolder(job.Id), SpecFileName);
        string spec = File.Exists(specFile) ? await File.ReadAllTextAsync(specFile, cancellationToken) : string.Empty;
        (job, RunResult result, string output) = await RunAgentAsync(job, role, model, outputFile, cancellationToken);

        // The builder cannot fix a verifier problem, so the verifier runs once more before it costs a round.
        // A file whose entries do not match the spec or the verdict counts as a file with no verdict.
        // The engine deletes the first run's file, so the board shows the second run as running.
        if (!result.PausesJob && (result.Outcome != RunOutcome.Succeeded || AgentOutcome.ParseVerify(output) == VerifyVerdict.Missing || AgentOutcome.FindVerifyMismatch(output, spec) is not null))
        {
            File.Delete(outputFile);
            (job, result, output) = await RunAgentAsync(job, role, model, outputFile, cancellationToken);
        }

        if (!result.PausesJob && await StopForWorktreeChangeAsync(job, role, $"The {role} changed the worktree after the gate", cancellationToken) is { } stopped)
        {
            return stopped;
        }

        if (result.Outcome != RunOutcome.Succeeded)
        {
            return result.PausesJob ? Pause(job, result) : await FailRoundAsync(job, FailedTwice(role, DescribeFailure(role, result)), cancellationToken);
        }

        string verifyFile = $"{RoundFolderName(job.Round)}/{VerifyFileName}";
        string? mismatch = AgentOutcome.FindVerifyMismatch(output, spec);
        if (mismatch is not null)
        {
            return await FailRoundAsync(job, FailedTwice(role, $"{mismatch} See {verifyFile}."), cancellationToken);
        }

        return AgentOutcome.ParseVerify(output) switch
        {
            VerifyVerdict.Passed or VerifyVerdict.RuntimeUnverified => Move(job, new JobMove.VerifyPassed()),
            VerifyVerdict.GapsFound => await FailRoundAsync(job, $"The verifier found gaps. See {verifyFile}.", cancellationToken),
            _ => await FailRoundAsync(job, FailedTwice(role, $"The {role} wrote no verdict in {verifyFile}."), cancellationToken),
        };
    }

    /// <summary>Starts every reviewer at once and waits for all of them. A pause wins over a verdict, because a later run repeats the whole review and costs no round. A reviewer that failed or wrote no verdict runs once more, unless a review asks for changes. After the last runs the engine compares the worktree with the gate's fingerprint once.</summary>
    private async Task<JobRecord> RunReviewAsync(JobRecord job, CancellationToken cancellationToken)
    {
        string roundFolder = RoundFolder(job);
        IReadOnlyList<ReviewerAssignment> reviewers = _router.Reviewers(job.Risk, await NeedsSecurityReviewAsync(job, roundFolder, cancellationToken));
        Task<AgentRun>[] runs = reviewers.Select(reviewer => ExecuteAgentAsync(job, reviewer.Role, reviewer.Model, Path.Combine(roundFolder, reviewer.FileName), cancellationToken)).ToArray();
        AgentRun[] finished = await Task.WhenAll(runs);

        job = KeepDeniedCommands(job, finished.Select(run => run.Result));

        int pausedAt = Array.FindIndex(finished, run => run.Result.PausesJob);
        if (pausedAt >= 0)
        {
            return Pause(job, finished[pausedAt].Result);
        }

        // The builder cannot fix a reviewer problem, so the reviewer runs once more. A review that asks for changes fails the round anyway.
        // The engine deletes the first run's file, as for the verifier.
        bool asksForChanges = finished.Any(run => AgentOutcome.ParseReview(run.Output) == ReviewVerdict.Changes);
        int[] again = asksForChanges ? [] : Enumerable.Range(0, finished.Length).Where(index => finished[index].Result.Outcome != RunOutcome.Succeeded || AgentOutcome.ParseReview(finished[index].Output) == ReviewVerdict.Missing).ToArray();
        if (again.Length > 0)
        {
            foreach (int index in again)
            {
                File.Delete(Path.Combine(roundFolder, reviewers[index].FileName));
            }

            AgentRun[] second = await Task.WhenAll(again.Select(index => ExecuteAgentAsync(job, reviewers[index].Role, reviewers[index].Model, Path.Combine(roundFolder, reviewers[index].FileName), cancellationToken)));
            job = KeepDeniedCommands(job, second.Select(run => run.Result));
            for (int position = 0; position < again.Length; position++)
            {
                finished[again[position]] = second[position];
            }

            pausedAt = Array.FindIndex(second, run => run.Result.PausesJob);
            if (pausedAt >= 0)
            {
                return Pause(job, second[pausedAt].Result);
            }
        }

        // A person can change the worktree while the job is parked at Review, so the reason blames no reviewer.
        if (await StopForWorktreeChangeAsync(job, "review", "The worktree changed between the gate and the end of the review", cancellationToken) is { } stopped)
        {
            return stopped;
        }

        int failedAt = Array.FindIndex(finished, run => run.Result.Outcome != RunOutcome.Succeeded);
        if (failedAt >= 0)
        {
            string failure = DescribeFailure(reviewers[failedAt].Role, finished[failedAt].Result);

            return await FailRoundAsync(job, again.Length > 0 ? FailedTwice(reviewers[failedAt].Role, failure) : failure, cancellationToken);
        }

        ReviewVerdict[] verdicts = finished.Select(run => AgentOutcome.ParseReview(run.Output)).ToArray();
        string round = RoundFolderName(job.Round);
        string[] asking = reviewers.Where((_, index) => verdicts[index] == ReviewVerdict.Changes).Select(reviewer => $"{round}/{reviewer.FileName}").ToArray();
        if (asking.Length > 0)
        {
            return await FailRoundAsync(job, $"The review asks for changes. See {string.Join(", ", asking)}.", cancellationToken);
        }

        // Every reviewer without a verdict here ran twice, because the first pass asked for no changes.
        ReviewerAssignment[] silent = reviewers.Where((_, index) => verdicts[index] == ReviewVerdict.Missing).ToArray();
        if (silent.Length > 0)
        {
            string roles = string.Join(", ", silent.Select(reviewer => reviewer.Role));
            string files = string.Join(", ", silent.Select(reviewer => $"{round}/{reviewer.FileName}"));

            return await FailRoundAsync(job, FailedTwice(roles, $"No verdict on the first line of {files}."), cancellationToken);
        }

        // The builder cannot fix a summary problem, so it gets one more run and never costs a round.
        SummaryRun summary = await RunSummaryWriterAsync(job, cancellationToken);
        if (summary.Problem is not null)
        {
            summary = await RunSummaryWriterAsync(summary.Job, cancellationToken);
        }

        if (summary.Result.PausesJob)
        {
            return Pause(summary.Job, summary.Result);
        }

        return Move(summary.Job, new JobMove.ReviewPassed(summary.Problem is null ? null : $"The review passed, but the {SummaryWriterRole} failed twice. {summary.Problem}"));
    }

    /// <summary>Tells whether the security reviewer runs: the spec flags the security surface, or the diff changes a path of <c>securityPaths</c>. Git that cannot read the diff counts as a hit. A path hit leaves <see cref="SecurityTriggerFileName"/> in the round folder, so the board expects the review.</summary>
    private async Task<bool> NeedsSecurityReviewAsync(JobRecord job, string roundFolder, CancellationToken cancellationToken)
    {
        string triggerFile = Path.Combine(roundFolder, SecurityTriggerFileName);
        File.Delete(triggerFile);
        if (HasSecuritySurface(job))
        {
            return true;
        }

        if (_config.SecurityPaths.Count == 0 || job.WorktreeFolder is null || job.TargetBranch is null)
        {
            return false;
        }

        ChangedPathsResult changed = await ChangedPaths.ReadAsync(job.WorktreeFolder, job.TargetBranch, cancellationToken);
        string[] hits = changed.Paths.Where(path => ChangedPaths.MatchesAny(path, _config.SecurityPaths)).ToArray();
        if (changed.Error is null && hits.Length == 0)
        {
            return false;
        }

        string reason = changed.Error is null ? $"The diff changes security paths: {string.Join(", ", hits)}." : $"The engine could not read the job's diff: {changed.Error}";
        File.WriteAllText(triggerFile, $"# Security review\n\n## Summary\n- {reason}\n", new UTF8Encoding(false));

        return true;
    }

    private bool HasSecuritySurface(JobRecord job)
    {
        string specFile = Path.Combine(_store.GetJobFolder(job.Id), SpecFileName);

        return !File.Exists(specFile) || AgentOutcome.ParseSpec(File.ReadAllText(specFile)).Security;
    }

    /// <summary>Runs the summary writer. <see cref="SummaryRun.Problem"/> says why You could not use its files, and it stays null on a run that pauses the job.</summary>
    private async Task<SummaryRun> RunSummaryWriterAsync(JobRecord job, CancellationToken cancellationToken)
    {
        string jobFolder = _store.GetJobFolder(job.Id);
        string deliveryFile = Path.Combine(jobFolder, DeliveryFileName);
        DateTime deliveryBefore = File.GetLastWriteTimeUtc(deliveryFile);

        (JobRecord updated, RunResult result, string output) = await RunAgentAsync(job, SummaryWriterRole, _router.ModelFor(SummaryWriterRole, job.Risk), Path.Combine(jobFolder, SummaryFileName), cancellationToken);
        if (result.PausesJob)
        {
            return new SummaryRun(updated, result, null);
        }

        string? problem = null;
        if (result.Outcome != RunOutcome.Succeeded)
        {
            problem = DescribeFailure(SummaryWriterRole, result);
        }
        else if (!EndsWithReady(output))
        {
            problem = $"The {SummaryWriterRole} wrote no result word in {SummaryFileName}.";
        }
        else if (File.GetLastWriteTimeUtc(deliveryFile) == deliveryBefore)
        {
            problem = $"The {SummaryWriterRole} did not write {DeliveryFileName} again in this run.";
        }
        else if (!HasDeliveryFields(deliveryFile))
        {
            problem = $"The {SummaryWriterRole} wrote a {DeliveryFileName} that lacks one of {string.Join(", ", DeliveryFields)}.";
        }

        return new SummaryRun(updated, result, problem);
    }

    /// <summary>The summary file ends with the same result word as a spec, so the same rule reads it.</summary>
    private static bool EndsWithReady(string text)
    {
        return AgentOutcome.ParseSpec(text).Result == SpecResult.Ready;
    }

    internal static bool HasDeliveryFields(string deliveryFile)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(deliveryFile));

            return document.RootElement.ValueKind == JsonValueKind.Object
                && DeliveryFields.All(field => document.RootElement.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<JobRecord> StopForRunProblemAsync(JobRecord job, string role, RunResult result, CancellationToken cancellationToken)
    {
        return result.PausesJob ? Pause(job, result) : await FailRoundAsync(job, DescribeFailure(role, result), cancellationToken);
    }

    /// <summary>Compares the worktree with the fingerprint of the last passed gate. A change fails the round, and a fingerprint git cannot take parks the job. Returns null when the worktree is unchanged or the job has no fingerprint.</summary>
    /// <param name="job">The job.</param>
    /// <param name="step">The step that just ended, as the park reason names it.</param>
    /// <param name="change">The start of the failure reason. The changed paths follow it.</param>
    /// <param name="cancellationToken">Ends git.</param>
    private async Task<JobRecord?> StopForWorktreeChangeAsync(JobRecord job, string step, string change, CancellationToken cancellationToken)
    {
        if (job.GateFingerprint is null || job.WorktreeFolder is null)
        {
            return null;
        }

        FingerprintCheck check = await WorktreeFingerprint.CompareAsync(job.WorktreeFolder, job.GateFingerprint, cancellationToken);
        if (check.Error is not null)
        {
            return Move(job, new JobMove.Park(ParkReason.Environment, $"The engine could not take the worktree's fingerprint after the {step}: {check.Error}"));
        }

        return check.Difference is null ? null : await FailRoundAsync(job, $"{change}: {check.Difference}.", cancellationToken);
    }

    private JobRecord KeepFingerprint(JobRecord job, string? fingerprint)
    {
        if (job.GateFingerprint == fingerprint)
        {
            return job;
        }

        JobRecord updated = JobStateMachine.RecordGateFingerprint(job, fingerprint);
        _store.Save(updated);

        return updated;
    }

    /// <summary>Fails the round. When that sends the job to You, the summary writer runs first, so You has the summary and the exact delivery text. Its problems stay in the reason, because no round is left.</summary>
    private async Task<JobRecord> FailRoundAsync(JobRecord job, string reason, CancellationToken cancellationToken)
    {
        if (_machine.Apply(job, new JobMove.FailRound(reason)).Station != Station.You)
        {
            return MoveFailedRound(job, reason);
        }

        WriteFailReason(job, reason);
        SummaryRun summary = await RunSummaryWriterAsync(job, cancellationToken);
        if (summary.Result.PausesJob)
        {
            return Pause(summary.Job, summary.Result);
        }

        return MoveFailedRound(summary.Job, summary.Problem is null ? reason : $"{reason} {summary.Problem}");
    }

    private JobRecord MoveFailedRound(JobRecord job, string reason)
    {
        JobRecord moved = _machine.Apply(job, new JobMove.FailRound(reason));
        WriteFailReason(job, reason);
        if (moved.ParkedFor == ParkReason.Question)
        {
            AppendQuestions(moved, $"## Question: the spec writer failed {moved.Round} times\n\n{reason}\n\n");
        }

        _store.Save(moved);

        return moved;
    }

    private JobRecord Pause(JobRecord job, RunResult result)
    {
        string kind = result.Outcome switch
        {
            RunOutcome.LoginFailure => "The login failed",
            RunOutcome.WeeklyLimit => "The weekly usage limit is reached",
            RunOutcome.SessionLimit => "The session usage limit is reached",
            _ => "A usage limit is reached",
        };

        return Move(job, new JobMove.Park(ParkReason.UsageLimit, $"{kind}: {result.Message}", result.Outcome == RunOutcome.LoginFailure));
    }

    private JobRecord ParkWithQuestion(JobRecord job, ParkReason reason, string role, string text)
    {
        AppendQuestions(job, $"## Question from the {role}, round {job.Round}\n\n{text}\n\n");

        return Move(job, new JobMove.Park(reason, text));
    }

    /// <summary>The job's reason holds the exact command and nothing else, so the board can show it as it is.</summary>
    private JobRecord ParkForCommand(JobRecord job, string role, string command, string why)
    {
        AppendQuestions(job, $"## Command from the {role}, round {job.Round}\n\n`{command}`\n\n{why}\n\n");

        return Move(job, new JobMove.Park(ParkReason.Command, command));
    }

    private async Task<(JobRecord Job, RunResult Result, string Output)> RunAgentAsync(JobRecord job, string role, string model, string outputFile, CancellationToken cancellationToken)
    {
        AgentRun run = await ExecuteAgentAsync(job, role, model, outputFile, cancellationToken);

        return (KeepDeniedCommands(job, [run.Result]), run.Result, run.Output);
    }

    /// <summary>Runs one agent and logs it. <see cref="AgentRun.Output"/> is empty when the run did not write its file, so a file from an earlier run never counts.</summary>
    private async Task<AgentRun> ExecuteAgentAsync(JobRecord job, string role, string model, string outputFile, CancellationToken cancellationToken)
    {
        DateTime writtenBefore = File.GetLastWriteTimeUtc(outputFile);
        string clientAdditionFile = Path.Combine(_config.ClientFolder, "agents", role + ".md");
        AgentRunRequest request = new()
        {
            ClientRoot = _config.RootFolder,
            WorktreeFolder = job.WorktreeFolder ?? throw new InvalidOperationException($"Job {job.Id} has no worktree."),
            TargetBranch = job.TargetBranch,
            JobFolder = _store.GetJobFolder(job.Id),
            CommonPrompt = await File.ReadAllTextAsync(Path.Combine(_commonAgentsFolder, role + ".md"), cancellationToken),
            ClientAddition = File.Exists(clientAdditionFile) ? await File.ReadAllTextAsync(clientAdditionFile, cancellationToken) : null,
            Model = model,
            AllowList = _config.AllowLists[role],
            DenyRules = _config.DenyRules,
            McpConfigFile = _config.ResolveRoleFile(_config.McpConfigs, role),
            SettingsFile = _config.ResolveRoleFile(_config.SettingsFiles, role),
            TimeLimit = TimeSpan.FromMinutes(_config.TimeLimits[role]),
            TaskNote = BuildTaskNote(role, job),
        };

        RunResult result = await _runner.RunAsync(request, cancellationToken);
        AppendRunLog(job, role, model, result);

        bool wroteOutput = File.GetLastWriteTimeUtc(outputFile) != writtenBefore;

        return new AgentRun(result, wroteOutput ? await File.ReadAllTextAsync(outputFile, cancellationToken) : string.Empty);
    }

    private string? BuildTaskNote(string role, JobRecord job)
    {
        string feedbackFile = Path.Combine(_store.GetJobFolder(job.Id), DeliveryService.FeedbackFileName);

        return role == ModelRouter.BuilderRole && File.Exists(feedbackFile)
            ? $"A person's feedback waits in {feedbackFile}. Read it first, and answer each feedback under ## Answers in build.md."
            : null;
    }

    private JobRecord KeepDeniedCommands(JobRecord job, IEnumerable<RunResult> results)
    {
        List<string> commands = results.SelectMany(result => result.DeniedCalls).Select(call => call.Command).ToList();
        if (commands.TrueForAll(job.DeniedCommands.Contains))
        {
            return job;
        }

        JobRecord updated = JobStateMachine.RecordDenied(job, commands);
        _store.Save(updated);

        return updated;
    }

    private JobRecord Move(JobRecord job, JobMove move)
    {
        JobRecord moved = _machine.Apply(job, move);
        _store.Save(moved);

        return moved;
    }

    private string RoundFolder(JobRecord job)
    {
        string folder = Path.Combine(_store.GetJobFolder(job.Id), RoundFolderName(job.Round));
        Directory.CreateDirectory(folder);

        return folder;
    }

    private GateResult WriteGate(JobRecord job, GateOutcome outcome, string? reason, string log)
    {
        string word = outcome switch
        {
            GateOutcome.Passed => "passed",
            GateOutcome.Failed => "failed",
            _ => "environment failure",
        };
        string text = $"# Gate: {word}\n\n## Summary\n- {reason ?? "The checks passed, and the branch changes no protected path."}\n\n## Log\n\n```text\n{log}\n```\n";
        File.WriteAllText(Path.Combine(RoundFolder(job), GateFileName), text, new UTF8Encoding(false));

        return new GateResult(outcome, reason);
    }

    private void AppendQuestions(JobRecord job, string text)
    {
        _store.AppendText(job.Id, QuestionsFileName, text);
    }

    private void AppendRunLog(JobRecord job, string role, string model, RunResult result)
    {
        RunLogEntry entry = new()
        {
            At = DateTimeOffset.UtcNow,
            Agent = role,
            Model = model,
            Station = job.Station,
            Round = job.Round,
            Outcome = result.Outcome,
            ExitCode = result.ExitCode,
            SessionId = result.SessionId,
            DurationMilliseconds = result.DurationMilliseconds,
            InputTokens = result.InputTokens,
            OutputTokens = result.OutputTokens,
            CacheReadTokens = result.CacheReadTokens,
            CacheCreationTokens = result.CacheCreationTokens,
            EstimatedCostUsd = result.EstimatedCostUsd,
            DeniedCalls = result.DeniedCalls,
            Message = result.Outcome == RunOutcome.Succeeded ? null : result.Message,
        };

        string line = JsonSerializer.Serialize(entry, RunLogOptions) + "\n";
        lock (_fileLock)
        {
            _store.AppendText(job.Id, RunsFileName, line);
        }
    }

    private static string ReadChecksLog(ScriptResult checks)
    {
        return string.Join('\n', checks.Stdout.Trim(), checks.Stderr.Trim()).Trim();
    }

    private static string DescribeFailure(string role, RunResult result)
    {
        return $"The {role} run failed with exit code {result.ExitCode}: {result.Message}";
    }

    private static string FailedTwice(string role, string problem)
    {
        return $"The {role} failed twice. {problem}";
    }

    internal static string? ReadString(ScriptResult result, string name)
    {
        return result.Json is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
    }

    /// <summary>Returns the text under a <c>## heading</c>. The last line of an agent's file holds its result word, so it never belongs to the section.</summary>
    private static string ReadSection(string text, string heading, string fallback)
    {
        string[] lines = text.ReplaceLineEndings("\n").TrimEnd().Split('\n');
        int start = Array.FindIndex(lines, line => line.Trim().Equals("## " + heading, StringComparison.OrdinalIgnoreCase));
        if (start < 0)
        {
            return fallback;
        }

        int next = Array.FindIndex(lines, start + 1, line => line.StartsWith("## ", StringComparison.Ordinal));
        int end = next < 0 ? lines.Length - 1 : next;
        string section = string.Join('\n', lines[(start + 1)..Math.Max(start + 1, end)]).Trim();

        return section.Length == 0 ? fallback : section;
    }

    private sealed record AgentRun(RunResult Result, string Output);

    private sealed record SummaryRun(JobRecord Job, RunResult Result, string? Problem);
}

/// <summary>The paths a job changes, or why git could not tell.</summary>
public sealed record ChangedPathsResult(IReadOnlyList<string> Paths, string? Error);

/// <summary>Reads which paths a job's branch changes, and matches them with a client's path list: the protected or the security paths.</summary>
public static class ChangedPaths
{
    private const string MergeHead = "MERGE_HEAD";
    private const int GitFoundNoRevision = 1;

    /// <summary>Returns the paths that differ between the point where the branch left its target and the worktree as it stands: commits, uncommitted edits and new files. A target that moved adds nothing, and a rename lists both names. During an open merge, a tracked path counts only when it differs from both sides, so the files the target brings in stay out. A job's committed change that the merge leaves as it is counts again once the merge is finished.</summary>
    public static async Task<ChangedPathsResult> ReadAsync(string worktree, string target, CancellationToken cancellationToken = default)
    {
        (string mergeHead, string? mergeHeadError) = await Git.RunAsync(worktree, ["rev-parse", "--verify", "--quiet", MergeHead], cancellationToken, GitFoundNoRevision);
        if (mergeHeadError is not null)
        {
            return new ChangedPathsResult([], mergeHeadError);
        }

        (IEnumerable<string> tracked, string? trackedError) = mergeHead.Length > 0
            ? await ReadOpenMergeAsync(worktree, cancellationToken)
            : await ReadSinceTargetAsync(worktree, target, cancellationToken);
        if (trackedError is not null)
        {
            return new ChangedPathsResult([], trackedError);
        }

        (string created, string? createdError) = await Git.RunAsync(worktree, ["ls-files", "--others", "--exclude-standard", "-z"], cancellationToken);
        if (createdError is not null)
        {
            return new ChangedPathsResult([], createdError);
        }

        IEnumerable<string> paths = tracked.Concat(SplitPaths(created));

        return new ChangedPathsResult(paths.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList(), null);
    }

    private static async Task<(IEnumerable<string> Paths, string? Error)> ReadSinceTargetAsync(string worktree, string target, CancellationToken cancellationToken)
    {
        (string mergeBase, string? baseError) = await Git.ReadMergeBaseAsync(worktree, target, cancellationToken);

        return baseError is not null ? ([], baseError) : await ReadDiffAsync(worktree, mergeBase, cancellationToken);
    }

    private static async Task<(IEnumerable<string> Paths, string? Error)> ReadOpenMergeAsync(string worktree, CancellationToken cancellationToken)
    {
        (IEnumerable<string> fromHead, string? headError) = await ReadDiffAsync(worktree, "HEAD", cancellationToken);
        if (headError is not null)
        {
            return ([], headError);
        }

        (IEnumerable<string> fromMerge, string? mergeError) = await ReadDiffAsync(worktree, MergeHead, cancellationToken);

        return mergeError is not null ? ([], mergeError) : (fromHead.Intersect(fromMerge, StringComparer.OrdinalIgnoreCase), null);
    }

    private static async Task<(IEnumerable<string> Paths, string? Error)> ReadDiffAsync(string worktree, string revision, CancellationToken cancellationToken)
    {
        (string output, string? error) = await Git.RunAsync(worktree, ["diff", "--name-only", "--no-renames", "-z", revision], cancellationToken);

        return (SplitPaths(output), error);
    }

    private static string[] SplitPaths(string output)
    {
        return output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Tells whether a repo-relative path matches an entry of a path list. An entry that ends with a slash is a folder from the repo root, an entry with a slash inside is one exact path, and a plain name matches that file or folder name at any depth. A plain name may hold <c>*</c> for any characters, so <c>*.pem</c> matches every such file. Case does not count.</summary>
    public static bool MatchesAny(string path, IEnumerable<string> entries)
    {
        string normalized = path.Replace('\\', '/');
        string[] segments = normalized.Split('/');

        return entries.Any(entry =>
        {
            string name = entry.Replace('\\', '/');
            name = name.StartsWith("./", StringComparison.Ordinal) ? name[2..] : name;
            if (name.EndsWith('/'))
            {
                return normalized.StartsWith(name, StringComparison.OrdinalIgnoreCase);
            }

            return name.Contains('/')
                ? normalized.Equals(name, StringComparison.OrdinalIgnoreCase)
                : segments.Any(segment => FileSystemName.MatchesSimpleExpression(name, segment, ignoreCase: true));
        });
    }

    /// <summary>Returns the changed paths that are protected and that he did not allow for this job. An allowed path counts only as that exact path. Case does not count.</summary>
    public static List<string> ProtectedNotAllowed(IEnumerable<string> changedPaths, IEnumerable<string> protectedPaths, IEnumerable<string> allowedPaths)
    {
        HashSet<string> allowed = new(allowedPaths.Select(path => path.Replace('\\', '/')), StringComparer.OrdinalIgnoreCase);

        return changedPaths.Where(path => MatchesAny(path, protectedPaths) && !allowed.Contains(path.Replace('\\', '/'))).ToList();
    }
}
