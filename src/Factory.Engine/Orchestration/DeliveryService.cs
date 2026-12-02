using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Factory.Engine.Clients;
using Factory.Engine.Jobs;
using Factory.Engine.Runs;

namespace Factory.Engine.Orchestration;

/// <summary>The engine refuses a You action for a reason outside the job's state. The job stays where it stands, and the message says what to do.</summary>
public sealed class JobActionRefusedException(string message) : InvalidOperationException(message);

/// <summary>Carries out his actions at the You station and everything up to the end of a job: the delivery, the state of the open change, the findings run, the cleanup and the release of blocked jobs.</summary>
/// <remarks>The short actions only move the job, so the board can answer at once: the host then calls <see cref="DeliverAsync"/> for each job in <see cref="GetPendingDeliveries"/>, and on its interval <see cref="PollAsync"/> and <see cref="WrapUpAsync"/> for each job in <see cref="GetPendingWrapUps"/>. Merged accepts only the release move of <see cref="ReleaseService"/>, so the steps after a merge stay outside the state machine: a marker file in the job folder records each finished step, and <see cref="WrapUpAsync"/> repeats whatever has no marker yet. The findings run comes first, because the client's cleanup reads the list it writes.</remarks>
public sealed class DeliveryService
{
    public const string FeedbackFileName = "feedback.md";

    /// <summary>Holds the images of his feedback. The name starts like the numbered feedback folders, but it holds no old evidence.</summary>
    public const string FeedbackImagesFolderName = "feedback-images";

    public const int MaxFeedbackImages = 10;
    public const int MaxFeedbackImageBytes = 10 * BytesPerMegabyte;
    public const string FindingsFileName = "findings.md";
    public const string FindingsWriterRole = "findings-writer";

    /// <summary>Exists when the findings run has ended, and says how. A job without it still owes its findings run.</summary>
    public const string FindingsRunFileName = "findings-run.md";

    /// <summary>Exists when the client's cleanup script has succeeded for the job.</summary>
    public const string CleanupFileName = "cleanup.md";

    private const string RetryFolderPrefix = "retry-";
    /// <summary>Each Feedback moves the rounds of the pass before it into <c>feedback-&lt;n&gt;</c>, numbered from 1.</summary>
    public const string FeedbackFolderPrefix = "feedback-";
    private const string RoundFolderPattern = "round-*";
    private const string MergedState = "merged";
    private const string ClosedState = "closed";
    private const string OpenState = "open";
    private const int BytesPerMegabyte = 1024 * 1024;
    private const int ShortShaLength = 7;

    /// <summary>How long a job with a merge sent waits for the code host to show the change merged, before it waits for his merge again.</summary>
    private static readonly TimeSpan MergeConfirmLimit = TimeSpan.FromHours(1);

    /// <summary>What a restarted job keeps. Everything else belongs to the earlier attempt.</summary>
    private static readonly string[] FilesKeptOnRetry = [JobStore.JobFileName, JobStore.TicketFileName, StationRunner.RunsFileName, JobTimeline.FileName];

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegSignature = [0xFF, 0xD8, 0xFF];

    private readonly JobStore _store;
    private readonly JobStateMachine _machine;
    private readonly StationRunner _station;
    private readonly Func<string, DeliverStep, CancellationToken, Task<ScriptResult>> _deliver;
    private readonly Func<string, CancellationToken, Task<ScriptResult>> _changeState;
    private readonly Func<string, CancellationToken, Task<ScriptResult>> _cleanup;
    private readonly Func<CancellationToken, Task<bool>> _releaseBlockedJobs;
    private readonly Func<string, CancellationToken, Task> _stopJobActions;
    private readonly Func<string, bool> _isJobActionStarting;
    private readonly Func<string, CancellationToken, Task> _stopJobActionsBeforeMerge;
    private readonly Lock _moveLock = new();
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _busyJobs = new();
    private readonly ConcurrentDictionary<string, bool> _targetMoved = new();
    private readonly ConcurrentDictionary<string, bool> _branchMoved = new();
    private readonly ConcurrentDictionary<string, string> _jobProblems = new();

    /// <param name="store">The job folders.</param>
    /// <param name="machine">Decides every move.</param>
    /// <param name="station">Runs the gate and the findings writer.</param>
    /// <param name="deliver">Calls the client's deliver script. Pass <c>ClientScripts.DeliverAsync</c>.</param>
    /// <param name="changeState">Calls the client's change-state script. Pass <c>ClientScripts.ChangeStateAsync</c>.</param>
    /// <param name="cleanup">Calls the client's cleanup script. Pass <c>ClientScripts.CleanupAsync</c>.</param>
    /// <param name="releaseBlockedJobs">Asks the tickets again, so a job that waited on the merged ticket starts now. Pass <c>QueueService.PollAsync</c>.</param>
    /// <param name="stopJobActions">Stops the client job actions of a job that moved on. Pass <c>JobActionService.StopIfJobMovedOnAsync</c>.</param>
    /// <param name="isJobActionStarting">Tells whether a job action still starts, so Merge, Post, Keep local and Reject wait. Pass <c>JobActionService.IsStarting</c>.</param>
    /// <param name="stopJobActionsBeforeMerge">Stops every job action of a job that stays at Deliver, and refuses while one starts. Pass <c>JobActionService.StopForJobAsync</c>.</param>
    public DeliveryService(
        JobStore store,
        JobStateMachine machine,
        StationRunner station,
        Func<string, DeliverStep, CancellationToken, Task<ScriptResult>> deliver,
        Func<string, CancellationToken, Task<ScriptResult>> changeState,
        Func<string, CancellationToken, Task<ScriptResult>> cleanup,
        Func<CancellationToken, Task<bool>> releaseBlockedJobs,
        Func<string, CancellationToken, Task> stopJobActions,
        Func<string, bool> isJobActionStarting,
        Func<string, CancellationToken, Task> stopJobActionsBeforeMerge)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(station);
        ArgumentNullException.ThrowIfNull(deliver);
        ArgumentNullException.ThrowIfNull(changeState);
        ArgumentNullException.ThrowIfNull(cleanup);
        ArgumentNullException.ThrowIfNull(releaseBlockedJobs);
        ArgumentNullException.ThrowIfNull(stopJobActions);
        ArgumentNullException.ThrowIfNull(isJobActionStarting);
        ArgumentNullException.ThrowIfNull(stopJobActionsBeforeMerge);
        _store = store;
        _machine = machine;
        _station = station;
        _deliver = deliver;
        _changeState = changeState;
        _cleanup = cleanup;
        _releaseBlockedJobs = releaseBlockedJobs;
        _stopJobActions = stopJobActions;
        _isJobActionStarting = isJobActionStarting;
        _stopJobActionsBeforeMerge = stopJobActionsBeforeMerge;
    }

    /// <summary>What the last poll could not do per job: a change state it could not read, a findings run that waits for a usage limit, a cleanup that failed. The engine keeps trying, and the board shows the text on the job's card.</summary>
    public IReadOnlyDictionary<string, string> JobProblems => _jobProblems;

    /// <summary>Tells whether the target branch moved past the job's open change, as the last poll read it. The board marks the job and offers Resync. A restart forgets it until the next poll.</summary>
    public bool IsTargetMoved(string jobId)
    {
        return _targetMoved.TryGetValue(jobId, out bool moved) && moved;
    }

    /// <summary>Tells whether commits came into the job branch from outside the factory, as the last poll read it. The board marks the job and offers Take branch head. A restart forgets it until the next poll.</summary>
    public bool IsBranchMoved(string jobId)
    {
        return _branchMoved.TryGetValue(jobId, out bool moved) && moved;
    }

    /// <summary>Takes his Post, from You or from the local shelf: the job moves to Deliver. Its one commit, push and change follow in <see cref="DeliverAsync"/>. The move stops a running job action before the delivery touches the worktree.</summary>
    /// <exception cref="IllegalJobMoveException">The job waits neither at You nor on the local shelf.</exception>
    /// <exception cref="JobActionRefusedException">The job has no usable delivery text, so You could not show what would go out, or a job action still starts. The worktree changed since the last passed gate, or git could not tell. Feedback or Reject stay open.</exception>
    public async Task<JobRecord> PostAsync(string jobId, CancellationToken cancellationToken = default)
    {
        RefuseWhileTestingStarts(jobId, "Post");
        JobRecord job = LoadJob(jobId);
        _machine.Apply(job, new JobMove.Post());
        string deliveryFile = Path.Combine(_store.GetJobFolder(jobId), StationRunner.DeliveryFileName);
        if (!File.Exists(deliveryFile) || !StationRunner.HasDeliveryFields(deliveryFile))
        {
            throw new JobActionRefusedException($"The job has no usable {StationRunner.DeliveryFileName}, so nothing can go out. Use Feedback for another round, or Reject.");
        }

        await RefuseChangeSinceGateAsync(job, cancellationToken);

        return Move(jobId, new JobMove.Post());
    }

    /// <summary>A change since the last passed gate refuses the Post once. The refusal stores the new fingerprint, so his second Post delivers the change. A job with no fingerprint gets no check.</summary>
    private async Task RefuseChangeSinceGateAsync(JobRecord job, CancellationToken cancellationToken)
    {
        if (job.GateFingerprint is null || job.WorktreeFolder is null)
        {
            return;
        }

        FingerprintCheck check = await WorktreeFingerprint.CompareAsync(job.WorktreeFolder, job.GateFingerprint, cancellationToken);
        if (check.Error is not null)
        {
            throw new JobActionRefusedException($"The engine could not take the worktree's fingerprint, so it cannot tell what changed since the review: {check.Error}");
        }

        if (check.Difference is not null)
        {
            RecordFingerprint(job.Id, check.Fingerprint);

            throw new JobActionRefusedException($"The worktree changed after the gate and the review: {check.Difference}. Post again to deliver these changes.");
        }
    }

    /// <summary>Stores his feedback and its images for the builder and returns the job to Build with a fresh round budget, from You or from Deliver. An open change stays open, and the next delivery updates it. The round folders of the earlier budget move to a <c>feedback-n</c> folder, so their evidence cannot pass for the new rounds'. The images stay where they are, because <c>feedback.md</c> keeps listing them.</summary>
    /// <param name="jobId">The job.</param>
    /// <param name="feedback">His text. It may stay blank when images come with it.</param>
    /// <param name="images">The content of each image he pasted.</param>
    /// <exception cref="IllegalJobMoveException">The job waits neither at You nor at Deliver with no delivery to run.</exception>
    /// <exception cref="JobActionRefusedException">An image is no PNG or JPEG file, the images break a limit, or his merge already went through. Nothing is stored, and the job stays where it is.</exception>
    public JobRecord Feedback(string jobId, string? feedback, IReadOnlyList<byte[]>? images = null)
    {
        images ??= [];
        if (images.Count == 0)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(feedback);
        }

        string[] extensions = CheckImages(images);
        lock (_moveLock)
        {
            JobRecord job = LoadJob(jobId);
            RefuseWhileMergeSent(job);
            JobRecord moved = _machine.Apply(job, new JobMove.Feedback());
            string jobFolder = _store.GetJobFolder(jobId);
            List<string> imagePaths = StoreImages(jobFolder, images, extensions);
            File.AppendAllText(Path.Combine(jobFolder, FeedbackFileName), FormatFeedback(feedback, imagePaths), new UTF8Encoding(false));
            ArchiveRounds(jobId);
            _store.Save(moved);

            return moved;
        }
    }

    /// <summary>Ends the job at You or on the local shelf and removes its worktree. It writes nothing to the tracker or the code host. A cleanup that fails stays in <see cref="JobProblems"/>, and the job stays in <see cref="GetPendingWrapUps"/>.</summary>
    /// <exception cref="IllegalJobMoveException">The job does not wait at You.</exception>
    /// <exception cref="JobActionRefusedException">The job still has an open change, which Reject may not touch and must not leave behind without a job. He closes it first, and the job stays at You. Or a job action still starts.</exception>
    public async Task<JobRecord> RejectAsync(string jobId, CancellationToken cancellationToken = default)
    {
        RefuseWhileTestingStarts(jobId, "Reject");
        JobRecord job = LoadJob(jobId);
        if (job.Station == Station.You && JobStateMachine.HasOpenChange(job))
        {
            throw new JobActionRefusedException($"The change at {job.ChangeUrl} is still open. Close it first. The job stays at You, and Reject then works.");
        }

        JobRecord rejected = Move(jobId, new JobMove.Reject());
        _targetMoved.TryRemove(jobId, out _);
        _branchMoved.TryRemove(jobId, out _);
        if (!_busyJobs.TryAdd(jobId, 0))
        {
            return rejected;
        }

        try
        {
            await RunWrapUpAsync(rejected, cancellationToken);
        }
        finally
        {
            _busyJobs.TryRemove(jobId, out _);
        }

        return rejected;
    }

    /// <summary>Restarts a rejected job from the Queue station. The files of the earlier attempt move to a <c>retry-n</c> folder, so its feedback and answers cannot steer the new attempt.</summary>
    /// <exception cref="IllegalJobMoveException">The job is not rejected.</exception>
    /// <exception cref="JobActionRefusedException">The worktree of the earlier attempt is still there, because the cleanup failed or is running.</exception>
    public async Task<JobRecord> RetryAsync(string jobId, CancellationToken cancellationToken = default)
    {
        if (!_busyJobs.TryAdd(jobId, 0))
        {
            throw new JobActionRefusedException($"Job {jobId} is still busy. Try again in a moment.");
        }

        try
        {
            JobRecord job = LoadJob(jobId);
            _machine.Apply(job, new JobMove.Retry());
            await RunWrapUpAsync(job, cancellationToken);
            if (!File.Exists(MarkerPath(jobId, CleanupFileName)))
            {
                throw new JobActionRefusedException($"The cleanup of job {jobId} failed, so its old worktree is still there: {_jobProblems.GetValueOrDefault(jobId)}");
            }

            lock (_moveLock)
            {
                JobRecord moved = _machine.Apply(LoadJob(jobId), new JobMove.Retry());
                ArchiveAttempt(jobId);
                _store.Save(moved);
                _jobProblems.TryRemove(jobId, out _);

                return moved;
            }
        }
        finally
        {
            _busyJobs.TryRemove(jobId, out _);
        }
    }

    /// <summary>Takes his Keep local: the finished job moves to the local shelf with its worktree, branch and proofs. Nothing reaches the code host until <see cref="Post"/>.</summary>
    /// <exception cref="IllegalJobMoveException">The job does not wait at You, or it is kept local already.</exception>
    /// <exception cref="JobActionRefusedException">A job action still starts.</exception>
    public JobRecord KeepLocal(string jobId)
    {
        RefuseWhileTestingStarts(jobId, "Keep local");

        return Move(jobId, new JobMove.KeepLocal());
    }

    /// <summary>Takes his allowance for the protected paths the job's diff changes now, at You or on the local shelf. The gate then lets these exact paths pass for this job.</summary>
    /// <exception cref="IllegalJobMoveException">The job does not wait at You.</exception>
    /// <exception cref="InvalidOperationException">The job has no worktree yet.</exception>
    /// <exception cref="JobActionRefusedException">The engine could not read the diff, or the diff changes no protected path that waits for his allowance.</exception>
    public async Task<JobRecord> AllowProtectedPathsAsync(string jobId, CancellationToken cancellationToken = default)
    {
        ChangedPathsResult protectedChanges = await _station.ReadProtectedChangesAsync(LoadJob(jobId), cancellationToken);
        if (protectedChanges.Error is not null)
        {
            throw new JobActionRefusedException($"The engine could not read the job's diff: {protectedChanges.Error}");
        }

        if (protectedChanges.Paths.Count == 0)
        {
            throw new JobActionRefusedException("The job's diff changes no protected path that waits for your allowance.");
        }

        return Move(jobId, new JobMove.AllowProtectedPaths(protectedChanges.Paths));
    }

    /// <summary>A starting job action would outlive a move that should stop it, so Post, Keep local and Reject wait until it has started.</summary>
    private void RefuseWhileTestingStarts(string jobId, string decision)
    {
        if (_isJobActionStarting(jobId))
        {
            throw new JobActionRefusedException($"Testing of job {jobId} is still starting. Wait until it has started, then {decision} again.");
        }
    }

    /// <summary>A merge that went through waits for the code host, so Merge and Send back would act on a change that is gone.</summary>
    private static void RefuseWhileMergeSent(JobRecord job)
    {
        if (job.MergeSentAt is not null)
        {
            throw new JobActionRefusedException("The merge already went through. The board moves the job when the code host confirms.");
        }
    }

    /// <summary>Takes his Back to review: the job on the local shelf waits at You again.</summary>
    /// <exception cref="IllegalJobMoveException">The job is not kept local.</exception>
    public JobRecord BackToReview(string jobId)
    {
        return Move(jobId, new JobMove.BackToReview());
    }

    /// <summary>Takes his Resync: the open change gets the same three calls as a Post, in <see cref="DeliverAsync"/>.</summary>
    /// <exception cref="IllegalJobMoveException">The job has no open change at Deliver, or a delivery is already pending.</exception>
    public JobRecord Resync(string jobId)
    {
        return Move(jobId, new JobMove.Resync());
    }

    /// <summary>Tells whether the job's open change waits for his merge: it stands at Deliver with a next step, no delivery is pending, and no merge was sent.</summary>
    public static bool WaitsForMerge(JobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);

        return job is { Station: Station.Deliver, ParkedFor: null, IsRejected: false, IsDeliveryPending: false, ChangeUrl: not null, ChangeNextStep: not null, MergeSentAt: null };
    }

    /// <summary>Takes his Merge click: the job's running actions stop, then the client's merge script runs the merge command of the job's open change. A merge that went through marks the job, and the change state is read at once. The job moves to Merged when the code host confirms, at once or at a later poll.</summary>
    /// <param name="jobId">The job.</param>
    /// <param name="merge">Calls the client's merge script. Pass <c>ClientScripts.MergeAsync</c>.</param>
    /// <param name="cancellationToken">Ends the script.</param>
    /// <exception cref="JobActionRefusedException">The job does not wait for his merge, the merge already went through, another step holds it, or the script refused or failed. The message says why.</exception>
    public async Task<JobRecord> MergeAsync(string jobId, Func<string, CancellationToken, Task<ScriptResult>> merge, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(merge);
        if (!_busyJobs.TryAdd(jobId, 0))
        {
            throw new JobActionRefusedException($"Job {jobId} is busy at this moment. Try Merge again in a moment.");
        }

        try
        {
            JobRecord job = LoadJob(jobId);
            RefuseWhileMergeSent(job);
            if (!WaitsForMerge(job))
            {
                throw new JobActionRefusedException($"Job {jobId} does not wait for a merge, so Merge does nothing.");
            }

            await _stopJobActionsBeforeMerge(jobId, cancellationToken);

            ScriptResult result = await merge(_store.GetJobFolder(jobId), cancellationToken);
            if (result.Outcome != ScriptOutcome.Success)
            {
                throw new JobActionRefusedException($"The merge did not happen. The merge script ended with exit code {result.ExitCode}: {result.Stderr.Trim()}");
            }

            JobRecord marked = Move(jobId, new JobMove.MergeSent(DateTimeOffset.UtcNow));
            try
            {
                await ReadChangeAsync(marked, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _jobProblems[jobId] = ex.Message;
            }

            return LoadJob(jobId);
        }
        finally
        {
            _busyJobs.TryRemove(jobId, out _);
        }
    }

    /// <summary>Takes his Take branch head click: the job's running actions stop, then the deliver script's Take step fetches the commits that came into the job branch from outside the factory. The job returns to You with those commits in its reason, so he reviews them before his next Post delivers them. The job stores the worktree's new fingerprint, so that Post goes through.</summary>
    /// <exception cref="JobActionRefusedException">The job has no open change at Deliver, the merge already went through, another step holds it, or the script refused or failed. The message says why, and the job stays at Deliver.</exception>
    public async Task<JobRecord> TakeBranchHeadAsync(string jobId, CancellationToken cancellationToken = default)
    {
        if (!_busyJobs.TryAdd(jobId, 0))
        {
            throw new JobActionRefusedException($"Job {jobId} is busy at this moment. Try Take branch head again in a moment.");
        }

        try
        {
            JobRecord job = LoadJob(jobId);
            RefuseWhileMergeSent(job);
            if (!JobStateMachine.IsDelivered(job) || job.ChangeUrl is null)
            {
                throw new JobActionRefusedException($"Job {jobId} has no delivered open change, so Take branch head does nothing.");
            }

            await _stopJobActionsBeforeMerge(jobId, cancellationToken);

            ScriptResult take = await _deliver(_store.GetJobFolder(jobId), DeliverStep.Take, cancellationToken);
            if (take.Outcome != ScriptOutcome.Success)
            {
                throw new JobActionRefusedException(DescribeTakeRefusal(take));
            }

            // He reviews the taken commits at You, so they must not refuse his next Post. A fingerprint git cannot take means no check.
            string worktree = job.WorktreeFolder ?? throw new InvalidOperationException($"Job {jobId} has no worktree.");
            FingerprintResult fingerprint = await WorktreeFingerprint.TakeAsync(worktree, cancellationToken);
            JobRecord moved = MoveWithFingerprint(jobId, new JobMove.BranchTaken(DescribeTakenCommits(take)), fingerprint.Error is null ? fingerprint.Fingerprint : null);
            _branchMoved.TryRemove(jobId, out _);

            return moved;
        }
        finally
        {
            _busyJobs.TryRemove(jobId, out _);
        }
    }

    /// <summary>Returns the jobs that wait for <see cref="DeliverAsync"/>, also after a restart.</summary>
    public IReadOnlyList<JobRecord> GetPendingDeliveries()
    {
        return _store.LoadAll().Where(job => job is { Station: Station.Deliver, ParkedFor: null, IsDeliveryPending: true }).ToList();
    }

    /// <summary>Runs a pending delivery: Sync, gate, Publish. Any other job returns as it is, also one that <see cref="PollAsync"/> holds at this moment. Cancelling throws, the job stays pending, and the steps repeat safely after a restart.</summary>
    public async Task<JobRecord> DeliverAsync(string jobId, CancellationToken cancellationToken = default)
    {
        if (!_busyJobs.TryAdd(jobId, 0))
        {
            return LoadJob(jobId);
        }

        try
        {
            JobRecord job = LoadJob(jobId);

            return job is { Station: Station.Deliver, ParkedFor: null, IsDeliveryPending: true }
                ? await RunDeliveryAsync(job, cancellationToken)
                : job;
        }
        finally
        {
            _busyJobs.TryRemove(jobId, out _);
        }
    }

    /// <summary>Returns the merged and rejected jobs that still owe a step, also after a restart. The host starts <see cref="WrapUpAsync"/> for each.</summary>
    public IReadOnlyList<JobRecord> GetPendingWrapUps()
    {
        return _store.LoadAll().Where(job => (job.Station == Station.Merged || job.IsRejected) && !File.Exists(MarkerPath(job.Id, CleanupFileName))).ToList();
    }

    /// <summary>Runs the steps a merged or rejected job still owes. It can take as long as a findings run, so the host tracks it as work and never awaits it in its loop. Any other job returns as it is, also one held at this moment. A problem goes to <see cref="JobProblems"/>.</summary>
    public async Task WrapUpAsync(string jobId, CancellationToken cancellationToken = default)
    {
        if (!_busyJobs.TryAdd(jobId, 0))
        {
            return;
        }

        try
        {
            JobRecord job = LoadJob(jobId);
            if (job.Station == Station.Merged || job.IsRejected)
            {
                await RunWrapUpAsync(job, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _jobProblems[jobId] = ex.Message;
        }
        finally
        {
            _busyJobs.TryRemove(jobId, out _);
        }
    }

    /// <summary>Reads the state of each open change and moves merged and closed ones. A problem with one job goes to <see cref="JobProblems"/> and leaves the others alone.</summary>
    /// <param name="busyJobs">The jobs a station runner holds at this moment. The poll skips them, because that runner would overwrite any move, and it reads them again once they stop.</param>
    /// <param name="cancellationToken">Ends the poll.</param>
    public async Task PollAsync(IReadOnlySet<string> busyJobs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(busyJobs);
        await _pollGate.WaitAsync(cancellationToken);
        try
        {
            foreach (JobRecord job in _store.LoadAll())
            {
                if (!busyJobs.Contains(job.Id) && _busyJobs.TryAdd(job.Id, 0))
                {
                    await PollJobAsync(job, cancellationToken);
                }
            }
        }
        finally
        {
            _pollGate.Release();
        }
    }

    private async Task PollJobAsync(JobRecord job, CancellationToken cancellationToken)
    {
        try
        {
            if (JobStateMachine.HasOpenChange(job))
            {
                await ReadChangeAsync(job, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _jobProblems[job.Id] = ex.Message;
        }
        finally
        {
            _busyJobs.TryRemove(job.Id, out _);
        }
    }

    /// <summary>A merge or a close counts wherever the job stands, because he acts in the code host whatever the engine does. A read that fails keeps the job as it is until the next poll.</summary>
    private async Task ReadChangeAsync(JobRecord job, CancellationToken cancellationToken)
    {
        ChangeReading reading = ParseChangeState(await _changeState(_store.GetJobFolder(job.Id), cancellationToken));
        if (reading.Problem is not null)
        {
            _jobProblems[job.Id] = reading.Problem;

            return;
        }

        _jobProblems.TryRemove(job.Id, out _);
        _targetMoved[job.Id] = reading.TargetMoved;
        _branchMoved[job.Id] = reading.BranchMoved;
        ApplyChangeState(job, reading.State);
    }

    /// <summary>A change still open long after his merge lost the merge in the code host, for example a failed pipeline under auto-merge, so the job waits for his merge again.</summary>
    private JobRecord ApplyChangeState(JobRecord job, string state)
    {
        if (state == OpenState)
        {
            return job.MergeSentAt + MergeConfirmLimit < DateTimeOffset.UtcNow
                ? Move(job.Id, new JobMove.MergeUnconfirmed($"The code host still shows the change open {MergeConfirmLimit.TotalMinutes:0} minutes after Merge. Check it, then Merge again."))
                : job;
        }

        _targetMoved.TryRemove(job.Id, out _);
        _branchMoved.TryRemove(job.Id, out _);

        return state == MergedState
            ? Move(job.Id, new JobMove.ChangeMerged())
            : Move(job.Id, new JobMove.ChangeClosed("The change was closed without a merge."));
    }

    /// <summary>An open change comes first: when he merged or closed it after he asked for this delivery, nothing goes out.</summary>
    private async Task<JobRecord> RunDeliveryAsync(JobRecord job, CancellationToken cancellationToken)
    {
        string jobFolder = _store.GetJobFolder(job.Id);
        if (job.ChangeUrl is not null)
        {
            ChangeReading reading = ParseChangeState(await _changeState(jobFolder, cancellationToken));
            if (reading.Problem is not null)
            {
                return Move(job.Id, new JobMove.Park(ParkReason.Environment, reading.Problem));
            }

            if (reading.State != OpenState)
            {
                return ApplyChangeState(job, reading.State);
            }
        }

        ScriptResult sync = await _deliver(jobFolder, DeliverStep.Sync, cancellationToken);
        switch (sync.Outcome)
        {
            case ScriptOutcome.Failure:
                return FailRound(job, DescribeSyncFailure(sync));
            case ScriptOutcome.EnvironmentFailure:
                return Move(job.Id, new JobMove.Park(ParkReason.Environment, $"The deliver script's Sync step could not run (exit code {sync.ExitCode}): {sync.Stderr.Trim()}"));
        }

        GateResult gate = await _station.RunGateAsync(job, cancellationToken);
        switch (gate.Outcome)
        {
            case GateOutcome.Failed:
                return FailRound(job, gate.Reason!);
            case GateOutcome.EnvironmentFailure:
                return Move(job.Id, new JobMove.Park(ParkReason.Environment, gate.Reason!));
        }

        RecordFingerprint(job.Id, gate.Fingerprint);

        return await PublishAsync(job, jobFolder, cancellationToken);
    }

    /// <summary>A failed delivery round clears the fingerprint. A failed gate proves nothing, and a failed Sync can leave the target's files in the worktree.</summary>
    private JobRecord FailRound(JobRecord job, string reason)
    {
        JobRecord moved = MoveWithFingerprint(job.Id, new JobMove.FailRound(reason), null);
        _station.WriteFailReason(job, reason);

        return moved;
    }

    /// <summary>The builder cannot fix a push or a code host that refuses, so a failed Publish parks the job, whatever the exit code, and uses no round.</summary>
    private async Task<JobRecord> PublishAsync(JobRecord job, string jobFolder, CancellationToken cancellationToken)
    {
        ScriptResult publish = await _deliver(jobFolder, DeliverStep.Publish, cancellationToken);
        if (publish.Outcome != ScriptOutcome.Success)
        {
            return Move(job.Id, new JobMove.Park(ParkReason.Environment, $"The deliver script's Publish step failed with exit code {publish.ExitCode}: {publish.Stderr.Trim()}"));
        }

        string? url = StationRunner.ReadString(publish, "url");
        string? nextStep = StationRunner.ReadString(publish, "nextStep");
        if (url is null || nextStep is null)
        {
            return Move(job.Id, new JobMove.Park(ParkReason.Environment, $"The deliver script's Publish step must print 'url' and 'nextStep'. It printed: {publish.Stdout.Trim()}"));
        }

        _targetMoved.TryRemove(job.Id, out _);
        _branchMoved.TryRemove(job.Id, out _);

        return Move(job.Id, new JobMove.ChangeOpened(url, nextStep));
    }

    /// <summary>Runs what a merged or rejected job still owes. A finished step never repeats. Only a merged job gets a findings run, and only its end frees the jobs that wait on it. A job action stops first, because the cleanup removes the worktree it runs on.</summary>
    private async Task RunWrapUpAsync(JobRecord job, CancellationToken cancellationToken)
    {
        await _stopJobActions(job.Id, cancellationToken);
        if (File.Exists(MarkerPath(job.Id, CleanupFileName)))
        {
            return;
        }

        if (job.Station == Station.Merged && !File.Exists(MarkerPath(job.Id, FindingsRunFileName)) && !await RunFindingsAsync(job, cancellationToken))
        {
            return;
        }

        ScriptResult cleanup = await _cleanup(_store.GetJobFolder(job.Id), cancellationToken);
        if (cleanup.Outcome != ScriptOutcome.Success)
        {
            _jobProblems[job.Id] = $"The cleanup script failed with exit code {cleanup.ExitCode}: {cleanup.Stderr.Trim()}";

            return;
        }

        WriteMarker(job.Id, CleanupFileName, "The client's cleanup script removed the job's worktree.");
        _jobProblems.TryRemove(job.Id, out _);
        if (job.Station == Station.Merged)
        {
            await _releaseBlockedJobs(cancellationToken);
        }
    }

    /// <summary>Returns false when the run pauses for a usage limit or a login failure, so the next wrap-up runs it again and the job stays at Merged. Any other end is final, because the merge stands whatever the findings say, and the marker file keeps the problem visible.</summary>
    private async Task<bool> RunFindingsAsync(JobRecord job, CancellationToken cancellationToken)
    {
        string outputFile = Path.Combine(_store.GetJobFolder(job.Id), FindingsFileName);
        (_, RunResult result, string output) = await _station.RunRoleAsync(job, FindingsWriterRole, outputFile, cancellationToken);
        if (result.PausesJob)
        {
            _jobProblems[job.Id] = $"The findings run waits for a usage limit or a login: {result.Message}";

            return false;
        }

        string outcome;
        if (result.Outcome != RunOutcome.Succeeded)
        {
            outcome = $"The {FindingsWriterRole} run failed with exit code {result.ExitCode}: {result.Message}";
        }
        else if (AgentOutcome.ParseSpec(output).Result != SpecResult.Ready)
        {
            outcome = $"The {FindingsWriterRole} wrote no result word in {FindingsFileName}.";
        }
        else
        {
            outcome = $"The {FindingsWriterRole} finished. See {FindingsFileName}.";
        }

        WriteMarker(job.Id, FindingsRunFileName, outcome);

        return true;
    }

    private static string DescribeSyncFailure(ScriptResult sync)
    {
        if (sync.Json is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("conflicts", out JsonElement list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0)
        {
            return $"Bringing in the target branch conflicts in: {string.Join(", ", list.EnumerateArray().Select(item => item.ToString()))}.";
        }

        return $"The deliver script's Sync step failed: {sync.Stderr.Trim()}";
    }

    private static string DescribeTakeRefusal(ScriptResult take)
    {
        string message = $"The job branch head was not taken. The deliver script's Take step ended with exit code {take.ExitCode}: {take.Stderr.Trim()}";
        if (take.Json is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("conflicts", out JsonElement list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0)
        {
            message += $" Conflicts in: {string.Join(", ", list.EnumerateArray().Select(item => item.ToString()))}.";
        }

        return message;
    }

    /// <summary>Names each taken commit by its short sha and its subject, so You shows what came in.</summary>
    private static string DescribeTakenCommits(ScriptResult take)
    {
        const string Intro = "Commits came into the job branch from outside the factory";
        const string Request = "Review them, then Post.";
        List<string> commits = [];
        if (take.Json is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("commits", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement commit in list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object))
            {
                string sha = commit.TryGetProperty("sha", out JsonElement shaValue) ? shaValue.ToString() : string.Empty;
                string subject = commit.TryGetProperty("subject", out JsonElement subjectValue) ? subjectValue.ToString() : string.Empty;
                commits.Add($"{sha[..Math.Min(ShortShaLength, sha.Length)]} {subject}".Trim());
            }
        }

        return commits.Count == 0 ? $"{Intro}. {Request}" : $"{Intro}: {string.Join("; ", commits)}. {Request}";
    }

    private static ChangeReading ParseChangeState(ScriptResult result)
    {
        if (result.Outcome != ScriptOutcome.Success)
        {
            return ChangeReading.Failed($"The change-state script failed with exit code {result.ExitCode}: {result.Stderr.Trim()}");
        }

        string? state = StationRunner.ReadString(result, "state");
        if (state is not (OpenState or MergedState or ClosedState))
        {
            return ChangeReading.Failed($"The change-state script must print 'state' as {OpenState}, {MergedState} or {ClosedState}. It printed: {result.Stdout.Trim()}");
        }

        bool targetMoved = result.Json!.Value.TryGetProperty("targetMoved", out JsonElement moved) && moved.ValueKind == JsonValueKind.True;
        bool branchMoved = result.Json.Value.TryGetProperty("branchMoved", out JsonElement branch) && branch.ValueKind == JsonValueKind.True;

        return new ChangeReading(state, targetMoved, branchMoved, null);
    }

    /// <summary>Checks every image before anything is stored, and returns the file extension of each.</summary>
    private static string[] CheckImages(IReadOnlyList<byte[]> images)
    {
        if (images.Count > MaxFeedbackImages)
        {
            throw new JobActionRefusedException($"Feedback takes at most {MaxFeedbackImages} images, and this one holds {images.Count}. Remove some and send it again.");
        }

        string[] extensions = new string[images.Count];
        for (int index = 0; index < images.Count; index++)
        {
            if (images[index].Length > MaxFeedbackImageBytes)
            {
                throw new JobActionRefusedException($"Image {index + 1} holds {images[index].Length} bytes, and feedback takes at most {MaxFeedbackImageBytes / BytesPerMegabyte} MB per image. Remove it and send the feedback again.");
            }

            extensions[index] = ImageExtension(images[index]) ?? throw new JobActionRefusedException($"Image {index + 1} is no PNG or JPEG file, and feedback takes only those two types. Remove it and send the feedback again.");
        }

        return extensions;
    }

    private static string? ImageExtension(byte[] image)
    {
        if (image.AsSpan().StartsWith(PngSignature))
        {
            return ".png";
        }

        return image.AsSpan().StartsWith(JpegSignature) ? ".jpg" : null;
    }

    /// <summary>Stores each image under a generated name, and returns the absolute paths in the same order.</summary>
    private static List<string> StoreImages(string jobFolder, IReadOnlyList<byte[]> images, string[] extensions)
    {
        List<string> paths = [];
        if (images.Count == 0)
        {
            return paths;
        }

        string folder = Path.GetFullPath(Path.Combine(jobFolder, FeedbackImagesFolderName));
        Directory.CreateDirectory(folder);
        for (int index = 0; index < images.Count; index++)
        {
            string path = Path.Combine(folder, $"image-{Guid.NewGuid():N}{extensions[index]}");
            File.WriteAllBytes(path, images[index]);
            paths.Add(path);
        }

        return paths;
    }

    private static string FormatFeedback(string? feedback, List<string> imagePaths)
    {
        StringBuilder text = new($"## Feedback at {DateTimeOffset.UtcNow:u}\n\n");
        if (!string.IsNullOrWhiteSpace(feedback))
        {
            text.Append($"{feedback.Trim()}\n\n");
        }

        if (imagePaths.Count > 0)
        {
            text.Append("Images:\n");
            imagePaths.ForEach(path => text.Append($"- {path}\n"));
            text.Append('\n');
        }

        return text.ToString();
    }

    private void ArchiveRounds(string jobId)
    {
        string jobFolder = _store.GetJobFolder(jobId);
        string[] rounds = Directory.GetDirectories(jobFolder, RoundFolderPattern);
        if (rounds.Length == 0)
        {
            return;
        }

        int earlier = Directory.GetDirectories(jobFolder, FeedbackFolderPrefix + "*").Count(folder => int.TryParse(Path.GetFileName(folder).AsSpan(FeedbackFolderPrefix.Length), out _));
        string archive = Path.Combine(jobFolder, FeedbackFolderPrefix + (earlier + 1));
        Directory.CreateDirectory(archive);
        foreach (string round in rounds)
        {
            Directory.Move(round, Path.Combine(archive, Path.GetFileName(round)));
        }
    }

    private void ArchiveAttempt(string jobId)
    {
        string jobFolder = _store.GetJobFolder(jobId);
        string[] attempts = Directory.GetDirectories(jobFolder, RetryFolderPrefix + "*");
        string archive = Path.Combine(jobFolder, RetryFolderPrefix + (attempts.Length + 1));
        Directory.CreateDirectory(archive);

        foreach (string file in Directory.GetFiles(jobFolder).Where(file => !FilesKeptOnRetry.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase) && !JobActionService.IsMarkerFile(Path.GetFileName(file))))
        {
            File.Move(file, Path.Combine(archive, Path.GetFileName(file)));
        }

        foreach (string folder in Directory.GetDirectories(jobFolder).Where(folder => !Path.GetFileName(folder).StartsWith(RetryFolderPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            Directory.Move(folder, Path.Combine(archive, Path.GetFileName(folder)));
        }
    }

    private void WriteMarker(string jobId, string fileName, string summary)
    {
        File.WriteAllText(MarkerPath(jobId, fileName), $"## Summary\n- {summary}\n", new UTF8Encoding(false));
    }

    private string MarkerPath(string jobId, string fileName)
    {
        return Path.Combine(_store.GetJobFolder(jobId), fileName);
    }

    private JobRecord Move(string jobId, JobMove move)
    {
        lock (_moveLock)
        {
            JobRecord moved = _machine.Apply(LoadJob(jobId), move);
            _store.Save(moved);

            return moved;
        }
    }

    private JobRecord RecordFingerprint(string jobId, string? fingerprint)
    {
        lock (_moveLock)
        {
            JobRecord recorded = JobStateMachine.RecordGateFingerprint(LoadJob(jobId), fingerprint);
            _store.Save(recorded);

            return recorded;
        }
    }

    /// <summary>Moves the job and stores the fingerprint in one save.</summary>
    private JobRecord MoveWithFingerprint(string jobId, JobMove move, string? fingerprint)
    {
        lock (_moveLock)
        {
            JobRecord moved = JobStateMachine.RecordGateFingerprint(_machine.Apply(LoadJob(jobId), move), fingerprint);
            _store.Save(moved);

            return moved;
        }
    }

    private JobRecord LoadJob(string jobId)
    {
        return _store.Load(jobId) ?? throw new InvalidOperationException($"Job {jobId} has no {JobStore.JobFileName}.");
    }

    private sealed record ChangeReading(string State, bool TargetMoved, bool BranchMoved, string? Problem)
    {
        public static ChangeReading Failed(string problem)
        {
            return new ChangeReading(string.Empty, false, false, problem);
        }
    }
}
