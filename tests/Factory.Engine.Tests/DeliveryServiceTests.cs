using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Engine.Clients;
using Factory.Engine.Jobs;
using Factory.Engine.Orchestration;
using Factory.Engine.Processes;
using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

[Trait("Category", "Slow")]
public sealed class DeliveryServiceTests : IDisposable
{
    private const string JobId = "job-1";
    private const string ChangeUrl = "https://host.test/change/1";
    private const string NewChangeUrl = "https://host.test/change/2";
    private const string NextStep = "Merge it";
    private const string ProtectedFile = "protected.props";
    private const string Findings = "findings-writer";
    private const string DeliveryText = """{"commitMessage":"fix: x","changeTitle":"Fix x","changeDescription":"It fixes x."}""";

    private const string SyncEvent = "sync";
    private const string GateEvent = "gate";
    private const string PublishEvent = "publish";
    private const string TakeEvent = "take";
    private const string StateEvent = "state";
    private const string CleanupEvent = "cleanup";
    private const string ReleaseEvent = "release";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private static readonly HashSet<string> NothingBusy = [];
    private static readonly byte[] PngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegBytes = [0xFF, 0xD8, 0xFF, 0xE0];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-delivery-" + Guid.NewGuid().ToString("N"));
    private readonly string _worktree;
    private readonly string _commonAgents;
    private readonly string _clientFolder;
    private readonly JobStore _store;
    private readonly JobStateMachine _machine = new();
    private readonly FakeRunner _runner;
    private readonly List<string> _events = [];
    private readonly Queue<ScriptResult> _syncResults = new();
    private readonly Queue<ScriptResult> _checksResults = new();
    private readonly Queue<ScriptResult> _publishResults = new();
    private readonly Queue<ScriptResult> _takeResults = new();
    private readonly Queue<ScriptResult> _stateResults = new();
    private readonly Queue<ScriptResult> _cleanupResults = new();
    private readonly List<int> _cleanupsSeenByActionStops = [];
    private readonly List<string> _stopsBeforeMerge = [];
    private readonly DeliveryService _service;
    private bool _jobActionStarting;

    public DeliveryServiceTests()
    {
        _worktree = Path.Combine(_root, "worktree");
        _commonAgents = Path.Combine(_root, "agents");
        _clientFolder = Path.Combine(_root, "client");
        _store = new JobStore(Path.Combine(_root, "jobs"));
        _runner = new FakeRunner(_events);

        Directory.CreateDirectory(_commonAgents);
        Directory.CreateDirectory(_clientFolder);
        foreach (string role in ClientConfig.RequiredRoles)
        {
            File.WriteAllText(Path.Combine(_commonAgents, role + ".md"), "prompt of " + role);
        }

        InitScratchRepo();
        _service = NewService();
    }

    public void Dispose()
    {
        DeleteFolder(_root);
    }

    private string JobFolder => _store.GetJobFolder(JobId);

    private string JobFile(string name)
    {
        return Path.Combine(JobFolder, name);
    }

    private JobRecord Saved => _store.Load(JobId)!;

    private static byte[] FeedbackImage(byte[] firstBytes, int size)
    {
        byte[] image = new byte[size];
        firstBytes.CopyTo(image, 0);

        return image;
    }

    /// <summary>The lines of <c>feedback.md</c> that list an image, without their list mark, in file order.</summary>
    private string[] ListedImagePaths()
    {
        return [.. File.ReadAllLines(JobFile(DeliveryService.FeedbackFileName)).Where(line => line.StartsWith("- ", StringComparison.Ordinal)).Select(line => line[2..])];
    }

    private void AssertNothingStored()
    {
        Assert.Equal(Station.You, Saved.Station);
        Assert.False(File.Exists(JobFile(DeliveryService.FeedbackFileName)));
        Assert.False(Directory.Exists(JobFile(DeliveryService.FeedbackImagesFolderName)));
    }

    private static void DeleteFolder(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(folder, recursive: true);
    }

    private void InitScratchRepo()
    {
        Directory.CreateDirectory(_worktree);
        Git(_worktree, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(_worktree, "code.txt"), "code\n");
        File.WriteAllText(Path.Combine(_worktree, ProtectedFile), "pins\n");
        Git(_worktree, "add", "-A");
        Git(_worktree, "-c", "user.name=Test", "-c", "user.email=test@test.invalid", "commit", "-q", "--no-verify", "-m", "seed");
        Git(_worktree, "checkout", "-q", "-b", "job");
    }

    private static void Git(string folder, params string[] arguments)
    {
        ProcessStartInfo startInfo = new("git");
        startInfo.ArgumentList.Add("-C");
        startInfo.ArgumentList.Add(folder);
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using CancellationTokenSource bound = new(Bound);
        ChildProcessResult result = ChildProcess.RunAsync(startInfo, killOnClose: true, bound.Token).GetAwaiter().GetResult();
        Assert.True(result.ExitCode == 0, $"git {string.Join(' ', arguments)} exited with {result.ExitCode}: {System.Text.Encoding.UTF8.GetString(result.Stderr)}");
    }

    private ClientConfig Config()
    {
        return new ClientConfig
        {
            RootFolder = _root,
            ClientFolder = _clientFolder,
            Port = 5199,
            Concurrency = 1,
            Rounds = 3,
            TimeLimits = ClientConfig.RequiredRoles.ToDictionary(role => role, _ => 1),
            Models = ClientConfig.RequiredRoles.ToDictionary(role => role, _ => new RoleModel("sonnet", "sonnet", "opus")),
            AllowLists = ClientConfig.RequiredRoles.ToDictionary(role => role, role => new[] { "Read", $"Write({{jobFolder}}/{role}.md)" }),
            ProtectedPaths = [ProtectedFile],
            RepoTargets = new Dictionary<string, string>(),
            DisplayNames = new DisplayNames("ticket", "change"),
        };
    }

    private DeliveryService NewService()
    {
        return new DeliveryService(_store, _machine, NewStation(), FakeDeliver, FakeChangeState, FakeCleanup, FakeRelease, FakeStopJobActions, IsJobActionStarting, FakeStopJobActionsBeforeMerge);
    }

    private StationRunner NewStation()
    {
        return new StationRunner(Config(), _store, _machine, _runner, (_, _) => throw new InvalidOperationException("Delivery never prepares a job."), FakeChecks, _commonAgents);
    }

    private static ScriptResult Script(int exitCode, string stdout = "", string stderr = "")
    {
        ScriptOutcome outcome = exitCode switch
        {
            0 => ScriptOutcome.Success,
            1 => ScriptOutcome.Failure,
            _ => ScriptOutcome.EnvironmentFailure,
        };
        JsonElement? json = stdout.Length == 0 ? null : JsonDocument.Parse(stdout).RootElement.Clone();

        return new ScriptResult(exitCode, outcome, stdout, stderr, json, null);
    }

    private static ScriptResult ChangeState(string state, bool targetMoved = false, bool branchMoved = false)
    {
        return Script(0, new JsonObject { ["state"] = state, ["targetMoved"] = targetMoved, ["branchMoved"] = branchMoved }.ToJsonString());
    }

    private static ScriptResult Published(string url)
    {
        return Script(0, new JsonObject { ["url"] = url, ["nextStep"] = NextStep }.ToJsonString());
    }

    private Task<ScriptResult> FakeDeliver(string jobFolder, DeliverStep step, CancellationToken cancellationToken)
    {
        if (step == DeliverStep.Sync)
        {
            _events.Add(SyncEvent);

            return Task.FromResult(_syncResults.TryDequeue(out ScriptResult? sync) ? sync : Script(0, """{"conflicts":[]}"""));
        }

        if (step == DeliverStep.Take)
        {
            _events.Add(TakeEvent);

            return Task.FromResult(_takeResults.TryDequeue(out ScriptResult? take) ? take : Script(0, """{"step":"Take","commit":"abc","commits":[],"files":[]}"""));
        }

        _events.Add(PublishEvent);

        return Task.FromResult(_publishResults.TryDequeue(out ScriptResult? publish) ? publish : Published(ChangeUrl));
    }

    private Task<ScriptResult> FakeChecks(string jobFolder, CancellationToken cancellationToken)
    {
        _events.Add(GateEvent);

        return Task.FromResult(_checksResults.TryDequeue(out ScriptResult? result) ? result : Script(0));
    }

    private Task<ScriptResult> FakeChangeState(string jobFolder, CancellationToken cancellationToken)
    {
        _events.Add(StateEvent);

        return Task.FromResult(_stateResults.TryDequeue(out ScriptResult? result) ? result : ChangeState("open"));
    }

    private Task<ScriptResult> FakeCleanup(string jobFolder, CancellationToken cancellationToken)
    {
        _events.Add(CleanupEvent);

        return Task.FromResult(_cleanupResults.TryDequeue(out ScriptResult? result) ? result : Script(0));
    }

    private Task FakeStopJobActions(string jobId, CancellationToken cancellationToken)
    {
        _cleanupsSeenByActionStops.Add(_events.Count(entry => entry == CleanupEvent));

        return Task.CompletedTask;
    }

    private bool IsJobActionStarting(string jobId)
    {
        return _jobActionStarting;
    }

    private Task FakeStopJobActionsBeforeMerge(string jobId, CancellationToken cancellationToken)
    {
        if (_jobActionStarting)
        {
            throw new JobActionRefusedException("Testing is still starting.");
        }

        _stopsBeforeMerge.Add(jobId);

        return Task.CompletedTask;
    }

    private Task<bool> FakeRelease(CancellationToken cancellationToken)
    {
        _events.Add(ReleaseEvent);

        return Task.FromResult(true);
    }

    private JobRecord Base()
    {
        return new JobRecord
        {
            Id = JobId,
            TicketId = "t1",
            TicketUrl = "https://tracker.test/t1",
            Round = 1,
            WorktreeFolder = _worktree,
            TargetBranch = "main",
            RoutedBuilderModel = "sonnet",
            Risk = JobRisk.Low,
        };
    }

    private JobRecord Save(JobRecord job)
    {
        _store.Save(job);
        _store.SaveTicket(job.Id, "Please do this.");
        File.WriteAllText(Path.Combine(_store.GetJobFolder(job.Id), StationRunner.DeliveryFileName), DeliveryText);

        return job;
    }

    private JobRecord AtYou(int round = 1)
    {
        return Save(Base() with { Station = Station.You, Round = round });
    }

    private JobRecord WithOpenChange()
    {
        return Save(Base() with { Station = Station.Deliver, ChangeUrl = ChangeUrl, ChangeNextStep = NextStep });
    }

    private Task<JobRecord> Deliver()
    {
        return _service.DeliverAsync(JobId).WaitAsync(Bound);
    }

    private Task<JobRecord> Post()
    {
        return _service.PostAsync(JobId).WaitAsync(Bound);
    }

    private Task Poll(IReadOnlySet<string>? busy = null)
    {
        return PollAndWrapUp(_service, busy);
    }

    /// <summary>One pass as the host makes it: the change poll, then the wrap-ups it finds.</summary>
    private static async Task PollAndWrapUp(DeliveryService service, IReadOnlySet<string>? busy = null)
    {
        await service.PollAsync(busy ?? NothingBusy).WaitAsync(Bound);
        foreach (JobRecord job in service.GetPendingWrapUps().Where(job => busy is null || !busy.Contains(job.Id)))
        {
            await service.WrapUpAsync(job.Id).WaitAsync(Bound);
        }
    }

    private static RunResult Paused(RunOutcome outcome)
    {
        return new RunResult { Outcome = outcome, ExitCode = 1, Message = "limit text" };
    }

    [Fact]
    public async Task Post_AtYou_MovesToDeliverAndRunsNothingYet()
    {
        AtYou();

        JobRecord job = await Post();

        Assert.Equal(Station.Deliver, job.Station);
        Assert.True(job.IsDeliveryPending);
        Assert.Equal(job, Saved with { DeniedCommands = job.DeniedCommands, AllowedProtectedPaths = job.AllowedProtectedPaths, OpenBlockers = job.OpenBlockers });
        Assert.Empty(_events);
    }

    [Fact]
    public async Task Post_NotAtYou_IsRefused()
    {
        Save(Base() with { Station = Station.Build });

        await Assert.ThrowsAsync<IllegalJobMoveException>(Post);
        Assert.Equal(Station.Build, Saved.Station);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"commitMessage":"fix: x"}""")]
    public async Task Post_WithoutUsableDeliveryText_IsRefusedAndStaysAtYou(string? deliveryText)
    {
        AtYou();
        File.Delete(JobFile(StationRunner.DeliveryFileName));
        if (deliveryText is not null)
        {
            File.WriteAllText(JobFile(StationRunner.DeliveryFileName), deliveryText);
        }

        JobActionRefusedException refused = await Assert.ThrowsAsync<JobActionRefusedException>(Post);

        Assert.Contains(StationRunner.DeliveryFileName, refused.Message);
        Assert.Equal(Station.You, Saved.Station);
    }

    private async Task<string> FingerprintNowAsync()
    {
        FingerprintResult now = await WorktreeFingerprint.TakeAsync(_worktree).WaitAsync(Bound);
        Assert.Null(now.Error);

        return now.Fingerprint;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PostAsync_WorktreeAsTheGateSawIt_MovesToDeliver(bool keptLocal)
    {
        Save(Base() with { Station = Station.You, IsKeptLocal = keptLocal, GateFingerprint = await FingerprintNowAsync() });

        JobRecord job = await Post();

        Assert.Equal(Station.Deliver, job.Station);
        Assert.True(job.IsDeliveryPending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PostAsync_WorktreeChangedSinceTheGate_RefusesOnceAndTheSecondPostGoesThrough(bool keptLocal)
    {
        Save(Base() with { Station = Station.You, IsKeptLocal = keptLocal, GateFingerprint = await FingerprintNowAsync() });
        File.AppendAllText(Path.Combine(_worktree, "code.txt"), "more\n");
        File.WriteAllText(Path.Combine(_worktree, "late.txt"), "late\n");

        JobActionRefusedException refused = await Assert.ThrowsAsync<JobActionRefusedException>(Post);

        Assert.Contains("code.txt, late.txt", refused.Message);
        Assert.Contains("Post again", refused.Message);
        Assert.Equal(Station.You, Saved.Station);
        Assert.Equal(keptLocal, Saved.IsKeptLocal);
        Assert.Equal(await FingerprintNowAsync(), Saved.GateFingerprint);

        JobRecord job = await Post();

        Assert.Equal(Station.Deliver, job.Station);
    }

    [Fact]
    public async Task PostAsync_NoFingerprint_GoesThroughWithNoCheck()
    {
        AtYou();
        File.WriteAllText(Path.Combine(_worktree, "late.txt"), "late\n");

        JobRecord job = await Post();

        Assert.Equal(Station.Deliver, job.Station);
        Assert.Null(job.GateFingerprint);
    }

    [Fact]
    public async Task PostAsync_GitCannotTakeTheFingerprint_RefusesWithTheGitError()
    {
        string plainFolder = Path.Combine(_root, "plain");
        Directory.CreateDirectory(plainFolder);
        Save(Base() with { Station = Station.You, WorktreeFolder = plainFolder, GateFingerprint = "a fingerprint" });

        JobActionRefusedException refused = await Assert.ThrowsAsync<JobActionRefusedException>(Post);

        Assert.Contains("git", refused.Message);
        Assert.Equal(Station.You, Saved.Station);
        Assert.Equal("a fingerprint", Saved.GateFingerprint);
    }

    [Fact]
    public async Task DeliverAsync_PassingGate_StoresTheFingerprintOfTheSyncedWorktree()
    {
        AtYou();
        await Post();
        File.WriteAllText(Path.Combine(_worktree, "synced.txt"), "from the target\n");

        JobRecord job = await Deliver();

        Assert.Equal(ChangeUrl, job.ChangeUrl);
        Assert.Equal(await FingerprintNowAsync(), job.GateFingerprint);
    }

    /// <summary>A failed Sync can leave the target's files in the worktree, so a fingerprint kept there would refuse his next Post for files he never saw.</summary>
    [Theory]
    [InlineData("gate")]
    [InlineData("sync")]
    public async Task DeliverAsync_FailedRoundAtTheLimit_ReachesYouWithNoFingerprint(string failure)
    {
        Save(Base() with { Station = Station.You, Round = JobStateMachine.DefaultMaxRounds, GateFingerprint = await FingerprintNowAsync() });
        await Post();
        if (failure == "gate")
        {
            _checksResults.Enqueue(Script(1, stderr: "a test failed"));
        }
        else
        {
            _syncResults.Enqueue(Script(1, """{"conflicts":["code.txt"]}""", "conflict"));
        }

        JobRecord job = await Deliver();

        Assert.Equal(Station.You, job.Station);
        Assert.Null(job.GateFingerprint);
    }

    [Fact]
    public async Task DeliverAsync_Posted_SyncsThenGatesThenPublishes()
    {
        AtYou();
        await Post();

        JobRecord job = await Deliver();

        Assert.Equal([SyncEvent, GateEvent, PublishEvent], _events);
        Assert.Equal(Station.Deliver, job.Station);
        Assert.False(job.IsDeliveryPending);
        Assert.Equal(ChangeUrl, job.ChangeUrl);
        Assert.Equal(NextStep, job.ChangeNextStep);
        Assert.Equal(1, job.Round);
        Assert.StartsWith("# Gate: passed", File.ReadAllText(Path.Combine(JobFolder, StationRunner.RoundFolderName(1), StationRunner.GateFileName)));
    }

    [Fact]
    public async Task DeliverAsync_PostedFromTheLocalShelf_SyncsAndGatesAgainThenPublishes()
    {
        AtYou();
        _service.KeepLocal(JobId);
        Assert.Empty(_events);

        JobRecord posted = await Post();
        JobRecord job = await Deliver();

        Assert.False(posted.IsKeptLocal);
        Assert.Equal([SyncEvent, GateEvent, PublishEvent], _events);
        Assert.Equal(ChangeUrl, job.ChangeUrl);
    }

    [Fact]
    public async Task DeliverAsync_PostedFromTheLocalShelfWithFailingGate_ReturnsToBuild()
    {
        AtYou();
        _service.KeepLocal(JobId);
        await Post();
        _checksResults.Enqueue(Script(1, stderr: "a test failed"));

        JobRecord job = await Deliver();

        Assert.Equal([SyncEvent, GateEvent], _events);
        Assert.Equal(Station.Build, job.Station);
        Assert.False(job.IsKeptLocal);
        Assert.Null(job.ChangeUrl);
    }

    [Fact]
    public async Task RejectAsync_KeptLocal_EndsTheJob()
    {
        AtYou();
        _service.KeepLocal(JobId);

        JobRecord job = await _service.RejectAsync(JobId).WaitAsync(Bound);

        Assert.True(job.IsRejected);
        Assert.False(job.IsKeptLocal);
    }

    [Fact]
    public async Task DeliverAsync_NotPending_ReturnsTheJobAndCallsNothing()
    {
        WithOpenChange();

        JobRecord job = await Deliver();

        Assert.Equal(ChangeUrl, job.ChangeUrl);
        Assert.Empty(_events);
    }

    [Fact]
    public async Task DeliverAsync_FailingGate_ReturnsToBuildWithoutPublishing()
    {
        AtYou();
        await Post();
        _checksResults.Enqueue(Script(1, stderr: "a test failed"));

        JobRecord job = await Deliver();

        Assert.Equal([SyncEvent, GateEvent], _events);
        Assert.Equal(Station.Build, job.Station);
        Assert.Equal(2, job.Round);
        Assert.False(job.IsDeliveryPending);
        Assert.Null(job.ChangeUrl);
        Assert.Contains(StationRunner.GateFileName, job.Reason);
        Assert.Contains("a test failed", File.ReadAllText(Path.Combine(JobFolder, StationRunner.RoundFolderName(1), StationRunner.GateFileName)));
    }

    [Fact]
    public async Task DeliverAsync_ProtectedPathChanged_FailsTheGateFromTheDiff()
    {
        AtYou();
        await Post();
        File.AppendAllText(Path.Combine(_worktree, ProtectedFile), "changed\n");

        JobRecord job = await Deliver();

        Assert.Equal([SyncEvent], _events);
        Assert.Equal(Station.Build, job.Station);
        Assert.Contains(ProtectedFile, job.Reason);
    }

    [Fact]
    public async Task DeliverAsync_ProtectedPathAllowedAtYou_PassesTheGateAndPublishes()
    {
        AtYou(round: JobStateMachine.DefaultMaxRounds);
        File.AppendAllText(Path.Combine(_worktree, ProtectedFile), "changed\n");

        JobRecord allowed = await _service.AllowProtectedPathsAsync(JobId).WaitAsync(Bound);
        await Post();
        JobRecord job = await Deliver();

        Assert.Equal([ProtectedFile], allowed.AllowedProtectedPaths);
        Assert.Equal([SyncEvent, GateEvent, PublishEvent], _events);
        Assert.Equal(ChangeUrl, job.ChangeUrl);
    }

    [Fact]
    public async Task AllowProtectedPathsAsync_NoProtectedChange_IsRefusedAndAllowsNothing()
    {
        AtYou();

        await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.AllowProtectedPathsAsync(JobId).WaitAsync(Bound));

        Assert.Empty(_store.Load(JobId)!.AllowedProtectedPaths);
    }

    [Fact]
    public async Task DeliverAsync_FailingGateAtTheLimit_GoesToYouWithTheReason()
    {
        AtYou(round: JobStateMachine.DefaultMaxRounds);
        await Post();
        _checksResults.Enqueue(Script(1));

        JobRecord job = await Deliver();

        Assert.Equal(Station.You, job.Station);
        Assert.False(job.IsDeliveryPending);
        Assert.Contains(StationRunner.GateFileName, job.Reason);
    }

    [Fact]
    public async Task DeliverAsync_ConflictInSync_ReturnsToBuildWithTheConflictList()
    {
        AtYou();
        await Post();
        _syncResults.Enqueue(Script(1, """{"conflicts":["a.txt","b.txt"]}""", "conflict"));

        JobRecord job = await Deliver();

        Assert.Equal([SyncEvent], _events);
        Assert.Equal(Station.Build, job.Station);
        Assert.Equal(2, job.Round);
        Assert.Contains("a.txt, b.txt", job.Reason);
    }

    [Fact]
    public async Task DeliverAsync_SyncFailureWithoutConflicts_ReturnsToBuildWithTheScriptText()
    {
        AtYou();
        await Post();
        _syncResults.Enqueue(Script(1, """{"conflicts":[]}""", "Nothing to deliver."));

        JobRecord job = await Deliver();

        Assert.Equal(Station.Build, job.Station);
        Assert.Contains("Nothing to deliver.", job.Reason);
    }

    public static TheoryData<string, string[]> EnvironmentFailures()
    {
        return new TheoryData<string, string[]>
        {
            { "sync exit 2", [SyncEvent] },
            { "gate exit 2", [SyncEvent, GateEvent] },
            { "publish exit 1", [SyncEvent, GateEvent, PublishEvent] },
            { "publish exit 2", [SyncEvent, GateEvent, PublishEvent] },
            { "publish without an address", [SyncEvent, GateEvent, PublishEvent] },
            { "publish without a next step", [SyncEvent, GateEvent, PublishEvent] },
        };
    }

    [Theory]
    [MemberData(nameof(EnvironmentFailures))]
    public async Task DeliverAsync_EnvironmentFailure_ParksWithNoRoundUsedAndTryAgainFinishes(string failure, string[] expectedEvents)
    {
        AtYou();
        await Post();
        switch (failure)
        {
            case "sync exit 2":
                _syncResults.Enqueue(Script(2, stderr: "git is gone"));
                break;
            case "gate exit 2":
                _checksResults.Enqueue(Script(2, stderr: "Docker is down"));
                break;
            case "publish exit 1":
                _publishResults.Enqueue(Script(1, stderr: "push refused"));
                break;
            case "publish exit 2":
                _publishResults.Enqueue(Script(2, stderr: "host is down"));
                break;
            case "publish without an address":
                _publishResults.Enqueue(Script(0, """{"nextStep":"Merge it"}"""));
                break;
            default:
                _publishResults.Enqueue(Script(0, """{"url":"https://host.test/change/1"}"""));
                break;
        }

        JobRecord parked = await Deliver();

        Assert.Equal(expectedEvents, _events);
        Assert.Equal(Station.Deliver, parked.Station);
        Assert.Equal(ParkReason.Environment, parked.ParkedFor);
        Assert.Equal(1, parked.Round);
        Assert.True(parked.IsDeliveryPending);
        Assert.Empty(_service.GetPendingDeliveries());

        Save(_machine.Apply(parked, new JobMove.TryAgain()));
        Assert.Equal([JobId], _service.GetPendingDeliveries().Select(job => job.Id));

        JobRecord finished = await Deliver();

        Assert.Equal(ChangeUrl, finished.ChangeUrl);
        Assert.False(finished.IsDeliveryPending);
    }

    [Fact]
    public async Task DeliverAsync_AfterARestart_ContinuesThePendingDelivery()
    {
        AtYou();
        await Post();

        DeliveryService restarted = NewService();
        JobRecord pending = Assert.Single(restarted.GetPendingDeliveries());
        JobRecord job = await restarted.DeliverAsync(pending.Id).WaitAsync(Bound);

        Assert.Equal(ChangeUrl, job.ChangeUrl);
    }

    [Fact]
    public async Task DeliverAsync_Cancelled_KeepsTheDeliveryPending()
    {
        AtYou();
        await Post();
        using CancellationTokenSource cancelled = new();
        DeliveryService cancelling = new(_store, _machine, NewStation(), (_, _, token) =>
        {
            cancelled.Cancel();
            token.ThrowIfCancellationRequested();

            return Task.FromResult(Script(0));
        }, FakeChangeState, FakeCleanup, FakeRelease, FakeStopJobActions, IsJobActionStarting, FakeStopJobActionsBeforeMerge);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelling.DeliverAsync(JobId, cancelled.Token).WaitAsync(Bound));

        Assert.True(Saved.IsDeliveryPending);
        Assert.Equal(Station.Deliver, Saved.Station);
        Assert.Single(_service.GetPendingDeliveries());
    }

    [Fact]
    public void Feedback_AtTheLimit_ReturnsToBuildWithAFreshBudgetAndStoresTheText()
    {
        AtYou(round: JobStateMachine.DefaultMaxRounds);

        JobRecord job = _service.Feedback(JobId, "  Use the other method.  ");

        Assert.Equal(Station.Build, job.Station);
        Assert.Equal(1, job.Round);
        Assert.Contains("Use the other method.", File.ReadAllText(JobFile(DeliveryService.FeedbackFileName)));
    }

    [Fact]
    public void Feedback_TwoRounds_KeepsBothTexts()
    {
        AtYou();
        _service.Feedback(JobId, "first");
        Save(Saved with { Station = Station.You });

        _service.Feedback(JobId, "second");

        string text = File.ReadAllText(JobFile(DeliveryService.FeedbackFileName));
        Assert.Contains("first", text);
        Assert.Contains("second", text);
    }

    [Fact]
    public void Feedback_OldRoundFolders_MoveToANumberedFeedbackFolder()
    {
        AtYou(round: 2);
        foreach (int round in new[] { 1, 2 })
        {
            Directory.CreateDirectory(JobFile($"round-{round}"));
            File.WriteAllText(JobFile($"round-{round}/verify.md"), "old evidence\n");
        }

        File.WriteAllText(JobFile(StationRunner.SpecFileName), "spec\n");

        _service.Feedback(JobId, "first");

        Assert.False(Directory.Exists(JobFile("round-1")));
        Assert.False(Directory.Exists(JobFile("round-2")));
        Assert.Equal("old evidence\n", File.ReadAllText(JobFile("feedback-1/round-1/verify.md")));
        Assert.Equal("old evidence\n", File.ReadAllText(JobFile("feedback-1/round-2/verify.md")));
        Assert.True(File.Exists(JobFile(StationRunner.SpecFileName)));
        Assert.True(File.Exists(JobFile(DeliveryService.FeedbackFileName)));

        Save(Saved with { Station = Station.You });
        Directory.CreateDirectory(JobFile("round-1"));

        _service.Feedback(JobId, "second");

        Assert.True(Directory.Exists(JobFile("feedback-2/round-1")));
        Assert.False(Directory.Exists(JobFile("round-1")));
    }

    [Fact]
    public void Feedback_PngAndJpeg_StoresThemUnderGeneratedNamesAndListsTheirPaths()
    {
        AtYou();
        byte[] png = FeedbackImage(PngBytes, 32);
        byte[] jpeg = FeedbackImage(JpegBytes, 32);

        _service.Feedback(JobId, "Look at these.", [png, jpeg]);

        string[] paths = ListedImagePaths();
        Assert.Equal(2, paths.Length);
        Assert.Matches(@"image-[0-9a-f]{32}\.png$", paths[0]);
        Assert.Matches(@"image-[0-9a-f]{32}\.jpg$", paths[1]);
        Assert.All(paths, path => Assert.True(Path.IsPathFullyQualified(path)));
        Assert.All(paths, path => Assert.Equal(Path.GetFullPath(JobFile(DeliveryService.FeedbackImagesFolderName)), Path.GetDirectoryName(path)));
        Assert.Equal(png, File.ReadAllBytes(paths[0]));
        Assert.Equal(jpeg, File.ReadAllBytes(paths[1]));
        Assert.Contains("Look at these.", File.ReadAllText(JobFile(DeliveryService.FeedbackFileName)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Feedback_ImageWithoutText_ReturnsToBuildAndListsThePath(string? text)
    {
        AtYou();

        JobRecord job = _service.Feedback(JobId, text, [FeedbackImage(PngBytes, 32)]);

        Assert.Equal(Station.Build, job.Station);
        Assert.Single(ListedImagePaths());
    }

    [Fact]
    public void Feedback_NoImagesOrText_IsRefused()
    {
        AtYou();

        Assert.Throws<ArgumentException>(() => _service.Feedback(JobId, " ", []));
        Assert.Equal(Station.You, Saved.Station);
    }

    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 0xFF, 0xD8 })]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A })]
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x00, 0x00, 0x00 })]
    [InlineData(new byte[] { 0x3C, 0x73, 0x76, 0x67, 0x3E })]
    public void Feedback_OtherFirstBytes_IsRefusedAndStoresNothing(byte[] content)
    {
        AtYou();

        JobActionRefusedException refusal = Assert.Throws<JobActionRefusedException>(() => _service.Feedback(JobId, "text", [FeedbackImage(PngBytes, 32), content]));

        Assert.Contains("Image 2 is no PNG or JPEG file", refusal.Message);
        AssertNothingStored();
    }

    [Fact]
    public void Feedback_TenImages_StoresAll()
    {
        AtYou();

        _service.Feedback(JobId, "text", [.. Enumerable.Repeat(FeedbackImage(PngBytes, 32), DeliveryService.MaxFeedbackImages)]);

        Assert.Equal(10, ListedImagePaths().Distinct().Count());
        Assert.Equal(10, Directory.GetFiles(JobFile(DeliveryService.FeedbackImagesFolderName)).Length);
    }

    [Fact]
    public void Feedback_ElevenImages_IsRefusedAndStoresNothing()
    {
        AtYou();

        JobActionRefusedException refusal = Assert.Throws<JobActionRefusedException>(() => _service.Feedback(JobId, "text", [.. Enumerable.Repeat(FeedbackImage(PngBytes, 32), DeliveryService.MaxFeedbackImages + 1)]));

        Assert.Contains("at most 10 images", refusal.Message);
        AssertNothingStored();
    }

    [Fact]
    public void Feedback_ImageAtTheSizeLimit_StoresIt()
    {
        AtYou();

        _service.Feedback(JobId, "text", [FeedbackImage(JpegBytes, DeliveryService.MaxFeedbackImageBytes)]);

        Assert.Equal(DeliveryService.MaxFeedbackImageBytes, new FileInfo(Assert.Single(ListedImagePaths())).Length);
    }

    [Fact]
    public void Feedback_ImageAboveTheSizeLimit_IsRefusedAndStoresNothing()
    {
        AtYou();

        JobActionRefusedException refusal = Assert.Throws<JobActionRefusedException>(() => _service.Feedback(JobId, "text", [FeedbackImage(PngBytes, DeliveryService.MaxFeedbackImageBytes + 1)]));

        Assert.Contains("at most 10 MB", refusal.Message);
        AssertNothingStored();
    }

    [Fact]
    public void Feedback_ImageNotAtYou_IsRefusedAndStoresNothing()
    {
        AtYou();
        Save(Saved with { Station = Station.Build });

        Assert.Throws<IllegalJobMoveException>(() => _service.Feedback(JobId, "text", [FeedbackImage(PngBytes, 32)]));

        Assert.False(Directory.Exists(JobFile(DeliveryService.FeedbackImagesFolderName)));
    }

    [Fact]
    public void Feedback_Later_KeepsTheEarlierImagesAndTheirLinesUnderTheirOwnFeedback()
    {
        AtYou();
        _service.Feedback(JobId, "first text", [FeedbackImage(PngBytes, 32)]);
        string firstPath = Assert.Single(ListedImagePaths());
        Save(Saved with { Station = Station.You });

        _service.Feedback(JobId, "second text", [FeedbackImage(JpegBytes, 32)]);

        string text = File.ReadAllText(JobFile(DeliveryService.FeedbackFileName));
        string[] paths = ListedImagePaths();
        Assert.Equal(2, paths.Length);
        Assert.Equal(firstPath, paths[0]);
        Assert.True(File.Exists(firstPath));
        Assert.True(File.Exists(paths[1]));
        Assert.True(text.IndexOf("first text", StringComparison.Ordinal) < text.IndexOf(firstPath, StringComparison.Ordinal));
        Assert.True(text.IndexOf(firstPath, StringComparison.Ordinal) < text.IndexOf("second text", StringComparison.Ordinal));
        Assert.True(text.IndexOf("second text", StringComparison.Ordinal) < text.IndexOf(paths[1], StringComparison.Ordinal));
    }

    [Fact]
    public void Feedback_ImagesFolderExists_DoesNotCountAsAnEarlierFeedback()
    {
        AtYou();
        Directory.CreateDirectory(JobFile("round-1"));

        _service.Feedback(JobId, "first", [FeedbackImage(PngBytes, 32)]);
        Save(Saved with { Station = Station.You });
        Directory.CreateDirectory(JobFile("round-1"));
        _service.Feedback(JobId, "second", [FeedbackImage(PngBytes, 32)]);

        Assert.True(Directory.Exists(JobFile("feedback-1/round-1")));
        Assert.True(Directory.Exists(JobFile("feedback-2/round-1")));
        Assert.False(Directory.Exists(JobFile("feedback-3")));
    }

    [Fact]
    public async Task RetryAsync_FeedbackImages_MoveWithTheOtherEvidence()
    {
        AtYou();
        _service.Feedback(JobId, "wrong color", [FeedbackImage(PngBytes, 32)]);
        string imageName = Path.GetFileName(Assert.Single(ListedImagePaths()));
        Save(Saved with { Station = Station.You });
        await _service.RejectAsync(JobId).WaitAsync(Bound);

        await _service.RetryAsync(JobId).WaitAsync(Bound);

        Assert.False(Directory.Exists(JobFile(DeliveryService.FeedbackImagesFolderName)));
        Assert.True(File.Exists(Path.Combine(JobFolder, "retry-1", DeliveryService.FeedbackImagesFolderName, imageName)));
        Assert.Contains(imageName, File.ReadAllText(Path.Combine(JobFolder, "retry-1", DeliveryService.FeedbackFileName)));
    }

    [Fact]
    public async Task DeliverAsync_ConflictThenPause_KeepsTheConflictListInTheRoundFolder()
    {
        AtYou();
        await Post();
        _syncResults.Enqueue(Script(1, """{"conflicts":["code.txt","other.txt"]}""", "rebase conflicts"));

        JobRecord failed = await Deliver();

        Assert.Equal(Station.Build, failed.Station);
        Assert.Equal(2, failed.Round);

        JobStateMachine machine = new();
        JobRecord released = machine.Apply(machine.Apply(failed, new JobMove.Park(ParkReason.UsageLimit, "limit text")), new JobMove.TryAgain());

        Assert.Null(released.Reason);
        string reason = File.ReadAllText(JobFile("round-1/fail-reason.md"));
        Assert.Contains("code.txt", reason);
        Assert.Contains("other.txt", reason);
    }

    [Fact]
    public async Task DeliverAsync_FailingGate_WritesTheFailReasonNextToTheGateFile()
    {
        AtYou();
        await Post();
        _checksResults.Enqueue(Script(1, stderr: "a check failed"));

        await Deliver();

        Assert.Contains("The checks failed", File.ReadAllText(JobFile("round-1/fail-reason.md")));
    }

    [Fact]
    public async Task PollAsync_Merged_OnlyMovesTheJobAndLeavesItsWrapUpPending()
    {
        WithOpenChange();
        _stateResults.Enqueue(ChangeState("merged"));

        await _service.PollAsync(NothingBusy).WaitAsync(Bound);

        Assert.Equal(Station.Merged, Saved.Station);
        Assert.Equal([StateEvent], _events);
        Assert.Equal(JobId, Assert.Single(_service.GetPendingWrapUps()).Id);

        await _service.WrapUpAsync(JobId).WaitAsync(Bound);

        Assert.Equal([StateEvent, Findings, CleanupEvent, ReleaseEvent], _events);
        Assert.Empty(_service.GetPendingWrapUps());
    }

    [Fact]
    public async Task WrapUpAsync_JobStillAtWork_RunsNothing()
    {
        AtYou();

        await _service.WrapUpAsync(JobId).WaitAsync(Bound);

        Assert.Empty(_events);
        Assert.Empty(_service.GetPendingWrapUps());
    }

    [Fact]
    public void Feedback_NotAtYou_IsRefusedAndWritesNothing()
    {
        Save(Base() with { Station = Station.Review });

        Assert.Throws<IllegalJobMoveException>(() => _service.Feedback(JobId, "text"));
        Assert.False(File.Exists(JobFile(DeliveryService.FeedbackFileName)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Feedback_Blank_IsRefused(string text)
    {
        AtYou();

        Assert.Throws<ArgumentException>(() => _service.Feedback(JobId, text));
        Assert.Equal(Station.You, Saved.Station);
    }

    [Fact]
    public async Task RejectAsync_AtYou_EndsTheJobAndCleansUpWithNoTrackerOrCodeHostCall()
    {
        AtYou();

        JobRecord job = await _service.RejectAsync(JobId).WaitAsync(Bound);

        Assert.True(job.IsRejected);
        Assert.Equal([CleanupEvent], _events);
        Assert.True(File.Exists(JobFile(DeliveryService.CleanupFileName)));
        Assert.Empty(_runner.Roles);
    }

    [Fact]
    public async Task RejectAsync_AtYou_StopsJobActionsBeforeTheCleanup()
    {
        AtYou();

        await _service.RejectAsync(JobId).WaitAsync(Bound);

        Assert.Equal([0], _cleanupsSeenByActionStops);
        Assert.Contains(CleanupEvent, _events);
    }

    [Fact]
    public async Task RejectAsync_Refused_StopsNoJobAction()
    {
        Save(Base() with { Station = Station.Build });

        await Assert.ThrowsAsync<IllegalJobMoveException>(() => _service.RejectAsync(JobId).WaitAsync(Bound));

        Assert.Empty(_cleanupsSeenByActionStops);
    }

    [Fact]
    public async Task WrapUpAsync_Merged_StopsJobActionsBeforeTheCleanup()
    {
        Save(Base() with { Station = Station.Merged });
        File.WriteAllText(JobFile(DeliveryService.FindingsRunFileName), "done");

        await _service.WrapUpAsync(JobId).WaitAsync(Bound);

        Assert.Equal([0], _cleanupsSeenByActionStops);
        Assert.Contains(CleanupEvent, _events);
    }

    [Fact]
    public async Task RetryAsync_ActionMarkerLeft_KeepsTheMarkerInTheJobFolder()
    {
        AtYou();
        await _service.RejectAsync(JobId).WaitAsync(Bound);
        File.WriteAllText(JobFile("action-sandbox.json"), "{}");

        await _service.RetryAsync(JobId).WaitAsync(Bound);

        Assert.True(File.Exists(JobFile("action-sandbox.json")));
    }

    [Fact]
    public async Task RejectAsync_NotAtYou_IsRefusedAndCleansNothing()
    {
        Save(Base() with { Station = Station.Build });

        await Assert.ThrowsAsync<IllegalJobMoveException>(() => _service.RejectAsync(JobId).WaitAsync(Bound));

        Assert.Empty(_events);
    }

    [Fact]
    public async Task RejectAsync_WithOpenChange_IsRefusedAndKeepsTheJobAtYou()
    {
        Save(Base() with { Station = Station.You, ChangeUrl = ChangeUrl, ChangeNextStep = NextStep });

        JobActionRefusedException refused = await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.RejectAsync(JobId).WaitAsync(Bound));

        Assert.Contains(ChangeUrl, refused.Message);
        Assert.False(Saved.IsRejected);
        Assert.Equal(Station.You, Saved.Station);
        Assert.Empty(_events);
    }

    [Fact]
    public async Task RejectAsync_AfterHeClosedTheOpenChange_EndsTheJob()
    {
        Save(Base() with { Station = Station.You, ChangeUrl = ChangeUrl, ChangeNextStep = NextStep });
        _stateResults.Enqueue(ChangeState("closed"));

        await Poll();
        Assert.Equal(Station.You, Saved.Station);
        Assert.Null(Saved.ChangeUrl);

        JobRecord job = await _service.RejectAsync(JobId).WaitAsync(Bound);

        Assert.True(job.IsRejected);
        Assert.Contains(CleanupEvent, _events);
    }

    [Fact]
    public async Task RejectAsync_CleanupFails_StaysRejectedAndThePollTriesAgain()
    {
        AtYou();
        _cleanupResults.Enqueue(Script(2, stderr: "the file is in use"));

        JobRecord job = await _service.RejectAsync(JobId).WaitAsync(Bound);

        Assert.True(job.IsRejected);
        Assert.Contains("the file is in use", _service.JobProblems[JobId]);
        Assert.False(File.Exists(JobFile(DeliveryService.CleanupFileName)));

        await Poll();

        Assert.Equal([CleanupEvent, CleanupEvent], _events);
        Assert.True(File.Exists(JobFile(DeliveryService.CleanupFileName)));
        Assert.Empty(_service.JobProblems);

        await Poll();

        Assert.Equal([CleanupEvent, CleanupEvent], _events);
    }

    [Fact]
    public async Task RetryAsync_Rejected_RestartsFromQueueAndArchivesTheOldAttempt()
    {
        AtYou();
        _service.Feedback(JobId, "wrong direction");
        Save(Saved with { Station = Station.You });
        File.WriteAllText(JobFile(StationRunner.RunsFileName), "{}\n");
        File.WriteAllText(JobFile(StationRunner.BaselineGateFileName), "# Baseline gate: failed\n");
        Directory.CreateDirectory(Path.Combine(JobFolder, StationRunner.RoundFolderName(1)));
        await _service.RejectAsync(JobId).WaitAsync(Bound);

        JobRecord job = await _service.RetryAsync(JobId).WaitAsync(Bound);

        Assert.Equal(Station.Queue, job.Station);
        Assert.False(job.IsRejected);
        Assert.Null(job.WorktreeFolder);
        Assert.Equal(0, job.Round);
        Assert.Equal(Station.Queue, Saved.Station);

        Assert.True(File.Exists(JobFile(JobStore.TicketFileName)));
        Assert.True(File.Exists(JobFile(StationRunner.RunsFileName)));
        Assert.True(File.Exists(JobFile(JobTimeline.FileName)));
        Assert.False(File.Exists(JobFile(DeliveryService.FeedbackFileName)));
        Assert.False(File.Exists(JobFile(DeliveryService.CleanupFileName)));
        Assert.False(Directory.Exists(Path.Combine(JobFolder, StationRunner.RoundFolderName(1))));
        Assert.True(File.Exists(Path.Combine(JobFolder, "retry-1", DeliveryService.FeedbackFileName)));
        Assert.True(Directory.Exists(Path.Combine(JobFolder, "retry-1", StationRunner.RoundFolderName(1))));
        Assert.False(File.Exists(JobFile(StationRunner.BaselineGateFileName)));
        Assert.True(File.Exists(Path.Combine(JobFolder, "retry-1", StationRunner.BaselineGateFileName)));
    }

    [Fact]
    public async Task RetryAsync_SecondAttempt_KeepsBothArchives()
    {
        AtYou();
        await _service.RejectAsync(JobId).WaitAsync(Bound);
        await _service.RetryAsync(JobId).WaitAsync(Bound);
        Save(Saved with { Station = Station.You, WorktreeFolder = _worktree });
        await _service.RejectAsync(JobId).WaitAsync(Bound);

        await _service.RetryAsync(JobId).WaitAsync(Bound);

        Assert.True(Directory.Exists(Path.Combine(JobFolder, "retry-1")));
        Assert.True(Directory.Exists(Path.Combine(JobFolder, "retry-2")));
        Assert.Equal(Station.Queue, Saved.Station);
    }

    [Fact]
    public async Task RetryAsync_CleanupStillFails_IsRefusedAndStaysRejected()
    {
        AtYou();
        _cleanupResults.Enqueue(Script(2, stderr: "in use"));
        _cleanupResults.Enqueue(Script(2, stderr: "still in use"));
        await _service.RejectAsync(JobId).WaitAsync(Bound);

        JobActionRefusedException refused = await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.RetryAsync(JobId).WaitAsync(Bound));

        Assert.Contains("still in use", refused.Message);
        Assert.True(Saved.IsRejected);
        Assert.True(File.Exists(JobFile(StationRunner.DeliveryFileName)));
    }

    [Fact]
    public async Task RetryAsync_NotRejected_IsRefused()
    {
        AtYou();

        await Assert.ThrowsAsync<IllegalJobMoveException>(() => _service.RetryAsync(JobId).WaitAsync(Bound));

        Assert.Equal(Station.You, Saved.Station);
        Assert.Empty(_events);
    }

    [Fact]
    public async Task PollAsync_TargetMoved_MarksTheJobAndClearsTheMarkWhenItStopsMoving()
    {
        WithOpenChange();
        _stateResults.Enqueue(ChangeState("open", targetMoved: true));

        await Poll();
        Assert.True(_service.IsTargetMoved(JobId));
        Assert.Equal(Station.Deliver, Saved.Station);

        await Poll();
        Assert.False(_service.IsTargetMoved(JobId));
    }

    [Fact]
    public async Task Resync_WithMovedTarget_RepeatsSyncGatePublishAndClearsTheMark()
    {
        WithOpenChange();
        _stateResults.Enqueue(ChangeState("open", targetMoved: true));
        await Poll();
        _events.Clear();

        JobRecord pending = _service.Resync(JobId);
        Assert.True(pending.IsDeliveryPending);
        _publishResults.Enqueue(Published(NewChangeUrl));

        JobRecord job = await Deliver();

        Assert.Equal([StateEvent, SyncEvent, GateEvent, PublishEvent], _events);
        Assert.Equal(NewChangeUrl, job.ChangeUrl);
        Assert.False(job.IsDeliveryPending);
        Assert.False(_service.IsTargetMoved(JobId));
    }

    [Fact]
    public void Resync_WithoutAnOpenChange_IsRefused()
    {
        Save(Base() with { Station = Station.Deliver, IsDeliveryPending = true });

        Assert.Throws<IllegalJobMoveException>(() => _service.Resync(JobId));
    }

    [Fact]
    public void Resync_Twice_RefusesTheSecondClick()
    {
        WithOpenChange();
        _service.Resync(JobId);

        Assert.Throws<IllegalJobMoveException>(() => _service.Resync(JobId));
    }

    [Fact]
    public async Task PollAsync_BranchMoved_MarksTheJobAndClearsTheMarkWhenItStopsMoving()
    {
        WithOpenChange();
        _stateResults.Enqueue(ChangeState("open", branchMoved: true));

        await Poll();
        Assert.True(_service.IsBranchMoved(JobId));
        Assert.False(_service.IsTargetMoved(JobId));
        Assert.Equal(Station.Deliver, Saved.Station);

        await Poll();
        Assert.False(_service.IsBranchMoved(JobId));
    }

    [Fact]
    public async Task TakeBranchHeadAsync_ScriptTakesTheCommits_ReturnsTheJobToYouWithThemInTheReason()
    {
        WithOpenChange();
        _stateResults.Enqueue(ChangeState("open", branchMoved: true));
        await Poll();
        _events.Clear();
        _takeResults.Enqueue(Script(0, """{"step":"Take","commit":"dc0c9f8aa11","commits":[{"sha":"dc0c9f8aa11bb22","subject":"fix(agent): keep the key"},{"sha":"1234567890","subject":"docs: note it"}],"files":["a.cs"]}"""));

        JobRecord job = await _service.TakeBranchHeadAsync(JobId).WaitAsync(Bound);

        Assert.Equal([TakeEvent], _events);
        Assert.Equal([JobId], _stopsBeforeMerge);
        Assert.Equal(Station.You, job.Station);
        Assert.Equal("Commits came into the job branch from outside the factory: dc0c9f8 fix(agent): keep the key; 1234567 docs: note it. Review them, then Post.", job.Reason);
        Assert.Equal(ChangeUrl, job.ChangeUrl);
        Assert.Null(job.ChangeNextStep);
        Assert.Equal(Station.You, Saved.Station);
        Assert.False(_service.IsBranchMoved(JobId));
    }

    [Fact]
    public async Task TakeBranchHeadAsync_CommitsTaken_StoresTheNewFingerprintSoTheNextPostGoesThrough()
    {
        Save(Base() with { Station = Station.Deliver, ChangeUrl = ChangeUrl, ChangeNextStep = NextStep, GateFingerprint = await FingerprintNowAsync() });
        File.WriteAllText(Path.Combine(_worktree, "taken.txt"), "from outside the factory\n");

        JobRecord job = await _service.TakeBranchHeadAsync(JobId).WaitAsync(Bound);

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(await FingerprintNowAsync(), job.GateFingerprint);
        Assert.Equal(Station.Deliver, (await Post()).Station);
    }

    [Fact]
    public async Task TakeBranchHeadAsync_ScriptRefuses_KeepsTheJobAtDeliverAndNamesTheConflicts()
    {
        WithOpenChange();
        _takeResults.Enqueue(Script(1, """{"conflicts":["src/a.cs","src/b.cs"]}""", "The job branch conflicts with the worktree."));

        JobActionRefusedException refusal = await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.TakeBranchHeadAsync(JobId).WaitAsync(Bound));

        Assert.Contains("The job branch conflicts with the worktree.", refusal.Message);
        Assert.Contains("src/a.cs, src/b.cs", refusal.Message);
        Assert.Equal(Station.Deliver, Saved.Station);
        Assert.Equal(NextStep, Saved.ChangeNextStep);
    }

    [Fact]
    public async Task TakeBranchHeadAsync_JobNotDelivered_IsRefusedAndRunsNothing()
    {
        Save(Base() with { Station = Station.You, ChangeUrl = ChangeUrl });

        await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.TakeBranchHeadAsync(JobId).WaitAsync(Bound));

        Assert.Empty(_events);
        Assert.Empty(_stopsBeforeMerge);
        Assert.Equal(Station.You, Saved.Station);
    }

    [Fact]
    public async Task TakeBranchHeadAsync_MergeSent_IsRefusedAndRunsNothing()
    {
        Save(Base() with { Station = Station.Deliver, ChangeUrl = ChangeUrl, ChangeNextStep = NextStep, MergeSentAt = DateTimeOffset.UtcNow });

        JobActionRefusedException refusal = await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.TakeBranchHeadAsync(JobId).WaitAsync(Bound));

        Assert.Contains("The merge already went through", refusal.Message);
        Assert.Empty(_events);
    }

    [Fact]
    public async Task MergeAsync_ChangeStillOpen_RunsTheScriptOnceAndMarksTheMergeSent()
    {
        WithOpenChange();
        List<string> folders = [];

        JobRecord job = await _service.MergeAsync(JobId, (folder, _) =>
        {
            folders.Add(folder);

            return Task.FromResult(Script(0, """{"change":"merged"}"""));
        }).WaitAsync(Bound);

        Assert.Equal([JobFolder], folders);
        Assert.Equal(Station.Deliver, job.Station);
        Assert.NotNull(job.MergeSentAt);
        Assert.Equal(job.MergeSentAt, Saved.MergeSentAt);
        Assert.False(DeliveryService.WaitsForMerge(Saved));
        Assert.Equal([StateEvent], _events);
    }

    [Fact]
    public async Task MergeAsync_ChangeStateSaysMerged_MovesTheJobToMergedAtOnce()
    {
        WithOpenChange();
        _stateResults.Enqueue(ChangeState("merged"));

        JobRecord job = await _service.MergeAsync(JobId, (_, _) => Task.FromResult(Script(0))).WaitAsync(Bound);

        Assert.Equal(Station.Merged, job.Station);
        Assert.Equal(Station.Merged, Saved.Station);
        Assert.Null(Saved.MergeSentAt);
    }

    [Fact]
    public async Task MergeAsync_ChangeStateFails_KeepsTheMarkAndTheProblem()
    {
        WithOpenChange();
        _stateResults.Enqueue(Script(2, stderr: "host is down"));

        JobRecord job = await _service.MergeAsync(JobId, (_, _) => Task.FromResult(Script(0))).WaitAsync(Bound);

        Assert.Equal(Station.Deliver, job.Station);
        Assert.NotNull(Saved.MergeSentAt);
        Assert.True(_service.JobProblems.ContainsKey(JobId));
    }

    [Fact]
    public async Task MergeAsync_Twice_RefusesTheSecondAndRunsNoScript()
    {
        WithOpenChange();
        int calls = 0;
        Task<ScriptResult> Merge(string folder, CancellationToken token)
        {
            calls++;

            return Task.FromResult(Script(0));
        }

        await _service.MergeAsync(JobId, Merge).WaitAsync(Bound);
        JobActionRefusedException ex = await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.MergeAsync(JobId, Merge).WaitAsync(Bound));

        Assert.Equal("The merge already went through. The board moves the job when the code host confirms.", ex.Message);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Feedback_MergeSent_IsRefusedAndStoresNothing()
    {
        WithOpenChange();
        await _service.MergeAsync(JobId, (_, _) => Task.FromResult(Script(0))).WaitAsync(Bound);

        JobActionRefusedException ex = Assert.Throws<JobActionRefusedException>(() => _service.Feedback(JobId, "do more"));

        Assert.Contains("The merge already went through", ex.Message);
        Assert.Equal(Station.Deliver, Saved.Station);
        Assert.False(File.Exists(JobFile(DeliveryService.FeedbackFileName)));
    }

    [Fact]
    public async Task PollAsync_MergeSentLongAgoAndChangeOpen_WaitsForHisMergeAgain()
    {
        _store.Save(WithOpenChange() with { MergeSentAt = DateTimeOffset.UtcNow.AddHours(-2) });

        await Poll();

        Assert.Equal(Station.Deliver, Saved.Station);
        Assert.Null(Saved.MergeSentAt);
        Assert.Contains("Merge again", Saved.Reason);
        Assert.True(DeliveryService.WaitsForMerge(Saved));
    }

    [Fact]
    public async Task PollAsync_MergeSentRecentlyAndChangeOpen_KeepsTheMark()
    {
        _store.Save(WithOpenChange() with { MergeSentAt = DateTimeOffset.UtcNow });

        await Poll();

        Assert.NotNull(Saved.MergeSentAt);
    }

    [Fact]
    public async Task PollAsync_MergeSentAndChangeMerged_MovesToMergedAndClearsTheMark()
    {
        _store.Save(WithOpenChange() with { MergeSentAt = DateTimeOffset.UtcNow.AddHours(-2) });
        _stateResults.Enqueue(ChangeState("merged"));

        await _service.PollAsync(NothingBusy).WaitAsync(Bound);

        Assert.Equal(Station.Merged, Saved.Station);
        Assert.Null(Saved.MergeSentAt);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task MergeAsync_ScriptFails_IsRefusedWithItsText(int exitCode)
    {
        WithOpenChange();

        JobActionRefusedException ex = await Assert.ThrowsAsync<JobActionRefusedException>(() =>
            _service.MergeAsync(JobId, (_, _) => Task.FromResult(Script(exitCode, stderr: "The code host refused: SHA does not match\n"))).WaitAsync(Bound));

        Assert.Contains("The code host refused: SHA does not match", ex.Message);
        Assert.Contains($"exit code {exitCode}", ex.Message);
        Assert.Equal(ChangeUrl, Saved.ChangeUrl);
        Assert.Null(Saved.MergeSentAt);
        Assert.Empty(_events);
    }

    [Fact]
    public async Task Post_JobActionStarting_IsRefusedAndStaysAtYou()
    {
        AtYou();
        _jobActionStarting = true;

        await Assert.ThrowsAsync<JobActionRefusedException>(Post);

        Assert.Equal(Station.You, Saved.Station);
    }

    [Fact]
    public void KeepLocal_JobActionStarting_IsRefusedAndStaysAtYou()
    {
        AtYou();
        _jobActionStarting = true;

        JobActionRefusedException ex = Assert.Throws<JobActionRefusedException>(() => _service.KeepLocal(JobId));

        Assert.Contains("then Keep local again", ex.Message);
        Assert.False(Saved.IsKeptLocal);
    }

    [Fact]
    public async Task RejectAsync_JobActionStarting_IsRefusedAndStaysAtYou()
    {
        AtYou();
        _jobActionStarting = true;

        JobActionRefusedException ex = await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.RejectAsync(JobId).WaitAsync(Bound));

        Assert.Contains("then Reject again", ex.Message);
        Assert.False(Saved.IsRejected);
        Assert.Equal(Station.You, Saved.Station);
    }

    [Fact]
    public async Task MergeAsync_WaitsForMerge_StopsTheJobActionsBeforeTheScript()
    {
        WithOpenChange();
        int stopsSeenByMerge = -1;

        await _service.MergeAsync(JobId, (_, _) =>
        {
            stopsSeenByMerge = _stopsBeforeMerge.Count;

            return Task.FromResult(Script(0));
        }).WaitAsync(Bound);

        Assert.Equal([JobId], _stopsBeforeMerge);
        Assert.Equal(1, stopsSeenByMerge);
    }

    [Fact]
    public async Task MergeAsync_JobActionStarting_IsRefusedAndRunsNoScript()
    {
        WithOpenChange();
        _jobActionStarting = true;
        int calls = 0;

        await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.MergeAsync(JobId, (_, _) =>
        {
            calls++;

            return Task.FromResult(Script(0));
        }).WaitAsync(Bound));

        Assert.Equal(0, calls);
        Assert.Equal(ChangeUrl, Saved.ChangeUrl);
    }

    [Fact]
    public async Task MergeAsync_DeliveryPendingOrNoChange_IsRefusedAndRunsNothing()
    {
        int calls = 0;
        Task<ScriptResult> Merge(string folder, CancellationToken token)
        {
            calls++;

            return Task.FromResult(Script(0));
        }

        WithOpenChange();
        _service.Resync(JobId);
        await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.MergeAsync(JobId, Merge).WaitAsync(Bound));
        AtYou();
        await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.MergeAsync(JobId, Merge).WaitAsync(Bound));

        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("merged", Station.Merged)]
    [InlineData("closed", Station.You)]
    public async Task DeliverAsync_ResyncAfterHeActedInTheCodeHost_PushesNothing(string state, Station expected)
    {
        WithOpenChange();
        _service.Resync(JobId);
        _stateResults.Enqueue(ChangeState(state));

        JobRecord job = await Deliver();

        Assert.Equal([StateEvent], _events);
        Assert.Equal(expected, job.Station);
        Assert.False(job.IsDeliveryPending);
    }

    [Fact]
    public async Task DeliverAsync_ResyncWithUnreadableChangeState_ParksWithoutPushing()
    {
        WithOpenChange();
        _service.Resync(JobId);
        _stateResults.Enqueue(Script(2, stderr: "host is down"));

        JobRecord job = await Deliver();

        Assert.Equal([StateEvent], _events);
        Assert.Equal(ParkReason.Environment, job.ParkedFor);
        Assert.Contains("host is down", job.Reason);
    }

    [Fact]
    public async Task DeliverAsync_ResyncGateFails_ReturnsToBuildAndKeepsTheOpenChange()
    {
        WithOpenChange();
        _service.Resync(JobId);
        _checksResults.Enqueue(Script(1));

        JobRecord job = await Deliver();

        Assert.Equal(Station.Build, job.Station);
        Assert.Equal(ChangeUrl, job.ChangeUrl);
        Assert.False(job.IsDeliveryPending);
    }

    [Fact]
    public async Task Post_AfterFailedResync_UpdatesTheSameOpenChange()
    {
        Save(Base() with { Station = Station.You, ChangeUrl = ChangeUrl, ChangeNextStep = NextStep });

        JobRecord approved = await Post();
        Assert.True(approved.IsDeliveryPending);
        Assert.Single(_service.GetPendingDeliveries());

        JobRecord job = await Deliver();

        Assert.Equal([StateEvent, SyncEvent, GateEvent, PublishEvent], _events);
        Assert.Equal(ChangeUrl, job.ChangeUrl);
    }

    public static TheoryData<Station, ParkReason?> StationsAfterAFailedResync()
    {
        return new TheoryData<Station, ParkReason?>
        {
            { Station.Build, null },
            { Station.Build, ParkReason.Question },
            { Station.Build, ParkReason.Command },
            { Station.Build, ParkReason.UsageLimit },
            { Station.Verify, null },
            { Station.Verify, ParkReason.Environment },
            { Station.Review, ParkReason.UsageLimit },
            { Station.You, null },
            { Station.Deliver, ParkReason.Environment },
        };
    }

    [Theory]
    [MemberData(nameof(StationsAfterAFailedResync))]
    public async Task PollAsync_MergeWhileBackAtWorkAfterFailedResync_ReachesMergedAndFinishes(Station station, ParkReason? parkedFor)
    {
        Save(Base() with { Station = station, ParkedFor = parkedFor, Round = 2, ChangeUrl = ChangeUrl, ChangeNextStep = NextStep, Reason = "gate failed" });
        _stateResults.Enqueue(ChangeState("merged"));

        await Poll();

        Assert.Equal(Station.Merged, Saved.Station);
        Assert.Null(Saved.ParkedFor);
        Assert.Equal([StateEvent, Findings, CleanupEvent, ReleaseEvent], _events);
    }

    [Theory]
    [MemberData(nameof(StationsAfterAFailedResync))]
    public async Task PollAsync_CloseWhileBackAtWorkAfterFailedResync_ReturnsToYouAndKeepsTheWorktree(Station station, ParkReason? parkedFor)
    {
        Save(Base() with { Station = station, ParkedFor = parkedFor, Round = 2, ChangeUrl = ChangeUrl, ChangeNextStep = NextStep });
        _stateResults.Enqueue(ChangeState("closed"));

        await Poll();

        Assert.Equal(Station.You, Saved.Station);
        Assert.Null(Saved.ParkedFor);
        Assert.Null(Saved.ChangeUrl);
        Assert.Equal([StateEvent], _events);
    }

    [Fact]
    public async Task PollAsync_JobHeldByAStationRunner_IsSkippedUntilItStops()
    {
        Save(Base() with { Station = Station.Build, Round = 2, ChangeUrl = ChangeUrl });
        _stateResults.Enqueue(ChangeState("merged"));

        await Poll(new HashSet<string> { JobId });
        Assert.Empty(_events);
        Assert.Equal(Station.Build, Saved.Station);

        await Poll();
        Assert.Equal(Station.Merged, Saved.Station);
    }

    [Fact]
    public async Task PollAsync_JobWithoutOpenChange_ReadsNoChangeState()
    {
        AtYou();

        await Poll();

        Assert.Empty(_events);
        Assert.Equal(Station.You, Saved.Station);
    }

    [Fact]
    public async Task PollAsync_Merged_RunsFindingsThenCleanupThenReleasesBlockedJobs()
    {
        WithOpenChange();
        _stateResults.Enqueue(ChangeState("merged"));

        await Poll();

        JobRecord job = Saved;
        Assert.Equal(Station.Merged, job.Station);
        Assert.Equal([StateEvent, Findings, CleanupEvent, ReleaseEvent], _events);
        Assert.True(File.Exists(JobFile(DeliveryService.FindingsRunFileName)));
        Assert.True(File.Exists(JobFile(DeliveryService.CleanupFileName)));
        Assert.Empty(_service.JobProblems);
    }

    [Fact]
    public async Task PollAsync_FindingsRun_IsLoggedAndGetsTheJobsFolders()
    {
        WithOpenChange();
        _stateResults.Enqueue(ChangeState("merged"));

        await Poll();

        AgentRunRequest request = Assert.Single(_runner.Requests);
        Assert.Equal(_worktree, request.WorktreeFolder);
        Assert.Equal(JobFolder, request.JobFolder);
        RunLogEntry entry = JsonSerializer.Deserialize<RunLogEntry>(Assert.Single(File.ReadAllLines(JobFile(StationRunner.RunsFileName))), StationRunner.RunLogOptions)!;
        Assert.Equal(Findings, entry.Agent);
        Assert.Equal(Station.Merged, entry.Station);
    }

    [Fact]
    public async Task PollAsync_FinishedJob_RunsNothingAgain()
    {
        WithOpenChange();
        _stateResults.Enqueue(ChangeState("merged"));
        await Poll();
        _events.Clear();

        await Poll();

        Assert.Empty(_events);
    }

    [Theory]
    [InlineData(RunOutcome.SessionLimit)]
    [InlineData(RunOutcome.WeeklyLimit)]
    [InlineData(RunOutcome.UsageLimit)]
    [InlineData(RunOutcome.LoginFailure)]
    public async Task PollAsync_LimitDuringFindingsRun_StaysAtMergedAndRetriesWithNoMove(RunOutcome outcome)
    {
        WithOpenChange();
        _stateResults.Enqueue(ChangeState("merged"));
        _runner.Next((_, _) => Task.FromResult(Paused(outcome)));

        await Poll();

        Assert.Equal(Station.Merged, Saved.Station);
        Assert.Null(Saved.ParkedFor);
        Assert.Equal([StateEvent, Findings], _events);
        Assert.Contains("limit text", _service.JobProblems[JobId]);
        Assert.False(File.Exists(JobFile(DeliveryService.FindingsRunFileName)));

        await Poll();

        Assert.Equal([StateEvent, Findings, Findings, CleanupEvent, ReleaseEvent], _events);
        Assert.Equal(Station.Merged, Saved.Station);
        Assert.Empty(_service.JobProblems);
    }

    [Fact]
    public async Task PollAsync_LimitDuringFindingsRunThenRestart_RunsTheFindingsAgain()
    {
        WithOpenChange();
        _stateResults.Enqueue(ChangeState("merged"));
        _runner.Next((_, _) => Task.FromResult(Paused(RunOutcome.SessionLimit)));
        await Poll();

        await PollAndWrapUp(NewService());

        Assert.Equal([StateEvent, Findings, Findings, CleanupEvent, ReleaseEvent], _events);
    }

    [Fact]
    public async Task PollAsync_FindingsRunCrashes_KeepsTheProblemAndStillCleansUp()
    {
        WithOpenChange();
        _stateResults.Enqueue(ChangeState("merged"));
        _runner.Next((_, _) => Task.FromResult(new RunResult { Outcome = RunOutcome.Failed, ExitCode = 1, Message = "it crashed" }));

        await Poll();

        Assert.Equal([StateEvent, Findings, CleanupEvent, ReleaseEvent], _events);
        Assert.Contains("it crashed", File.ReadAllText(JobFile(DeliveryService.FindingsRunFileName)));
    }

    [Fact]
    public async Task PollAsync_FindingsFileWithoutResultWord_KeepsTheProblemAndStillCleansUp()
    {
        WithOpenChange();
        _stateResults.Enqueue(ChangeState("merged"));
        _runner.Next((runner, request) =>
        {
            File.WriteAllText(Path.Combine(request.JobFolder, DeliveryService.FindingsFileName), "# Findings\n");

            return Task.FromResult(FakeRunner.Ok());
        });

        await Poll();

        Assert.Contains("no result word", File.ReadAllText(JobFile(DeliveryService.FindingsRunFileName)));
        Assert.Contains(CleanupEvent, _events);
    }

    [Fact]
    public async Task PollAsync_CleanupFailsAfterMerge_RetriesCleanupOnlyAndThenReleases()
    {
        WithOpenChange();
        _stateResults.Enqueue(ChangeState("merged"));
        _cleanupResults.Enqueue(Script(2, stderr: "in use"));

        await Poll();

        Assert.Equal([StateEvent, Findings, CleanupEvent], _events);
        Assert.Contains("in use", _service.JobProblems[JobId]);

        await Poll();

        Assert.Equal([StateEvent, Findings, CleanupEvent, CleanupEvent, ReleaseEvent], _events);
        Assert.Empty(_service.JobProblems);
    }

    [Fact]
    public async Task PollAsync_Closed_ReturnsToYouAndAnotherPostOpensANewChange()
    {
        WithOpenChange();
        _stateResults.Enqueue(ChangeState("closed"));

        await Poll();

        JobRecord closed = Saved;
        Assert.Equal(Station.You, closed.Station);
        Assert.Contains("closed", closed.Reason);
        Assert.Null(closed.ChangeUrl);
        Assert.Equal([StateEvent], _events);

        await Post();
        _publishResults.Enqueue(Published(NewChangeUrl));
        JobRecord reopened = await Deliver();

        Assert.Equal(NewChangeUrl, reopened.ChangeUrl);
    }

    public static TheoryData<int, string> UnreadableChangeStates()
    {
        return new TheoryData<int, string>
        {
            { 1, string.Empty },
            { 2, string.Empty },
            { 0, string.Empty },
            { 0, """{"state":"draft"}""" },
            { 0, """["open"]""" },
        };
    }

    [Theory]
    [MemberData(nameof(UnreadableChangeStates))]
    public async Task PollAsync_UnreadableChangeState_KeepsTheJobAndTheNextPollRecovers(int exitCode, string stdout)
    {
        WithOpenChange();
        _stateResults.Enqueue(Script(exitCode, stdout, "host is down"));

        await Poll();

        Assert.Equal(Station.Deliver, Saved.Station);
        Assert.Null(Saved.ParkedFor);
        Assert.Contains("change-state", _service.JobProblems[JobId]);

        await Poll();

        Assert.Empty(_service.JobProblems);
    }

    [Fact]
    public async Task PollAsync_OneJobThrows_OtherJobsStillMove()
    {
        WithOpenChange();
        Save(Base() with { Id = "job-0", Station = Station.Merged, ChangeUrl = ChangeUrl });
        _runner.Next((_, _) => throw new ArgumentException("refused rule"));
        _stateResults.Enqueue(ChangeState("merged"));

        await Poll();

        Assert.Contains("refused rule", _service.JobProblems["job-0"]);
        Assert.Equal(Station.Merged, Saved.Station);
    }

    [Fact]
    public async Task PollAsync_Merged_ReleasesAJobThatWaitsOnItsBlockerThroughTheQueue()
    {
        bool blockerDone = false;
        Task<ScriptResult> Tickets(string? url, CancellationToken cancellationToken)
        {
            JsonArray tickets = [new JsonObject { ["id"] = "t2", ["url"] = "https://tracker.test/t2", ["startMode"] = "auto", ["blockersDone"] = blockerDone }];

            return Task.FromResult(Script(0, tickets.ToJsonString()));
        }

        QueueService queue = new(Tickets, _store, _machine, concurrency: 1);
        await queue.PollAsync().WaitAsync(Bound);
        Assert.Equal(ParkReason.Blocker, Assert.Single(_store.LoadAll()).ParkedFor);

        WithOpenChange();
        _stateResults.Enqueue(ChangeState("merged"));
        DeliveryService service = new(_store, _machine, NewStation(), FakeDeliver, FakeChangeState, (_, _) =>
        {
            blockerDone = true;

            return Task.FromResult(Script(0));
        }, queue.PollAsync, FakeStopJobActions, IsJobActionStarting, FakeStopJobActionsBeforeMerge);

        await PollAndWrapUp(service);

        JobRecord released = _store.LoadAll().Single(job => job.TicketId == "t2");
        Assert.Null(released.ParkedFor);
        Assert.Equal(Station.Queue, released.Station);
    }

    [Fact]
    public async Task WholeDelivery_RealTextFileScripts_ReachesMergedAndRemovesTheWorktree()
    {
        string client = Path.Combine(_root, "textfile");
        CopyFolder(FindTextFileClient(), client);
        ClientConfig config = ClientConfig.Load(client);
        ClientScripts scripts = new(config);
        JobStore store = new(Path.Combine(client, "jobs"));
        StationRunner station = new(config, store, _machine, _runner, scripts.PrepareAsync, scripts.ChecksAsync, _commonAgents);
        QueueService queue = new(scripts.TicketsAsync, store, _machine, config.Concurrency);
        DeliveryService service = new(store, _machine, station, scripts.DeliverAsync, scripts.ChangeStateAsync, scripts.CleanupAsync, queue.PollAsync, FakeStopJobActions, IsJobActionStarting, FakeStopJobActionsBeforeMerge);

        await queue.PollAsync().WaitAsync(Bound);
        await queue.StartAsync(queue.PendingManual.Single(ticket => ticket.Id == "2").Url).WaitAsync(Bound);
        Assert.Equal(ParkReason.Blocker, store.LoadAll().Single(job => job.TicketId == "2").ParkedFor);

        const string jobId = "1";
        string jobFolder = store.GetJobFolder(jobId);
        ScriptResult prepared = await scripts.PrepareAsync(jobFolder).WaitAsync(Bound);
        Assert.Equal(ScriptOutcome.Success, prepared.Outcome);
        string worktree = prepared.Json!.Value.GetProperty("worktree").GetString()!;
        File.WriteAllText(Path.Combine(worktree, "greeting.txt"), "Hello.\n");
        File.WriteAllText(Path.Combine(jobFolder, StationRunner.DeliveryFileName), DeliveryText);
        store.Save(store.Load(jobId)! with { Station = Station.You, Round = 1, WorktreeFolder = worktree, TargetBranch = "main", RoutedBuilderModel = "sonnet", Risk = JobRisk.Low });

        await service.PostAsync(jobId).WaitAsync(Bound);
        JobRecord delivered = await service.DeliverAsync(jobId).WaitAsync(Bound);

        Assert.True(delivered.ChangeUrl is not null, delivered.Reason);
        Assert.Contains("change.txt", delivered.ChangeUrl);
        Assert.Contains("merge --ff-only job", delivered.ChangeNextStep);

        string repo = Path.Combine(jobFolder, "repo");
        await service.PollAsync(NothingBusy).WaitAsync(Bound);
        Assert.Equal(Station.Deliver, store.Load(jobId)!.Station);
        Assert.False(service.IsTargetMoved(jobId));

        Git(repo, "merge", "-q", "--ff-only", "job");
        await PollAndWrapUp(service);

        Assert.Equal(Station.Merged, store.Load(jobId)!.Station);
        Assert.False(Directory.Exists(worktree));
        Assert.True(File.Exists(Path.Combine(client, "tickets", "1.done")));
        Assert.Null(store.LoadAll().Single(job => job.TicketId == "2").ParkedFor);
    }

    private static void CopyFolder(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        }

        foreach (string folder in Directory.GetDirectories(source).Where(folder => Path.GetFileName(folder) != "jobs"))
        {
            CopyFolder(folder, Path.Combine(target, Path.GetFileName(folder)));
        }
    }

    private static string FindTextFileClient()
    {
        DirectoryInfo? folder = new(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "SoftwareFactory.slnx")))
        {
            folder = folder.Parent;
        }

        return Path.Combine(folder?.FullName ?? throw new InvalidOperationException("Repo root not found."), "clients", "textfile");
    }

    /// <summary>Stands in for Claude in the findings run. Unless a test scripted the next run, it writes the findings file like the agent would.</summary>
    private sealed class FakeRunner(List<string> events) : IAgentRunner
    {
        public delegate Task<RunResult> Step(FakeRunner runner, AgentRunRequest request);

        private readonly Queue<Step> _steps = new();

        public List<AgentRunRequest> Requests { get; } = [];

        public IReadOnlyList<string> Roles => [.. Requests.Select(request => request.CommonPrompt["prompt of ".Length..])];

        public static RunResult Ok()
        {
            return new RunResult { Outcome = RunOutcome.Succeeded, ExitCode = 0, Message = "READY" };
        }

        public void Next(Step step)
        {
            _steps.Enqueue(step);
        }

        public async Task<RunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            events.Add(request.CommonPrompt["prompt of ".Length..]);
            if (_steps.TryDequeue(out Step? step))
            {
                return await step(this, request);
            }

            File.WriteAllText(Path.Combine(request.JobFolder, DeliveryService.FindingsFileName), "# Findings\n\nREADY\n");

            return Ok();
        }
    }
}
