using System.Text.Json;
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

    private const string NoTicketsScript = """
        #Requires -Version 7
        param([string]$Url)
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        '[]'
        """;

    private const string DeliveryText = """{"commitMessage":"fix: x","changeTitle":"Fix x","changeDescription":"It fixes x."}""";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private static readonly JobActionConfig Sandbox = new("ui", "sandbox", "Open sandbox", "start.ps1", "stop.ps1");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-actions-" + Guid.NewGuid().ToString("N"));
    private readonly JobStore _store;
    private readonly List<string> _calls = [];
    private readonly Queue<ScriptResult> _results = new();
    private readonly JobActionService _service;
    private TaskCompletionSource? _holdStart;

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
    public async Task StartAsync_NotWaitingAtYou_IsRefusedAndRunsNothing(Station station, bool rejected)
    {
        AddJob(station, job => job with { IsRejected = rejected });

        await Assert.ThrowsAsync<JobActionRefusedException>(() => _service.StartAsync(JobId, Sandbox).WaitAsync(Bound));

        Assert.Empty(_calls);
        Assert.False(MarkerExists());
    }

    [Theory]
    [InlineData("SURFACES: security")]
    [InlineData("SURFACES: none")]
    [InlineData("no rating line")]
    public async Task StartAsync_SpecLacksTheSurface_IsRefused(string specLine)
    {
        AddJob(Station.You, specLine: specLine);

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
    public async Task StopAfterLeavingYouAsync_JobStillAtYou_LeavesItRunning()
    {
        AddJob(Station.You);
        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);

        await _service.StopAfterLeavingYouAsync(JobId).WaitAsync(Bound);

        Assert.Equal(["start"], _calls);
        Assert.True(MarkerExists());
        Assert.Empty(_service.GetJobsToStop());
    }

    [Theory]
    [InlineData(Station.Build, false)]
    [InlineData(Station.Deliver, false)]
    [InlineData(Station.Merged, false)]
    [InlineData(Station.You, true)]
    public async Task StopAfterLeavingYouAsync_JobLeft_StopsAndClearsTheMarker(Station station, bool rejected)
    {
        AddJob(Station.You);
        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);
        _store.Save(_store.Load(JobId)! with { Station = station, IsRejected = rejected });
        Assert.Equal([JobId], _service.GetJobsToStop());

        await _service.StopAfterLeavingYouAsync(JobId).WaitAsync(Bound);

        Assert.Equal(["start", "stop"], _calls);
        Assert.False(MarkerExists());
        Assert.Empty(_service.GetJobsToStop());
    }

    [Fact]
    public async Task StopAfterLeavingYouAsync_NothingRuns_RunsNoScript()
    {
        AddJob(Station.Build);

        await _service.StopAfterLeavingYouAsync(JobId).WaitAsync(Bound);

        Assert.Empty(_calls);
    }

    [Fact]
    public async Task StopAfterLeavingYouAsync_StartStillRunning_WaitsForItThenStops()
    {
        AddJob(Station.You);
        _holdStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ScriptResult> start = _service.StartAsync(JobId, Sandbox);
        Assert.True(Assert.Single(_service.ForJob(_store.Load(JobId)!)).IsStarting);
        _store.Save(_store.Load(JobId)! with { Station = Station.Build });

        Task stop = _service.StopAfterLeavingYouAsync(JobId);
        await Task.Delay(100);
        Assert.False(stop.IsCompleted);
        _holdStart.SetResult();
        await Task.WhenAll(start, stop).WaitAsync(Bound);

        Assert.Equal(["start", "stop"], _calls);
        Assert.False(MarkerExists());
    }

    [Fact]
    public async Task StopAfterLeavingYouAsync_ScriptFails_KeepsMarkerShowsProblemAndWaitsToRetry()
    {
        AddJob(Station.You);
        await _service.StartAsync(JobId, Sandbox).WaitAsync(Bound);
        _store.Save(_store.Load(JobId)! with { Station = Station.Build });
        _results.Enqueue(Script(2, stderr: "stuck"));

        await _service.StopAfterLeavingYouAsync(JobId).WaitAsync(Bound);

        Assert.True(MarkerExists());
        Assert.Contains("stuck", _service.Problems[JobId]);
        Assert.Empty(_service.GetJobsToStop());
        Assert.True(Assert.Single(_service.ForJob(_store.Load(JobId)!)).IsRunning);

        await _service.StopAfterLeavingYouAsync(JobId).WaitAsync(Bound);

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

        await service.StopAfterLeavingYouAsync(JobId).WaitAsync(Bound);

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
    [InlineData(true)]
    [InlineData(false)]
    public async Task Host_JobLeavesYou_StopsTheActionBeforeTheJobsNextWork(bool approve)
    {
        string clientFolder = Path.Combine(_root, "client");
        CopyFolder(Path.Combine(AppContext.BaseDirectory, "Fixtures", "client"), clientFolder);
        File.WriteAllText(Path.Combine(clientFolder, "scripts", "tickets.ps1"), NoTicketsScript);
        File.WriteAllText(Path.Combine(clientFolder, "actions", "stop.ps1"), StopScript);
        string prompts = Path.Combine(_root, "prompts");
        Directory.CreateDirectory(prompts);
        foreach (string role in ClientConfig.RequiredRoles)
        {
            File.WriteAllText(Path.Combine(prompts, role + ".md"), "prompt of " + role);
        }

        ClientConfig config = ClientConfig.Load(clientFolder);
        StopRecordingRunner runner = new();
        using FactoryHost host = new(config, runner, prompts, new FactoryHostTimings { Tick = TimeSpan.FromMilliseconds(50), TicketPoll = TimeSpan.FromHours(1), ChangePoll = TimeSpan.FromHours(1), PausedRetry = TimeSpan.FromHours(1) });
        Directory.CreateDirectory(Path.Combine(_root, "worktree"));
        host.Store.SaveTicket(JobId, $"{JobId}: Title");
        host.Store.Save(new JobRecord { Id = JobId, TicketId = JobId, TicketUrl = "https://tracker.test/1", Station = Station.You, Round = 1, WorktreeFolder = Path.Combine(_root, "worktree"), TargetBranch = "main", RoutedBuilderModel = "sonnet", Risk = JobRisk.Low });
        string jobFolder = host.Store.GetJobFolder(JobId);
        File.WriteAllText(Path.Combine(jobFolder, "spec.md"), "SURFACES: ui\n");
        File.WriteAllText(Path.Combine(jobFolder, "delivery.json"), DeliveryText);
        runner.StoppedFile = Path.Combine(jobFolder, StoppedFile);

        await host.Actions.StartAsync(JobId, config.JobActions.Single()).WaitAsync(Bound);
        Assert.True(File.Exists(Path.Combine(jobFolder, MarkerFile)));

        await host.StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(300);
            Assert.False(File.Exists(Path.Combine(jobFolder, StoppedFile)));

            if (approve)
            {
                host.Delivery.Approve(JobId);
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

    private JobActionService NewService(TimeSpan retryInterval)
    {
        ClientConfig config = new() { JobActions = [Sandbox] };

        return new JobActionService(config, _store, RunScript, retryInterval);
    }

    private async Task<ScriptResult> RunScript(JobActionConfig action, bool start, string jobFolder, CancellationToken cancellationToken)
    {
        lock (_calls)
        {
            _calls.Add(start ? "start" : "stop");
        }

        if (start && _holdStart is not null)
        {
            await _holdStart.Task.WaitAsync(cancellationToken);
        }

        return _results.TryDequeue(out ScriptResult? result) ? result : Script(0);
    }

    private void AddJob(Station station, Func<JobRecord, JobRecord>? change = null, string specLine = "SURFACES: ui, security")
    {
        JobRecord job = new() { Id = JobId, TicketId = JobId, TicketUrl = "https://tracker.test/1", Station = station };
        _store.SaveTicket(JobId, $"{JobId}: Title");
        _store.Save(change?.Invoke(job) ?? job);
        File.WriteAllText(Path.Combine(_store.GetJobFolder(JobId), "spec.md"), $"# Spec\n\n## Rating\nRISK: low\n{specLine}\n\nREADY\n");
    }

    private bool MarkerExists()
    {
        return File.Exists(Path.Combine(_store.GetJobFolder(JobId), MarkerFile));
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

        public Task<RunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            if (!File.Exists(StoppedFile))
            {
                RunsBeforeStop.Add(request.Model);
            }

            _hasRun = true;

            return Task.FromResult(new RunResult { Outcome = RunOutcome.LoginFailure, ExitCode = 1, Message = "OAuth session expired" });
        }
    }
}
