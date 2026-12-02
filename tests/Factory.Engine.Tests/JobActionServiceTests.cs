using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Engine.Clients;
using Factory.Engine.Jobs;
using Factory.Engine.Orchestration;
using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

public sealed class JobActionServiceTests : IDisposable
{
    private const string JobId = "job-1";
    private const string MarkerFile = "action-sandbox.json";
    private const string StoppedFile = "stopped.txt";
    private const string StopScript = """
        #Requires -Version 7
        param([Parameter(Mandatory)][string]$JobFolder)
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        Set-Content -LiteralPath (Join-Path $JobFolder 'stopped.txt') -Value 'stopped'
        '{}'
        """;

    private const string SlowStartScript = """
        #Requires -Version 7
        param([Parameter(Mandatory)][string]$JobFolder)
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        Start-Sleep -Seconds 120
        '{}'
        """;

    private const string FailsForOneJobStopScript = """
        #Requires -Version 7
        param([Parameter(Mandatory)][string]$JobFolder)
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        if ((Split-Path -Leaf $JobFolder) -eq 'job-1') { [Console]::Error.WriteLine('stuck'); exit 2 }
        '{}'
        """;

    private const string StuckStopScript = """
        #Requires -Version 7
        param([Parameter(Mandatory)][string]$JobFolder)
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        Set-Content -LiteralPath (Join-Path $JobFolder 'stuck.pid') -Value $PID
        Start-Sleep -Seconds 120
        '{}'
        """;

    private const string NoTicketsScript = """
        #Requires -Version 7
        param([string]$Url)
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        '[]'
        """;

    private const string DeliveryText = """{"commitMessage":"fix: x","changeTitle":"Fix x","changeDescription":"It fixes x."}""";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private const string WebAppTicket = "team/web-app#1";
    private static readonly JobActionConfig Sandbox = new("sandbox", "Open sandbox", "start.ps1", "stop.ps1", ["team/web-app"]);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-actions-" + Guid.NewGuid().ToString("N"));
    private readonly JobStore _store;
    private readonly List<string> _calls = [];
    private readonly Queue<ScriptResult> _results = new();
    private readonly JobActionService _service;
    private TaskCompletionSource? _holdStart;
    private Action? _onStart;
    private bool _workRunning;

    public JobActionServiceTests()
    {
        _store = new JobStore(Path.Combine(_root, "jobs"));
        _service = NewService(TimeSpan.FromHours(1));
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root))
        {
            return;
        }

        foreach (string file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task StartAsync_AtYouWithSurface_RunsScriptAndKeepsItsOutput()
    {
        AddJob(Station.You);
        _results.Enqueue(Script(0, """{"pages":["http://localhost:1/page"]}"""));

        ScriptResult result = await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        Assert.Equal(ScriptOutcome.Success, result.Outcome);
        Assert.Equal(["start"], _calls);
        JobActionView view = Assert.Single(_service.ForJob(_store.Load(JobId)!));
        Assert.True(view.IsRunning);
        Assert.False(view.IsStarting);
        Assert.Equal("http://localhost:1/page", view.Output!.Value.GetProperty("pages")[0].GetString());
    }

    [Theory]
    [InlineData(Station.Build, false)]
    [InlineData(Station.Deliver, false)]
    [InlineData(Station.You, true)]
    public async Task StartAsync_NeitherAtYouNorParked_IsRefusedAndRunsNothing(Station station, bool rejected)
    {
        AddJob(station, job => job with { IsRejected = rejected, IsDeliveryPending = true });

        await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.StartAsync(JobId, Sandbox).WaitAsync(Bound));

        Assert.Empty(_calls);
        Assert.False(MarkerExists());
    }

    [Fact]
    public async Task StartAsync_AtDeliverWithNoDeliveryToRun_RunsTheScriptAndOffersStop()
    {
        AddJob(Station.Deliver, job => job with { ChangeUrl = "https://host.test/change/1" });

        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        Assert.Equal(["start"], _calls);
        Assert.True(Assert.Single(_service.ForJob(_store.Load(JobId)!)).IsRunning);
        Assert.Empty(_service.GetJobsToStop());
    }

    [Theory]
    [InlineData(Station.Build, false)]
    [InlineData(Station.Deliver, true)]
    public async Task StopIfJobMovedOnAsync_DeliveredJobSentBackOrRedelivered_StopsAndClearsTheMarker(Station station, bool isDeliveryPending)
    {
        AddJob(Station.Deliver, job => job with { ChangeUrl = "https://host.test/change/1" });
        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);
        _store.Save(_store.Load(JobId)! with { Station = station, IsDeliveryPending = isDeliveryPending });

        await _service.StopIfJobMovedOnAsync(JobId).WaitAsync(Bound);

        Assert.Equal(["start", "stop"], _calls);
        Assert.False(MarkerExists());
    }

    [Theory]
    [InlineData(ParkReason.Blocker, Station.Queue)]
    [InlineData(ParkReason.Question, Station.Spec)]
    [InlineData(ParkReason.Command, Station.Build)]
    [InlineData(ParkReason.UsageLimit, Station.Review)]
    [InlineData(ParkReason.Environment, Station.Deliver)]
    public async Task StartAsync_ParkedWithWorktree_RunsTheScript(ParkReason reason, Station station)
    {
        AddJob(station, job => job with { ParkedFor = reason, WorktreeFolder = "worktree" });
        Assert.False(Assert.Single(_service.ForJob(_store.Load(JobId)!)).IsRunning);

        ScriptResult result = await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        Assert.Equal(ScriptOutcome.Success, result.Outcome);
        Assert.Equal(["start"], _calls);
        Assert.True(Assert.Single(_service.ForJob(_store.Load(JobId)!)).IsRunning);
        Assert.True(_service.HasRunningAction(JobId));
    }

    [Fact]
    public async Task StartAsync_ParkedWithoutWorktree_IsRefused()
    {
        AddJob(Station.Queue, job => job with { ParkedFor = ParkReason.Environment });

        await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.StartAsync(JobId, Sandbox).WaitAsync(Bound));

        Assert.Empty(_calls);
        Assert.Empty(_service.ForJob(_store.Load(JobId)!));
    }

    [Fact]
    public async Task StartAsync_ParkedAndRejected_IsRefused()
    {
        AddJob(Station.You, job => job with { ParkedFor = ParkReason.Environment, WorktreeFolder = "worktree", IsRejected = true });

        await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.StartAsync(JobId, Sandbox).WaitAsync(Bound));

        Assert.Empty(_calls);
        Assert.Empty(_service.ForJob(_store.Load(JobId)!));
    }

    [Fact]
    public async Task StartAsync_ParkedWhileWorkRuns_IsRefusedAndNotOffered()
    {
        AddJob(Station.Build, job => job with { ParkedFor = ParkReason.UsageLimit, WorktreeFolder = "worktree" });
        _workRunning = true;

        await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.StartAsync(JobId, Sandbox).WaitAsync(Bound));

        Assert.Empty(_calls);
        Assert.False(MarkerExists());
        Assert.Empty(_service.ForJob(_store.Load(JobId)!));
    }

    [Fact]
    public async Task StartAsync_AtYouWhileWorkEnds_StillRuns()
    {
        AddJob(Station.You);
        _workRunning = true;

        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        Assert.Equal(["start"], _calls);
    }

    [Theory]
    [InlineData("team/other#1")]
    [InlineData("team/web-app.ui#1")]
    [InlineData("job-1")]
    public async Task StartAsync_ParkedAndProjectNotOffered_IsRefused(string ticketId)
    {
        AddJob(Station.Build, job => job with { ParkedFor = ParkReason.Question, WorktreeFolder = "worktree" }, ticketId);

        await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.StartAsync(JobId, Sandbox).WaitAsync(Bound));

        Assert.Empty(_calls);
        Assert.Empty(_service.ForJob(_store.Load(JobId)!));
    }

    [Fact]
    public async Task StartAsync_ActionWithoutProjects_RunsOnAJobOfAnyProject()
    {
        JobActionConfig everywhere = Sandbox with { Projects = null };
        JobActionService service = new(new ClientConfig { JobActions = [everywhere] }, _store, RunScript, TimeSpan.FromHours(1), _ => false);
        AddJob(Station.You, ticketId: "job-1");

        Assert.False(Assert.Single(service.ForJob(_store.Load(JobId)!)).IsRunning);
        await service.StartAsync(JobId, everywhere).WaitAsync(Bound);

        Assert.Equal(["start"], _calls);
    }

    [Fact]
    public async Task StartAsync_ParkedAndAlreadyRunning_IsRefused()
    {
        AddJob(Station.Build, job => job with { ParkedFor = ParkReason.Question, WorktreeFolder = "worktree" });
        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.StartAsync(JobId, Sandbox).WaitAsync(Bound));

        Assert.Equal(["start"], _calls);
    }

    [Theory]
    [InlineData("team/other#1")]
    [InlineData("team/web-app.ui#1")]
    [InlineData("job-1")]
    public async Task StartAsync_ProjectNotOffered_IsRefused(string ticketId)
    {
        AddJob(Station.You, ticketId: ticketId);

        await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.StartAsync(JobId, Sandbox).WaitAsync(Bound));

        Assert.Empty(_calls);
        Assert.Empty(_service.ForJob(_store.Load(JobId)!));
    }

    [Fact]
    public async Task StartAsync_AlreadyRunning_IsRefused()
    {
        AddJob(Station.You);
        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.StartAsync(JobId, Sandbox).WaitAsync(Bound));

        Assert.Equal(["start"], _calls);
    }

    [Fact]
    public async Task StartAsync_ScriptFails_LeavesNoMarkerAndOffersItAgain()
    {
        AddJob(Station.You);
        _results.Enqueue(Script(1, stderr: "no port"));

        ScriptResult result = await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        Assert.Equal(ScriptOutcome.Failure, result.Outcome);
        Assert.False(MarkerExists());
        Assert.False(Assert.Single(_service.ForJob(_store.Load(JobId)!)).IsRunning);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task StartAsync_ScriptFailsByItself_RunsNoStop(int exitCode)
    {
        AddJob(Station.You);
        _results.Enqueue(Script(exitCode, stderr: "cleaned up"));

        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        Assert.Equal(["start"], _calls);
        Assert.False(MarkerExists());
    }

    [Fact]
    public async Task StartAsync_EngineKilledTheStart_RunsTheStopAndClearsTheMarker()
    {
        AddJob(Station.You);
        _results.Enqueue(KilledStart());

        ScriptResult result = await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        Assert.True(result.WasKilled);
        Assert.Equal(ScriptOutcome.EnvironmentFailure, result.Outcome);
        Assert.Equal(["start", "stop"], _calls);
        Assert.False(MarkerExists());
        Assert.False(_service.Problems.ContainsKey(JobId));
        Assert.False(Assert.Single(_service.ForJob(_store.Load(JobId)!)).IsRunning);
    }

    [Fact]
    public async Task StartAsync_EngineKilledTheStartAndTheStopFails_KeepsTheMarkerUntilAStopSucceeds()
    {
        AddJob(Station.You);
        _results.Enqueue(KilledStart());
        _results.Enqueue(Script(2, stderr: "stuck"));

        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        Assert.True(MarkerExists());
        Assert.Contains("stuck", _service.Problems[JobId]);
        Assert.True(_service.HasRunningAction(JobId));
        JobActionView view = Assert.Single(_service.ForJob(_store.Load(JobId)!));
        Assert.True(view.IsRunning);
        Assert.False(view.IsStarting);
        await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.StartAsync(JobId, Sandbox).WaitAsync(Bound));

        await _service.StopAsync(JobId, Sandbox).WaitAsync(Bound);

        Assert.Equal(["start", "stop", "stop"], _calls);
        Assert.False(MarkerExists());
        Assert.False(_service.Problems.ContainsKey(JobId));
    }

    [Fact]
    public async Task StartAsync_EngineKilledTheStartAndTheJobMovedOn_ARepeatedStopClearsTheMarker()
    {
        JobActionService service = NewService(TimeSpan.Zero);
        AddJob(Station.You);
        _results.Enqueue(KilledStart());
        _results.Enqueue(Script(2, stderr: "stuck"));
        await service.StartAsync(JobId, Sandbox).WaitAsync(Bound);
        _store.Save(_store.Load(JobId)! with { Station = Station.Build });
        Assert.Equal([JobId], service.GetJobsToStop());

        await service.StopIfJobMovedOnAsync(JobId).WaitAsync(Bound);

        Assert.False(MarkerExists());
    }

    [Fact]
    public async Task StopAsync_Running_RunsScriptAndClearsTheMarker()
    {
        AddJob(Station.You);
        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        await _service.StopAsync(JobId, Sandbox).WaitAsync(Bound);

        Assert.Equal(["start", "stop"], _calls);
        Assert.False(MarkerExists());
    }

    [Fact]
    public async Task StopAsync_AfterAStart_AddsTheStartAndTheStopToTheTimeline()
    {
        AddJob(Station.You);
        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        await _service.StopAsync(JobId, Sandbox).WaitAsync(Bound);
        await _service.StopAsync(JobId, Sandbox).WaitAsync(Bound);

        Assert.Equal(["action-started:sandbox", "action-stopped:sandbox"], ActionLines());
    }

    [Fact]
    public async Task StartAsync_ScriptFails_AddsTheStartAndTheStopToTheTimeline()
    {
        AddJob(Station.You);
        _results.Enqueue(Script(1, stderr: "no port"));

        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        Assert.Equal(["action-started:sandbox", "action-stopped:sandbox"], ActionLines());
    }

    [Fact]
    public async Task StopAsync_ScriptFails_AddsNoStopToTheTimeline()
    {
        AddJob(Station.You);
        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);
        _results.Enqueue(Script(2, stderr: "stuck"));

        await _service.StopAsync(JobId, Sandbox).WaitAsync(Bound);

        Assert.Equal(["action-started:sandbox"], ActionLines());
    }

    [Fact]
    public async Task StopIfJobMovedOnAsync_JobStillAtYou_LeavesItRunning()
    {
        AddJob(Station.You);
        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        await _service.StopIfJobMovedOnAsync(JobId).WaitAsync(Bound);

        Assert.Equal(["start"], _calls);
        Assert.True(MarkerExists());
        Assert.Empty(_service.GetJobsToStop());
    }

    [Theory]
    [InlineData(Station.Build, false)]
    [InlineData(Station.Deliver, false)]
    [InlineData(Station.Merged, false)]
    [InlineData(Station.You, true)]
    public async Task StopIfJobMovedOnAsync_JobLeft_StopsAndClearsTheMarker(Station station, bool rejected)
    {
        AddJob(Station.You);
        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);
        _store.Save(_store.Load(JobId)! with { Station = station, IsRejected = rejected, IsDeliveryPending = true });
        Assert.Equal([JobId], _service.GetJobsToStop());

        await _service.StopIfJobMovedOnAsync(JobId).WaitAsync(Bound);

        Assert.Equal(["start", "stop"], _calls);
        Assert.False(MarkerExists());
        Assert.Empty(_service.GetJobsToStop());
    }

    [Fact]
    public async Task StopIfJobMovedOnAsync_JobStillParked_LeavesItRunning()
    {
        AddJob(Station.Build, job => job with { ParkedFor = ParkReason.Question, WorktreeFolder = "worktree" });
        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        await _service.StopIfJobMovedOnAsync(JobId).WaitAsync(Bound);

        Assert.Equal(["start"], _calls);
        Assert.True(MarkerExists());
        Assert.Empty(_service.GetJobsToStop());
    }

    [Theory]
    [InlineData(ParkReason.Blocker, Station.Queue, Station.Queue)]
    [InlineData(ParkReason.Question, Station.Build, Station.Build)]
    [InlineData(ParkReason.Command, Station.Build, Station.Build)]
    [InlineData(ParkReason.UsageLimit, Station.Review, Station.Review)]
    [InlineData(ParkReason.Environment, Station.Deliver, Station.Merged)]
    public async Task StopIfJobMovedOnAsync_ParkedJobMovedOn_StopsAndClearsTheMarker(ParkReason reason, Station parkedAt, Station movedTo)
    {
        AddJob(parkedAt, job => job with { ParkedFor = reason, WorktreeFolder = "worktree" });
        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);
        _store.Save(_store.Load(JobId)! with { ParkedFor = null, Station = movedTo });
        Assert.Equal([JobId], _service.GetJobsToStop());

        await _service.StopIfJobMovedOnAsync(JobId).WaitAsync(Bound);

        Assert.Equal(["start", "stop"], _calls);
        Assert.False(MarkerExists());
        Assert.False(_service.HasRunningAction(JobId));
    }

    [Fact]
    public async Task StopIfJobMovedOnAsync_StartHoldsTheGateWithNoMarkerYet_WaitsForTheStartThenStops()
    {
        AddJob(Station.Build, job => job with { ParkedFor = ParkReason.Question, WorktreeFolder = "worktree" });
        using SemaphoreSlim scriptEntered = new(0);
        _holdStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _onStart = () => scriptEntered.Release();
        Task<ScriptResult> start = _service.StartAsync(JobId, Sandbox);
        await scriptEntered.WaitAsync(Bound);
        File.Delete(Path.Combine(_store.GetJobFolder(JobId), MarkerFile));
        _store.Save(_store.Load(JobId)! with { ParkedFor = null });

        Task stop = _service.StopIfJobMovedOnAsync(JobId);
        await Task.Delay(100);
        Assert.False(stop.IsCompleted);
        _holdStart.SetResult();
        await Task.WhenAll(start, stop).WaitAsync(Bound);

        Assert.Equal(["start", "stop"], _calls);
        Assert.False(MarkerExists());
    }

    [Fact]
    public async Task StopForJobAsync_StartStillRunning_IsRefusedAndKeepsTheStart()
    {
        AddJob(Station.Deliver, job => job with { ChangeUrl = "https://host.test/change/1", ChangeNextStep = "Merge it" });
        _holdStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ScriptResult> start = _service.StartAsync(JobId, Sandbox);
        Assert.True(_service.IsStarting(JobId));

        await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.StopForJobAsync(JobId).WaitAsync(Bound));

        _holdStart.SetResult();
        await start.WaitAsync(Bound);
        Assert.False(_service.IsStarting(JobId));
        Assert.Equal(["start"], _calls);
        Assert.True(MarkerExists());
    }

    [Fact]
    public async Task StopForJobAsync_RunsAtDeliver_StopsAndClearsTheMarker()
    {
        AddJob(Station.Deliver, job => job with { ChangeUrl = "https://host.test/change/1", ChangeNextStep = "Merge it" });
        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        await _service.StopForJobAsync(JobId).WaitAsync(Bound);

        Assert.Equal(["start", "stop"], _calls);
        Assert.False(MarkerExists());
    }

    [Fact]
    public async Task StopForJobAsync_ScriptFails_IsRefusedAndKeepsTheMarker()
    {
        AddJob(Station.Deliver, job => job with { ChangeUrl = "https://host.test/change/1", ChangeNextStep = "Merge it" });
        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);
        _results.Enqueue(Script(2, stderr: "stuck"));

        JobActionRefusedException refused = await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.StopForJobAsync(JobId).WaitAsync(Bound));

        Assert.Contains("stuck", refused.Message);
        Assert.True(MarkerExists());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Host_Merge_StopsTheActionBeforeTheMergeScript()
    {
        (FactoryHost host, ClientConfig config, _, string jobFolder) = NewHost(TimeSpan.FromHours(1), job => job with { Station = Station.Deliver, ChangeUrl = "https://host.test/change/1", ChangeNextStep = "Merge it" });
        using FactoryHost ownedHost = host;
        await host.Actions.StartAsync(JobId, config.JobActions.Single()).WaitAsync(Bound);
        bool stoppedBeforeMerge = false;

        await host.Delivery.MergeAsync(JobId, (_, _) =>
        {
            stoppedBeforeMerge = File.Exists(Path.Combine(jobFolder, StoppedFile)) && !File.Exists(Path.Combine(jobFolder, MarkerFile));

            return Task.FromResult(Script(0));
        }).WaitAsync(Bound);

        Assert.True(stoppedBeforeMerge);
    }

    [Fact]
    public async Task StopIfJobMovedOnAsync_NothingRuns_RunsNoScript()
    {
        AddJob(Station.Build);

        await _service.StopIfJobMovedOnAsync(JobId).WaitAsync(Bound);

        Assert.Empty(_calls);
    }

    [Fact]
    public async Task StopIfJobMovedOnAsync_StartStillRunning_WaitsForItThenStops()
    {
        AddJob(Station.You);
        _holdStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ScriptResult> start = _service.StartAsync(JobId, Sandbox);
        Assert.True(Assert.Single(_service.ForJob(_store.Load(JobId)!)).IsStarting);
        _store.Save(_store.Load(JobId)! with { Station = Station.Build });

        Task stop = _service.StopIfJobMovedOnAsync(JobId);
        await Task.Delay(100);
        Assert.False(stop.IsCompleted);
        _holdStart.SetResult();
        await Task.WhenAll(start, stop).WaitAsync(Bound);

        Assert.Equal(["start", "stop"], _calls);
        Assert.False(MarkerExists());
    }

    [Fact]
    public async Task StopIfJobMovedOnAsync_ScriptFails_KeepsMarkerShowsProblemAndWaitsToRetry()
    {
        AddJob(Station.You);
        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);
        _store.Save(_store.Load(JobId)! with { Station = Station.Build });
        _results.Enqueue(Script(2, stderr: "stuck"));

        await _service.StopIfJobMovedOnAsync(JobId).WaitAsync(Bound);

        Assert.True(MarkerExists());
        Assert.Contains("stuck", _service.Problems[JobId]);
        Assert.Empty(_service.GetJobsToStop());
        Assert.True(Assert.Single(_service.ForJob(_store.Load(JobId)!)).IsRunning);

        await _service.StopIfJobMovedOnAsync(JobId).WaitAsync(Bound);

        Assert.False(MarkerExists());
        Assert.False(_service.Problems.ContainsKey(JobId));
    }

    [Fact]
    public async Task GetJobsToStop_FailedStopAfterItsInterval_ListsTheJobAgain()
    {
        JobActionService service = NewService(TimeSpan.Zero);
        AddJob(Station.You);
        await service.StartAsync(JobId, Sandbox).WaitAsync(Bound);
        _store.Save(_store.Load(JobId)! with { Station = Station.Build });
        _results.Enqueue(Script(2, stderr: "stuck"));

        await service.StopIfJobMovedOnAsync(JobId).WaitAsync(Bound);

        Assert.Equal([JobId], service.GetJobsToStop());
    }

    [Fact]
    public async Task Marker_AfterARestart_StillSaysTheActionRuns()
    {
        AddJob(Station.You);
        _results.Enqueue(Script(0, """{"address":"http://localhost:1"}"""));
        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        JobActionView view = Assert.Single(NewService(TimeSpan.FromHours(1)).ForJob(_store.Load(JobId)!));

        Assert.True(view.IsRunning);
        Assert.Equal("http://localhost:1", view.Output!.Value.GetProperty("address").GetString());
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Host_JobLeavesYou_StopsTheActionBeforeTheJobsNextWork(bool approve)
    {
        (FactoryHost host, ClientConfig config, StopRecordingRunner runner, string jobFolder) = NewHost(TimeSpan.FromHours(1), job => job with { Station = Station.You });
        using FactoryHost ownedHost = host;

        await host.Actions.StartAsync(JobId, config.JobActions.Single()).WaitAsync(Bound);
        Assert.True(File.Exists(Path.Combine(jobFolder, MarkerFile)));

        await host.StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(300);
            Assert.False(File.Exists(Path.Combine(jobFolder, StoppedFile)));

            if (approve)
            {
                await host.Delivery.PostAsync(JobId).WaitAsync(Bound);
            }
            else
            {
                host.Delivery.Feedback(JobId, "Use a shorter name.");
            }

            using CancellationTokenSource bound = new(Bound);
            while (File.Exists(Path.Combine(jobFolder, MarkerFile)) || (!approve && !runner.HasRun))
            {
                await Task.Delay(50, bound.Token);
            }
        }
        finally
        {
            using CancellationTokenSource stopBound = new(Bound);
            await host.StopAsync(stopBound.Token);
        }

        Assert.True(File.Exists(Path.Combine(jobFolder, StoppedFile)));
        Assert.Equal(!approve, runner.HasRun);
        Assert.Empty(runner.RunsBeforeStop);
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData(ParkReason.UsageLimit)]
    [InlineData(ParkReason.Environment)]
    public async Task Host_PausedJobWithRunningAction_RetriesOnlyAfterTheActionStops(ParkReason reason)
    {
        (FactoryHost host, ClientConfig config, StopRecordingRunner runner, string jobFolder) = NewHost(TimeSpan.FromMilliseconds(100), job => job with { Station = Station.Build, ParkedFor = reason, Reason = "Paused." });
        using FactoryHost ownedHost = host;
        await host.Actions.StartAsync(JobId, config.JobActions.Single()).WaitAsync(Bound);

        await host.StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(1000);
            Assert.False(runner.HasRun);
            Assert.Equal(reason, host.Store.Load(JobId)!.ParkedFor);
            Assert.False(File.Exists(Path.Combine(jobFolder, StoppedFile)));
            Assert.True(File.Exists(Path.Combine(jobFolder, MarkerFile)));

            await host.Actions.StopAsync(JobId, config.JobActions.Single()).WaitAsync(Bound);

            using CancellationTokenSource bound = new(Bound);
            while (!runner.HasRun)
            {
                await Task.Delay(50, bound.Token);
            }
        }
        finally
        {
            using CancellationTokenSource stopBound = new(Bound);
            await host.StopAsync(stopBound.Token);
        }

        Assert.Empty(runner.RunsBeforeStop);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Host_AnswerWhileActionRuns_StopsTheActionBeforeTheNextRun()
    {
        (FactoryHost host, ClientConfig config, StopRecordingRunner runner, string jobFolder) = NewHost(TimeSpan.FromHours(1), job => job with { Station = Station.Build, ParkedFor = ParkReason.Question, Reason = "Which name?" });
        using FactoryHost ownedHost = host;
        await host.Actions.StartAsync(JobId, config.JobActions.Single()).WaitAsync(Bound);

        await host.StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(300);
            Assert.False(File.Exists(Path.Combine(jobFolder, StoppedFile)));

            host.Stations.Answer(JobId, "The short name.");

            using CancellationTokenSource bound = new(Bound);
            while (File.Exists(Path.Combine(jobFolder, MarkerFile)) || !runner.HasRun)
            {
                await Task.Delay(50, bound.Token);
            }
        }
        finally
        {
            using CancellationTokenSource stopBound = new(Bound);
            await host.StopAsync(stopBound.Token);
        }

        Assert.True(File.Exists(Path.Combine(jobFolder, StoppedFile)));
        Assert.Empty(runner.RunsBeforeStop);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Host_StartPassesTheTimeLimit_RunsTheRealStopScriptAndClearsTheMarker()
    {
        (FactoryHost host, ClientConfig config, _, string jobFolder) = NewHost(TimeSpan.FromHours(1), job => job with { Station = Station.You }, scriptTimeLimitMinutes: 0.05);
        using FactoryHost ownedHost = host;
        File.WriteAllText(Path.Combine(config.ClientFolder, "actions", "start.ps1"), SlowStartScript);

        ScriptResult result = await host.Actions.StartAsync(JobId, config.JobActions.Single()).WaitAsync(Bound);

        Assert.True(result.WasKilled);
        Assert.Contains("time limit", result.Stderr);
        Assert.True(File.Exists(Path.Combine(jobFolder, StoppedFile)));
        Assert.False(File.Exists(Path.Combine(jobFolder, MarkerFile)));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Host_GracefulStop_RunsTheStopForEveryJobWithARunningAction()
    {
        StringWriter log = new();
        (FactoryHost host, ClientConfig config, _, string jobFolder) = NewHost(TimeSpan.FromHours(1), job => job with { Station = Station.You }, log: log);
        using FactoryHost ownedHost = host;
        JobActionConfig action = config.JobActions.Single();
        string parkedFolder = AddOtherJob(host, "job-parked", job => job with { Station = Station.Build, ParkedFor = ParkReason.Question, Reason = "Which name?", WorktreeFolder = Path.Combine(_root, "worktree") });
        string idleFolder = AddOtherJob(host, "job-idle", job => job with { Station = Station.You });
        await host.Actions.StartAsync(JobId, action).WaitAsync(Bound);
        await host.Actions.StartAsync("job-parked", action).WaitAsync(Bound);

        await host.StartAsync(CancellationToken.None);
        using CancellationTokenSource stopBound = new(Bound);
        await host.StopAsync(stopBound.Token);

        foreach (string folder in new[] { jobFolder, parkedFolder })
        {
            Assert.True(File.Exists(Path.Combine(folder, StoppedFile)));
            Assert.False(File.Exists(Path.Combine(folder, MarkerFile)));
        }

        Assert.False(File.Exists(Path.Combine(idleFolder, StoppedFile)));
        Assert.Empty(log.ToString());
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Host_GracefulStop_AFailedStopKeepsItsMarkerAndIsLoggedAndOtherJobsStillStop()
    {
        StringWriter log = new();
        (FactoryHost host, ClientConfig config, _, string jobFolder) = NewHost(TimeSpan.FromHours(1), job => job with { Station = Station.You }, log: log);
        using FactoryHost ownedHost = host;
        JobActionConfig action = config.JobActions.Single();
        string otherFolder = AddOtherJob(host, "job-other", job => job with { Station = Station.You });
        await host.Actions.StartAsync(JobId, action).WaitAsync(Bound);
        await host.Actions.StartAsync("job-other", action).WaitAsync(Bound);
        File.WriteAllText(Path.Combine(config.ClientFolder, "actions", "stop.ps1"), FailsForOneJobStopScript);

        await host.StartAsync(CancellationToken.None);
        using CancellationTokenSource stopBound = new(Bound);
        await host.StopAsync(stopBound.Token);

        Assert.True(File.Exists(Path.Combine(jobFolder, MarkerFile)));
        Assert.False(File.Exists(Path.Combine(otherFolder, MarkerFile)));
        Assert.Contains(JobId, log.ToString());
        Assert.Contains("stuck", log.ToString());
        Assert.DoesNotContain("job-other", log.ToString());

        // The next engine's person-pressed Stop clears the marker.
        File.WriteAllText(Path.Combine(config.ClientFolder, "actions", "stop.ps1"), StopScript);
        await host.Actions.StopAsync(JobId, action).WaitAsync(Bound);
        Assert.False(File.Exists(Path.Combine(jobFolder, MarkerFile)));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Host_GracefulStop_AStuckStopEndsWithinTheBoundAndKeepsItsMarker()
    {
        StringWriter log = new();
        (FactoryHost host, ClientConfig config, _, string jobFolder) = NewHost(TimeSpan.FromHours(1), job => job with { Station = Station.You }, log: log, actionStops: TimeSpan.FromSeconds(2));
        using FactoryHost ownedHost = host;
        await host.Actions.StartAsync(JobId, config.JobActions.Single()).WaitAsync(Bound);
        string pidFile = Path.Combine(jobFolder, "stuck.pid");
        File.WriteAllText(Path.Combine(config.ClientFolder, "actions", "stop.ps1"), StuckStopScript);

        await host.StartAsync(CancellationToken.None);
        Stopwatch watch = Stopwatch.StartNew();
        using CancellationTokenSource stopBound = new(Bound);
        await host.StopAsync(stopBound.Token);
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"The stop took {watch.Elapsed}.");
        Assert.True(File.Exists(Path.Combine(jobFolder, MarkerFile)));
        Assert.Contains("wait ran out", log.ToString());
        await TestProcesses.AssertEndsAsync(await TestProcesses.WaitForPidAsync(pidFile));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Host_GracefulStop_NoRunningAction_RunsNoStopScript()
    {
        (FactoryHost host, _, _, string jobFolder) = NewHost(TimeSpan.FromHours(1), job => job with { Station = Station.You });
        using FactoryHost ownedHost = host;

        await host.StartAsync(CancellationToken.None);
        using CancellationTokenSource stopBound = new(Bound);
        await host.StopAsync(stopBound.Token);

        Assert.False(File.Exists(Path.Combine(jobFolder, StoppedFile)));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Host_GracefulStop_AStartStillRunning_EndsTheStartThenRunsTheStop()
    {
        (FactoryHost host, ClientConfig config, _, string jobFolder) = NewHost(TimeSpan.FromHours(1), job => job with { Station = Station.You });
        using FactoryHost ownedHost = host;
        File.WriteAllText(Path.Combine(config.ClientFolder, "actions", "start.ps1"), SlowStartScript);
        using CancellationTokenSource engineStops = new();
        Task<ScriptResult> start = host.Actions.StartAsync(JobId, config.JobActions.Single(), engineStops.Token);
        string marker = Path.Combine(jobFolder, MarkerFile);
        Assert.True(SpinWait.SpinUntil(() => File.Exists(marker), Bound));

        await host.StartAsync(CancellationToken.None);
        await engineStops.CancelAsync();
        using CancellationTokenSource stopBound = new(Bound);
        await host.StopAsync(stopBound.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(Bound));
        Assert.True(File.Exists(Path.Combine(jobFolder, StoppedFile)));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public void Host_NoGracefulStop_TheMarkerStaysForTheNextEngine()
    {
        (FactoryHost host, ClientConfig config, StopRecordingRunner runner, string jobFolder) = NewHost(TimeSpan.FromHours(1), job => job with { Station = Station.You });
        using FactoryHost ownedHost = host;
        File.WriteAllText(Path.Combine(jobFolder, MarkerFile), """{"IsStarting":false,"Output":null}""");

        using FactoryHost nextEngine = new(config, runner, Path.Combine(_root, "prompts"));

        Assert.True(nextEngine.Actions.HasRunningAction(JobId));
        Assert.False(File.Exists(Path.Combine(jobFolder, StoppedFile)));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Host_WorkRunsOnAParkedJob_RefusesTheAction()
    {
        (FactoryHost host, ClientConfig config, StopRecordingRunner runner, _) = NewHost(TimeSpan.FromHours(1), job => job with { Station = Station.Build });
        using FactoryHost ownedHost = host;
        TaskCompletionSource holdRun = new(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.HoldRun = holdRun;

        await host.StartAsync(CancellationToken.None);
        try
        {
            using CancellationTokenSource bound = new(Bound);
            while (!runner.HasRun)
            {
                await Task.Delay(50, bound.Token);
            }

            host.Store.Save(host.Store.Load(JobId)! with { ParkedFor = ParkReason.UsageLimit });

            await Assert.ThrowsAsync<JobActionRefusedException>(() => host.Actions.StartAsync(JobId, config.JobActions.Single()).WaitAsync(Bound));
            Assert.Empty(host.Actions.ForJob(host.Store.Load(JobId)!));
        }
        finally
        {
            holdRun.SetResult();
            using CancellationTokenSource stopBound = new(Bound);
            await host.StopAsync(stopBound.Token);
        }
    }

    private (FactoryHost Host, ClientConfig Config, StopRecordingRunner Runner, string JobFolder) NewHost(TimeSpan pausedRetry, Func<JobRecord, JobRecord> change, double? scriptTimeLimitMinutes = null, TextWriter? log = null, TimeSpan? actionStops = null)
    {
        string clientFolder = Path.Combine(_root, "client");
        CopyFolder(Path.Combine(AppContext.BaseDirectory, "Fixtures", "client"), clientFolder);
        File.WriteAllText(Path.Combine(clientFolder, "scripts", "tickets.ps1"), NoTicketsScript);
        File.WriteAllText(Path.Combine(clientFolder, "actions", "stop.ps1"), StopScript);
        if (scriptTimeLimitMinutes is not null)
        {
            string configFile = Path.Combine(clientFolder, ClientConfig.ConfigFileName);
            JsonObject root = JsonNode.Parse(File.ReadAllText(configFile))!.AsObject();
            root["scriptTimeLimitMinutes"] = scriptTimeLimitMinutes;
            File.WriteAllText(configFile, root.ToJsonString());
        }

        string prompts = Path.Combine(_root, "prompts");
        Directory.CreateDirectory(prompts);
        foreach (string role in ClientConfig.RequiredRoles)
        {
            File.WriteAllText(Path.Combine(prompts, role + ".md"), "prompt of " + role);
        }

        ClientConfig config = ClientConfig.Load(clientFolder);
        StopRecordingRunner runner = new();
        FactoryHostTimings timings = new() { Tick = TimeSpan.FromMilliseconds(50), TicketPoll = TimeSpan.FromHours(1), ChangePoll = TimeSpan.FromHours(1), PausedRetry = pausedRetry };
        FactoryHost host = new(config, runner, prompts, actionStops is null ? timings : timings with { ActionStops = actionStops.Value }, log);
        Directory.CreateDirectory(Path.Combine(_root, "worktree"));
        host.Store.SaveTicket(JobId, $"{JobId}: Title");
        host.Store.Save(change(new JobRecord { Id = JobId, TicketId = JobId, TicketUrl = "https://tracker.test/1", Round = 1, WorktreeFolder = Path.Combine(_root, "worktree"), TargetBranch = "main", RoutedBuilderModel = "sonnet", Risk = JobRisk.Low }));
        string jobFolder = host.Store.GetJobFolder(JobId);
        File.WriteAllText(Path.Combine(jobFolder, "spec.md"), "SURFACES: ui\n");
        File.WriteAllText(Path.Combine(jobFolder, "delivery.json"), DeliveryText);
        runner.StoppedFile = Path.Combine(jobFolder, StoppedFile);

        return (host, config, runner, jobFolder);
    }

    private static string AddOtherJob(FactoryHost host, string jobId, Func<JobRecord, JobRecord> change)
    {
        host.Store.SaveTicket(jobId, $"{jobId}: Title");
        host.Store.Save(change(new JobRecord { Id = jobId, TicketId = jobId, TicketUrl = "https://tracker.test/" + jobId, Round = 1, TargetBranch = "main", RoutedBuilderModel = "sonnet", Risk = JobRisk.Low }));
        string jobFolder = host.Store.GetJobFolder(jobId);
        File.WriteAllText(Path.Combine(jobFolder, "spec.md"), "SURFACES: ui\n");

        return jobFolder;
    }

    private JobActionService NewService(TimeSpan retryInterval)
    {
        ClientConfig config = new() { JobActions = [Sandbox] };

        return new JobActionService(config, _store, RunScript, retryInterval, _ => _workRunning);
    }

    private async Task<ScriptResult> RunScript(JobActionConfig action, bool start, string jobFolder, CancellationToken cancellationToken)
    {
        lock (_calls)
        {
            _calls.Add(start ? "start" : "stop");
        }

        if (start)
        {
            _onStart?.Invoke();
        }

        if (start && _holdStart is not null)
        {
            await _holdStart.Task.WaitAsync(cancellationToken);
        }

        return _results.TryDequeue(out ScriptResult? result) ? result : Script(0);
    }

    /// <summary>The spec names no ui surface, because the surfaces no longer decide which jobs offer an action.</summary>
    private void AddJob(Station station, Func<JobRecord, JobRecord>? change = null, string ticketId = WebAppTicket)
    {
        JobRecord job = new() { Id = JobId, TicketId = ticketId, TicketUrl = "https://tracker.test/1", Station = station };
        _store.SaveTicket(JobId, $"{JobId}: Title");
        _store.Save(change?.Invoke(job) ?? job);
        File.WriteAllText(Path.Combine(_store.GetJobFolder(JobId), "spec.md"), "# Spec\n\n## Rating\nRISK: low\nSURFACES: security\n\nREADY\n");
    }

    /// <summary>Returns the action lines of <c>timeline.jsonl</c> as kind and action name. The state lines of the job's saves are left out.</summary>
    private List<string> ActionLines()
    {
        return File.ReadAllLines(Path.Combine(_store.GetJobFolder(JobId), JobTimeline.FileName))
            .Select(line => JsonNode.Parse(line)!)
            .Where(line => (string)line["kind"]! != "state")
            .Select(line => $"{(string)line["kind"]!}:{(string)line["action"]!}")
            .ToList();
    }

    private bool MarkerExists()
    {
        return File.Exists(Path.Combine(_store.GetJobFolder(JobId), MarkerFile));
    }

    private static ScriptResult KilledStart()
    {
        return new ScriptResult(-1, ScriptOutcome.EnvironmentFailure, string.Empty, "The script start.ps1 passed its time limit.", null, null, WasKilled: true);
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

    private static void CopyFolder(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        }

        foreach (string folder in Directory.GetDirectories(source))
        {
            CopyFolder(folder, Path.Combine(target, Path.GetFileName(folder)));
        }
    }

    /// <summary>Ends each run with a login failure, so the job parks and no further run starts. It records a run that started before the stop script had run.</summary>
    private sealed class StopRecordingRunner : IAgentRunner
    {
        private volatile bool _hasRun;

        public string StoppedFile { get; set; } = string.Empty;

        public bool HasRun => _hasRun;

        public List<string> RunsBeforeStop { get; } = [];

        public TaskCompletionSource? HoldRun { get; set; }

        public async Task<RunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            if (!File.Exists(StoppedFile))
            {
                RunsBeforeStop.Add(request.Model);
            }

            _hasRun = true;
            if (HoldRun is not null)
            {
                await HoldRun.Task.WaitAsync(cancellationToken);
            }

            return new RunResult { Outcome = RunOutcome.LoginFailure, ExitCode = 1, Message = "OAuth session expired" };
        }
    }
}
