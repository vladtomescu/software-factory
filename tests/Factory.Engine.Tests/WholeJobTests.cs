using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Engine.Clients;
using Factory.Engine.Jobs;
using Factory.Engine.Orchestration;
using Factory.Engine.Processes;
using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

/// <summary>Runs whole jobs through the host on a scratch copy of the text-file client: real scripts, a real scratch repo and a fake runner. The tests that start the engine program give it the stub in place of the claude executable.</summary>
[Trait("Category", "Slow")]
public sealed class WholeJobTests : IDisposable
{
    private const string SpecWriter = "spec-writer";
    private const string Builder = "builder";
    private const string Verifier = "verifier";
    private const string CodeReviewer = "reviewer-code";
    private const string SummaryWriter = "summary-writer";
    private const string FindingsWriter = "findings-writer";
    private const string JobId = "1";
    private const string OtherJobId = "2";
    private const string BrokenGreeting = "hello";
    private const string GoodGreeting = "hello\n";
    private const string CommitMessage = "feat: add a greeting file";
    private const string ChangeTitle = "Add a greeting file";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(120);

    private static readonly FactoryHostTimings FastTimings = new()
    {
        Tick = TimeSpan.FromMilliseconds(50),
        TicketPoll = TimeSpan.FromMilliseconds(500),
        ChangePoll = TimeSpan.FromMilliseconds(500),
        PausedRetry = TimeSpan.FromHours(1),
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-wholejob-" + Guid.NewGuid().ToString("N"));
    private readonly string _clientFolder;
    private readonly string _promptsFolder;
    private readonly JobStore _store;
    private readonly FakeRunner _runner;
    private readonly List<FactoryHost> _hosts = [];

    public WholeJobTests()
    {
        _clientFolder = Path.Combine(_root, "client");
        _promptsFolder = Path.Combine(_root, "prompts");
        _store = new JobStore(Path.Combine(_clientFolder, FactoryHost.JobsFolderName));
        _runner = new FakeRunner(_store);

        CopyFolder(FindTextFileClient(), _clientFolder);
        foreach (string ticket in Directory.GetFiles(Path.Combine(_clientFolder, "tickets")))
        {
            File.Delete(ticket);
        }

        Directory.CreateDirectory(_promptsFolder);
        foreach (string role in ClientConfig.RequiredRoles)
        {
            File.WriteAllText(Path.Combine(_promptsFolder, role + ".md"), FakeRunner.PromptPrefix + role);
        }
    }

    public void Dispose()
    {
        foreach (FactoryHost host in _hosts)
        {
            using CancellationTokenSource bound = new(Bound);
            host.StopAsync(bound.Token).GetAwaiter().GetResult();
            host.Dispose();
        }

        DeleteFolder(_root);
    }

    private string JobFolder(string jobId)
    {
        return _store.GetJobFolder(jobId);
    }

    private string Worktree(string jobId)
    {
        return Path.Combine(JobFolder(jobId), "worktree");
    }

    private string RoundFile(int round, string name)
    {
        return Path.Combine(JobFolder(JobId), StationRunner.RoundFolderName(round), name);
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

    private void AddTicket(string id, string? blockedBy = null)
    {
        string blockerLine = blockedBy is null ? string.Empty : $"Blocked by: {blockedBy}\n";
        File.WriteAllText(Path.Combine(_clientFolder, "tickets", id + ".md"), $"# Ticket {id}\nStart: auto\n{blockerLine}Add a file.\n");
    }

    private FactoryHost StartHost(FactoryHostTimings? timings = null, IAgentRunner? runner = null)
    {
        FactoryHost host = new(ClientConfig.Load(_clientFolder), runner ?? _runner, _promptsFolder, timings ?? FastTimings);
        _hosts.Add(host);
        host.StartAsync(CancellationToken.None).GetAwaiter().GetResult();

        return host;
    }

    /// <summary>Stops a host as the engine's shutdown does. Its runs end, and the job files stay as they are.</summary>
    private async Task StopHostAsync(FactoryHost host)
    {
        _hosts.Remove(host);
        using CancellationTokenSource bound = new(Bound);
        await host.StopAsync(bound.Token);
        host.Dispose();
    }

    private async Task<JobRecord> WaitForJobAsync(FactoryHost host, string jobId, Func<JobRecord, bool> condition)
    {
        Stopwatch watch = Stopwatch.StartNew();
        JobRecord? job = null;
        while (watch.Elapsed < Bound)
        {
            job = _store.Load(jobId);
            if (job is not null && condition(job))
            {
                return job;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"Job {jobId} never met the condition. Job: {JsonSerializer.Serialize(job)}. Faults: {JsonSerializer.Serialize(host.JobFaults)}. Problems: {JsonSerializer.Serialize(host.Delivery.JobProblems)}. Ticket poll: {host.Queue.LastPollError}. Loop: {host.LastLoopError}.");

        throw new InvalidOperationException("Unreachable.");
    }

    private static async Task WaitForAsync(Func<bool> condition, string what)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < Bound, $"Waited too long for: {what}.");
            await Task.Delay(50);
        }
    }

    private static string Git(string folder, params string[] arguments)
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
        Assert.True(result.ExitCode == 0, $"git {string.Join(' ', arguments)} exited with {result.ExitCode}: {Encoding.UTF8.GetString(result.Stderr)}");

        return Encoding.UTF8.GetString(result.Stdout).Trim();
    }

    private void MergeChange(string jobId)
    {
        Git(Path.Combine(JobFolder(jobId), "repo"), "merge", "-q", "--ff-only", "job");
    }

    private List<RunLogEntry> ReadRunLog(string jobId)
    {
        return File.ReadAllLines(Path.Combine(JobFolder(jobId), StationRunner.RunsFileName))
            .Select(line => JsonSerializer.Deserialize<RunLogEntry>(line, StationRunner.RunLogOptions)!)
            .ToList();
    }

    private static RunResult RecordedLoginFailure()
    {
        string reply = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "runs", "hand-built-login-failure.json"));

        return RunClassifier.Classify(1, reply);
    }

    [Fact]
    public async Task WholeJob_FailingGateAndChangesReview_NewRoundsThenPostAndMergeReachMerged()
    {
        AddTicket(JobId);
        _runner.Next(Builder, (runner, request, _) => runner.Build(request, BrokenGreeting));
        _runner.Next(CodeReviewer, (runner, request, _) => runner.WriteInRound(request, "review-code.md", "VERDICT: CHANGES\n\nThe greeting is too short.\n"));
        FactoryHost host = StartHost();

        JobRecord atYou = await WaitForJobAsync(host, JobId, job => job.Station == Station.You);

        Assert.Equal(3, atYou.Round);
        Assert.Equal([SpecWriter, Builder, Builder, Verifier, CodeReviewer, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
        Assert.Equal(["sonnet", "sonnet", "opus"], _runner.Calls.Where(call => call.Role == Builder).Select(call => call.Model));
        Assert.StartsWith("# Gate: failed", File.ReadAllText(RoundFile(1, StationRunner.GateFileName)));
        Assert.Contains("no final newline: greeting.txt", File.ReadAllText(RoundFile(1, StationRunner.GateFileName)));
        Assert.StartsWith("# Gate: passed", File.ReadAllText(RoundFile(2, StationRunner.GateFileName)));
        Assert.StartsWith("VERDICT: CHANGES", File.ReadAllText(RoundFile(2, "review-code.md")));
        Assert.StartsWith("VERDICT: PASS", File.ReadAllText(RoundFile(3, "review-code.md")));

        string changeFile = Path.Combine(JobFolder(JobId), "change.txt");
        Assert.False(File.Exists(changeFile));
        Assert.Equal("0", Git(Worktree(JobId), "rev-list", "--count", "main..HEAD"));

        await host.Delivery.PostAsync(JobId).WaitAsync(Bound);
        JobRecord delivered = await WaitForJobAsync(host, JobId, job => job.ChangeUrl is not null);

        Assert.Equal(Station.Deliver, delivered.Station);
        Assert.Contains(ChangeTitle, File.ReadAllText(changeFile));
        Assert.Contains("merge --ff-only job", delivered.ChangeNextStep);
        Assert.Equal("1", Git(Worktree(JobId), "rev-list", "--count", "main..HEAD"));
        Assert.Equal(CommitMessage, Git(Worktree(JobId), "log", "-1", "--format=%s"));

        MergeChange(JobId);
        await WaitForJobAsync(host, JobId, job => job.Station == Station.Merged);
        await WaitForAsync(() => File.Exists(Path.Combine(JobFolder(JobId), DeliveryService.CleanupFileName)), "the cleanup marker");

        Assert.Equal(FindingsWriter, _runner.Roles[^1]);
        Assert.False(Directory.Exists(Worktree(JobId)));
        Assert.True(File.Exists(Path.Combine(_clientFolder, "tickets", JobId + ".done")));
        Assert.Empty(host.JobFaults);
    }

    /// <summary>The summary writer runs after the review's check, so a file it writes in the worktree reaches You unchecked. His first Post names it.</summary>
    [Fact]
    public async Task WholeJob_SummaryWriterChangesTheWorktree_FirstPostNamesTheFileAndTheSecondDelivers()
    {
        AddTicket(JobId);
        _runner.Next(SummaryWriter, (runner, request, _) =>
        {
            File.WriteAllText(Path.Combine(request.WorktreeFolder, "notes.txt"), "a note\n");

            return runner.WriteSummary(request);
        });
        FactoryHost host = StartHost();
        JobRecord atYou = await WaitForJobAsync(host, JobId, job => job.Station == Station.You);

        Assert.Equal(1, atYou.Round);
        JobActionRefusedException refused = await Assert.ThrowsAsync<JobActionRefusedException>(() => host.Delivery.PostAsync(JobId).WaitAsync(Bound));
        Assert.Contains("notes.txt", refused.Message);
        Assert.Equal(Station.You, _store.Load(JobId)!.Station);

        await host.Delivery.PostAsync(JobId).WaitAsync(Bound);
        JobRecord delivered = await WaitForJobAsync(host, JobId, job => job.ChangeUrl is not null);

        Assert.Contains("notes.txt", Git(Worktree(JobId), "show", "--name-only", "--format=", "HEAD"));
        Assert.Equal(Station.Deliver, delivered.Station);
    }

    [Fact]
    public async Task WholeJob_MergedBlocker_StartsTheBlockedJobWithNoAction()
    {
        AddTicket(JobId);
        AddTicket(OtherJobId, blockedBy: JobId);
        FactoryHost host = StartHost();

        await WaitForJobAsync(host, OtherJobId, job => job.ParkedFor == ParkReason.Blocker);
        await WaitForJobAsync(host, JobId, job => job.Station == Station.You);
        Assert.Equal(Station.Queue, _store.Load(OtherJobId)!.Station);

        await host.Delivery.PostAsync(JobId).WaitAsync(Bound);
        await WaitForJobAsync(host, JobId, job => job.ChangeUrl is not null);
        MergeChange(JobId);

        JobRecord released = await WaitForJobAsync(host, OtherJobId, job => job.Station == Station.You);

        Assert.Equal(1, released.Round);
    }

    [Fact]
    public async Task Host_TwoJobsAndOneSlot_RunsOneJobAtATime()
    {
        AddTicket(JobId);
        AddTicket(OtherJobId);
        FactoryHost host = StartHost();

        await WaitForJobAsync(host, JobId, job => job.Station == Station.You);
        await WaitForJobAsync(host, OtherJobId, job => job.Station == Station.You);

        Assert.Equal(1, _runner.MostRunsAtOnce);
        IReadOnlyList<string> jobsInOrder = _runner.Calls.Select(call => call.JobId).ToList();
        Assert.Equal(jobsInOrder.Order(StringComparer.Ordinal), jobsInOrder);
    }

    [Fact]
    public async Task Host_FindingsRunStillGoing_KeepsTheLoopMovingOtherJobs()
    {
        AddTicket(JobId);
        TaskCompletionSource findingsMayFinish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.Next(FindingsWriter, async (_, _, cancellationToken) =>
        {
            await findingsMayFinish.Task.WaitAsync(cancellationToken);

            return FakeRunner.Ok();
        });
        FactoryHost host = StartHost();
        await WaitForJobAsync(host, JobId, job => job.Station == Station.You);
        await host.Delivery.PostAsync(JobId).WaitAsync(Bound);
        await WaitForJobAsync(host, JobId, job => job.ChangeUrl is not null);
        MergeChange(JobId);
        await WaitForAsync(() => _runner.Roles.Contains(FindingsWriter), "the findings run");

        AddTicket(OtherJobId);
        await WaitForJobAsync(host, OtherJobId, job => job.Station == Station.You);

        Assert.False(File.Exists(Path.Combine(JobFolder(JobId), DeliveryService.CleanupFileName)));

        findingsMayFinish.SetResult();
        await WaitForAsync(() => File.Exists(Path.Combine(JobFolder(JobId), DeliveryService.CleanupFileName)), "the cleanup marker");

        Assert.Equal(1, _runner.Roles.Count(role => role == FindingsWriter));
        Assert.Empty(host.JobFaults);
    }

    [Fact]
    public async Task Host_HungTicketsScript_StopsAtTheLimitAndTheNextPollWorks()
    {
        string script = Path.Combine(_clientFolder, "scripts", "tickets.ps1");
        string original = File.ReadAllText(script);
        File.WriteAllText(script, "#Requires -Version 7\nparam([string]$Url)\nStart-Sleep -Seconds 40\n");
        JsonObject config = ReadConfig();
        config["scriptTimeLimitMinutes"] = 0.05;
        WriteConfig(config);
        FactoryHost host = StartHost();

        await WaitForAsync(() => host.Queue.LastPollError?.Contains("time limit", StringComparison.Ordinal) == true, "the time limit in the poll error");

        File.WriteAllText(script, original);
        AddTicket(JobId);
        await WaitForJobAsync(host, JobId, _ => true);
        await WaitForAsync(() => host.Queue.LastPollError is null, "a ticket poll with no error");

        Assert.Empty(host.JobFaults);
    }

    [Fact]
    public async Task Host_FeedbackWhileAnotherJobRuns_WaitsForTheSlot()
    {
        AddTicket(JobId);
        AddTicket(OtherJobId);
        TaskCompletionSource otherJobMayFinish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.Next(Builder, (runner, request, _) => runner.Build(request, GoodGreeting));
        _runner.Next(Builder, async (runner, request, cancellationToken) =>
        {
            await otherJobMayFinish.Task.WaitAsync(cancellationToken);

            return await runner.Build(request, GoodGreeting);
        });
        FactoryHost host = StartHost();
        await WaitForJobAsync(host, JobId, job => job.Station == Station.You);
        await WaitForAsync(() => _runner.Calls.Any(call => call is { Role: Builder, JobId: OtherJobId }), "the other job's builder run");

        host.Delivery.Feedback(JobId, "Make it longer.");
        await Task.Delay(TimeSpan.FromSeconds(1));

        Assert.Equal(1, _runner.Calls.Count(call => call is { Role: Builder, JobId: JobId }));

        otherJobMayFinish.SetResult();
        await WaitForJobAsync(host, OtherJobId, job => job.Station == Station.You);
        await WaitForJobAsync(host, JobId, job => job.Station == Station.You);

        Assert.Equal(2, _runner.Calls.Count(call => call is { Role: Builder, JobId: JobId }));
        Assert.Equal(1, _runner.MostRunsAtOnce);
    }

    [Fact]
    public async Task Restart_ForcedStopMidJob_ContinuesFromItsStation()
    {
        AddTicket(JobId);
        _runner.Next(CodeReviewer, async (_, _, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);

            return FakeRunner.Ok();
        });
        FactoryHost first = StartHost();
        await WaitForAsync(() => _runner.Roles.Contains(CodeReviewer), "the reviewer run");
        await StopHostAsync(first);

        JobRecord beforeKill = _store.Load(JobId)!;
        Assert.Equal(Station.Review, beforeKill.Station);

        string capture = Path.Combine(_root, "stub-capture.json");
        int port = FindFreePort();
        SetPort(port);
        await using (EngineProcess engine = EngineProcess.Start(_clientFolder, new Dictionary<string, string> { ["STUB_CAPTURE"] = capture, ["STUB_MODE"] = "hang" }))
        {
            int stubId = await TestProcesses.WaitForPidAsync(capture + ".pid");
            int sleeperId = await TestProcesses.WaitForPidAsync(capture + ".child");

            using JsonDocument captured = JsonDocument.Parse(File.ReadAllText(capture));
            string arguments = captured.RootElement.GetProperty("args").GetRawText();
            Assert.Contains("review-code.md", arguments);

            await engine.KillAsync();

            await TestProcesses.AssertEndsAsync(stubId);
            await TestProcesses.AssertEndsAsync(sleeperId);
        }

        Assert.Equal(beforeKill, _store.Load(JobId)! with { DeniedCommands = beforeKill.DeniedCommands, AllowedProtectedPaths = beforeKill.AllowedProtectedPaths, OpenBlockers = beforeKill.OpenBlockers });
        Assert.DoesNotContain(ReadRunLog(JobId), entry => entry.Agent == CodeReviewer);

        FakeRunner afterRestart = new(_store);
        FactoryHost restarted = StartHost(runner: afterRestart);
        JobRecord atYou = await WaitForJobAsync(restarted, JobId, job => job.Station == Station.You);

        Assert.Equal([CodeReviewer, SummaryWriter], afterRestart.Roles);
        Assert.Equal(beforeKill.Round, atYou.Round);
        Assert.Equal(GoodGreeting, File.ReadAllText(Path.Combine(Worktree(JobId), "greeting.txt")));
    }

    [Theory]
    [InlineData("login-failure.json", true)]
    [InlineData("hand-built-session-limit.json", false)]
    public async Task EngineProgram_RunPausesTheJob_CardSaysWhetherTheLoginFailed(string reply, bool isLoginFailure)
    {
        AddTicket(JobId);
        int port = FindFreePort();
        SetPort(port);
        await using EngineProcess engine = EngineProcess.Start(_clientFolder, new Dictionary<string, string>
        {
            ["STUB_CAPTURE"] = Path.Combine(_root, "stub-capture.json"),
            ["STUB_MODE"] = "none",
            ["STUB_REPLY_FILE"] = Path.Combine(AppContext.BaseDirectory, "Fixtures", "runs", reply),
            ["STUB_EXIT_CODE"] = "1",
        });
        await engine.WaitForStateAsync(port);

        JsonElement card = await engine.WaitForParkedCardAsync(port, JobId);

        Assert.Equal(nameof(ParkReason.UsageLimit), card.GetProperty("parkedFor").GetString());
        Assert.Equal(isLoginFailure, card.GetProperty("isLoginFailure").GetBoolean());
    }

    [Fact]
    public async Task Restart_PendingDelivery_DeliversOnceAfterTheRestart()
    {
        AddTicket(JobId);
        FactoryHost first = StartHost();
        await WaitForJobAsync(first, JobId, job => job.Station == Station.You);
        await StopHostAsync(first);

        _store.Save(new JobStateMachine().Apply(_store.Load(JobId)!, new JobMove.Post()));

        FactoryHost restarted = StartHost();
        JobRecord delivered = await WaitForJobAsync(restarted, JobId, job => job.ChangeUrl is not null);

        Assert.Equal(Station.Deliver, delivered.Station);
        Assert.False(delivered.IsDeliveryPending);
        Assert.Equal("1", Git(Worktree(JobId), "rev-list", "--count", "main..HEAD"));
    }

    [Fact]
    public async Task WholeJob_RecordedLoginFailure_PausesWithNoRoundAndStaysPausedUntilTheRetry()
    {
        AddTicket(JobId);
        _runner.Next(Builder, (_, _, _) => Task.FromResult(RecordedLoginFailure()));
        FactoryHost first = StartHost();

        JobRecord paused = await WaitForJobAsync(first, JobId, job => job.ParkedFor is not null);

        Assert.Equal(ParkReason.UsageLimit, paused.ParkedFor);
        Assert.Equal(Station.Build, paused.Station);
        Assert.Equal(1, paused.Round);
        Assert.Contains("login failed", paused.Reason);
        Assert.Contains("OAuth session expired", paused.Reason);

        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(1, _runner.Roles.Count(role => role == Builder));
        Assert.Equal(ParkReason.UsageLimit, _store.Load(JobId)!.ParkedFor);

        await StopHostAsync(first);
        FactoryHost restarted = StartHost();
        JobRecord atYou = await WaitForJobAsync(restarted, JobId, job => job.Station == Station.You);

        Assert.Equal(1, atYou.Round);
        Assert.Equal(2, _runner.Roles.Count(role => role == Builder));
        Assert.Contains(ReadRunLog(JobId), entry => entry is { Agent: Builder, Outcome: RunOutcome.LoginFailure, Round: 1 });
    }

    [Fact]
    public async Task WholeJob_RecordedLoginFailure_TriesAgainLaterWithNoAction()
    {
        AddTicket(JobId);
        _runner.Next(SpecWriter, (_, _, _) => Task.FromResult(RecordedLoginFailure()));
        FactoryHost host = StartHost(FastTimings with { PausedRetry = TimeSpan.FromSeconds(1) });

        JobRecord atYou = await WaitForJobAsync(host, JobId, job => job.Station == Station.You);

        Assert.Equal(1, atYou.Round);
        Assert.Equal(2, _runner.Roles.Count(role => role == SpecWriter));
    }

    [Fact]
    public async Task Host_WorkThatThrows_KeepsTheJobAtItsStationAndStartsNoNewRun()
    {
        AddTicket(JobId);
        _runner.Next(SpecWriter, (_, _, _) => throw new IOException("the disk went away"));
        FactoryHost host = StartHost();

        await WaitForAsync(() => host.JobFaults.ContainsKey(JobId), "the fault");

        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.Contains("the disk went away", host.JobFaults[JobId].Message);
        Assert.Equal(Station.Spec, _store.Load(JobId)!.Station);
        Assert.Single(_runner.Roles);
    }

    [Theory]
    [InlineData("port", "port")]
    [InlineData("rootFolder", "rootFolder")]
    [InlineData("displayNames", "displayNames.ticket")]
    public async Task Start_ConfigMissesAField_StopsAndNamesTheField(string removedField, string namedField)
    {
        AddTicket(JobId);
        JsonObject config = ReadConfig();
        config.Remove(removedField);
        WriteConfig(config);

        ChildProcessResult result = await EngineProcess.RunToEndAsync(_clientFolder);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains($"'{namedField}'", Encoding.UTF8.GetString(result.Stderr));
        Assert.False(Directory.Exists(Path.Combine(_clientFolder, FactoryHost.JobsFolderName)));
    }

    [Fact]
    public async Task Start_RefusedAllowRule_StopsAndNamesTheRole()
    {
        JsonObject config = ReadConfig();
        config["allowLists"]![Builder]!.AsArray().Add("Bash(*)");
        WriteConfig(config);

        ChildProcessResult result = await EngineProcess.RunToEndAsync(_clientFolder);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains($"'{Builder}'", Encoding.UTF8.GetString(result.Stderr));
    }

    [Fact]
    public async Task Start_NoClientFolder_StopsAndSaysHowToStart()
    {
        ChildProcessResult result = await EngineProcess.RunToEndAsync(clientFolder: null);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("--client <folder>", Encoding.UTF8.GetString(result.Stderr));
    }

    [Fact]
    public async Task Start_GoodConfig_ListensOnTheLoopbackAddressOnly()
    {
        int port = FindFreePort();
        SetPort(port);

        await using EngineProcess engine = EngineProcess.Start(_clientFolder);
        await engine.WaitForStateAsync(port);

        IPEndPoint[] listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(endpoint => endpoint.Port == port).ToArray();
        Assert.Equal(IPAddress.Loopback, Assert.Single(listeners).Address);
    }

    [Fact]
    public async Task Start_PortTaken_StopsBeforeAnyJobExists()
    {
        AddTicket(JobId);
        using TcpListener holder = new(IPAddress.Loopback, 0);
        holder.Start();
        SetPort(((IPEndPoint)holder.LocalEndpoint).Port);

        ChildProcessResult result = await EngineProcess.RunToEndAsync(_clientFolder);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("cannot listen", Encoding.UTF8.GetString(result.Stderr));
        Assert.False(Directory.Exists(Path.Combine(_clientFolder, FactoryHost.JobsFolderName)));
    }

    private JsonObject ReadConfig()
    {
        return JsonNode.Parse(File.ReadAllText(Path.Combine(_clientFolder, ClientConfig.ConfigFileName)))!.AsObject();
    }

    private void WriteConfig(JsonObject config)
    {
        File.WriteAllText(Path.Combine(_clientFolder, ClientConfig.ConfigFileName), config.ToJsonString());
    }

    private void SetPort(int port)
    {
        JsonObject config = ReadConfig();
        config["port"] = port;
        WriteConfig(config);
    }

    private static int FindFreePort()
    {
        using TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();

        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    /// <summary>The engine program as a real process. It always runs inside a job object, so it cannot outlive the test.</summary>
    private sealed class EngineProcess : IAsyncDisposable
    {
        private static readonly TimeSpan ProcessBound = TimeSpan.FromSeconds(60);

        private readonly CancellationTokenSource _kill = new();
        private readonly Task<ChildProcessResult> _run;

        private EngineProcess(string? clientFolder, IReadOnlyDictionary<string, string>? variables)
        {
            ProcessStartInfo startInfo = new(Path.Combine(AppContext.BaseDirectory, "Factory.Engine.exe"));
            if (clientFolder is not null)
            {
                startInfo.WorkingDirectory = clientFolder;
                startInfo.ArgumentList.Add("--client");
                startInfo.ArgumentList.Add(clientFolder);
            }

            startInfo.ArgumentList.Add("--claude");
            startInfo.ArgumentList.Add(TestProcesses.StubPath);
            foreach ((string name, string value) in variables ?? new Dictionary<string, string>())
            {
                startInfo.Environment[name] = value;
            }

            _kill.CancelAfter(ProcessBound);
            _run = ChildProcess.RunAsync(startInfo, killOnClose: true, _kill.Token);
        }

        public static EngineProcess Start(string clientFolder, IReadOnlyDictionary<string, string>? variables = null)
        {
            return new EngineProcess(clientFolder, variables);
        }

        public static async Task<ChildProcessResult> RunToEndAsync(string? clientFolder)
        {
            await using EngineProcess engine = new(clientFolder, null);

            return await engine._run;
        }

        public async Task WaitForStateAsync(int port)
        {
            using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(5) };
            Stopwatch watch = Stopwatch.StartNew();
            while (watch.Elapsed < ProcessBound)
            {
                Assert.False(_run.IsCompleted, "The engine ended before it answered.");
                try
                {
                    HttpResponseMessage response = await client.GetAsync($"http://127.0.0.1:{port}/api/state");
                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        return;
                    }
                }
                catch (HttpRequestException)
                {
                    // The port does not listen yet.
                }

                await Task.Delay(100);
            }

            Assert.Fail("The engine never answered.");
        }

        /// <summary>Returns the job's card from the board once the job has parked.</summary>
        public async Task<JsonElement> WaitForParkedCardAsync(int port, string jobId)
        {
            using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(5) };
            Stopwatch watch = Stopwatch.StartNew();
            while (watch.Elapsed < ProcessBound)
            {
                using JsonDocument state = JsonDocument.Parse(await client.GetStringAsync($"http://127.0.0.1:{port}/api/state"));
                foreach (JsonElement card in state.RootElement.GetProperty("jobs").EnumerateArray())
                {
                    if (card.GetProperty("id").GetString() == jobId && card.GetProperty("parkedFor").ValueKind != JsonValueKind.Null)
                    {
                        return card.Clone();
                    }
                }

                await Task.Delay(100);
            }

            Assert.Fail($"Job {jobId} never parked.");

            throw new InvalidOperationException("Unreachable.");
        }

        /// <summary>Kills the program and everything it started, with no chance to save anything.</summary>
        public async Task KillAsync()
        {
            await _kill.CancelAsync();
            ChildProcessResult result = await _run;
            Assert.True(result.WasKilled);
        }

        public async ValueTask DisposeAsync()
        {
            await _kill.CancelAsync();
            await _run;
            _kill.Dispose();
        }
    }

    private sealed class FakeRunner(JobStore store) : IAgentRunner
    {
        public const string PromptPrefix = "prompt of ";

        public delegate Task<RunResult> Step(FakeRunner runner, AgentRunRequest request, CancellationToken cancellationToken);

        public sealed record Call(string Role, string Model, string JobId);

        private readonly Lock _lock = new();
        private readonly List<Call> _calls = [];
        private readonly Dictionary<string, Queue<Step>> _steps = [];
        private long _clock = DateTime.UtcNow.Ticks;
        private int _runsNow;
        private int _mostRunsAtOnce;

        public IReadOnlyList<Call> Calls
        {
            get
            {
                lock (_lock)
                {
                    return [.. _calls];
                }
            }
        }

        public IReadOnlyList<string> Roles => [.. Calls.Select(call => call.Role)];

        public int MostRunsAtOnce => Volatile.Read(ref _mostRunsAtOnce);

        public static RunResult Ok()
        {
            return new RunResult { Outcome = RunOutcome.Succeeded, ExitCode = 0, Message = "READY" };
        }

        public void Next(string role, Step step)
        {
            lock (_lock)
            {
                if (!_steps.TryGetValue(role, out Queue<Step>? queue))
                {
                    queue = new Queue<Step>();
                    _steps[role] = queue;
                }

                queue.Enqueue(step);
            }
        }

        public async Task<RunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            string role = request.CommonPrompt[PromptPrefix.Length..];
            Step? step;
            lock (_lock)
            {
                _calls.Add(new Call(role, request.Model, Path.GetFileName(request.JobFolder)));
                step = _steps.TryGetValue(role, out Queue<Step>? queue) && queue.TryDequeue(out Step? next) ? next : null;
                _runsNow++;
                _mostRunsAtOnce = Math.Max(_mostRunsAtOnce, _runsNow);
            }

            try
            {
                return step is not null ? await step(this, request, cancellationToken) : await RunDefaultAsync(role, request);
            }
            finally
            {
                lock (_lock)
                {
                    _runsNow--;
                }
            }
        }

        private Task<RunResult> RunDefaultAsync(string role, AgentRunRequest request)
        {
            return role switch
            {
                SpecWriter => WriteAsync(request, StationRunner.SpecFileName, "# Spec\n\nRISK: low\nSURFACES: none\n\nREADY\n"),
                Builder => Build(request, GoodGreeting),
                Verifier => WriteInRound(request, StationRunner.VerifyFileName, "# Verify\n\npassed\n"),
                CodeReviewer => WriteInRound(request, "review-code.md", "VERDICT: PASS\n"),
                SummaryWriter => WriteSummary(request),
                FindingsWriter => WriteAsync(request, DeliveryService.FindingsFileName, "# Findings\n\nREADY\n"),
                _ => throw new InvalidOperationException($"No default output for {role}."),
            };
        }

        /// <summary>Edits the worktree, as a builder does.</summary>
        public Task<RunResult> Build(AgentRunRequest request, string greeting)
        {
            File.WriteAllText(Path.Combine(request.WorktreeFolder, "greeting.txt"), greeting);

            return WriteAsync(request, StationRunner.BuildFileName, "# Build\n\nREADY\n");
        }

        public Task<RunResult> WriteInRound(AgentRunRequest request, string fileName, string text)
        {
            int round = store.Load(Path.GetFileName(request.JobFolder))!.Round;

            return WriteAsync(request, Path.Combine(StationRunner.RoundFolderName(round), fileName), text);
        }

        public Task<RunResult> WriteSummary(AgentRunRequest request)
        {
            JsonObject delivery = new() { ["commitMessage"] = CommitMessage, ["changeTitle"] = ChangeTitle, ["changeDescription"] = "It adds a greeting file." };
            WriteAsync(request, StationRunner.DeliveryFileName, delivery.ToJsonString());

            return WriteAsync(request, StationRunner.SummaryFileName, "# Summary\n\nREADY\n");
        }

        /// <summary>Writes a file with a time later than any earlier write, because two quick writes can share one clock tick.</summary>
        private Task<RunResult> WriteAsync(AgentRunRequest request, string relativePath, string text)
        {
            string path = Path.Combine(request.JobFolder, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            File.SetLastWriteTimeUtc(path, new DateTime(Interlocked.Add(ref _clock, TimeSpan.TicksPerSecond), DateTimeKind.Utc));

            return Task.FromResult(Ok());
        }
    }
}
