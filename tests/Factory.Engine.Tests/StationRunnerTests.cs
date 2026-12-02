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
public sealed class StationRunnerTests : IDisposable
{
    private const string JobId = "job-1";
    private const string TicketMarker = "TICKET-TEXT-MARKER";
    private const string SpecWriter = "spec-writer";
    private const string Builder = "builder";
    private const string Verifier = "verifier";
    private const string CodeReviewer = "reviewer-code";
    private const string SecurityReviewer = "reviewer-security";
    private const string SummaryWriter = "summary-writer";
    private const string ProtectedFile = "protected.props";
    private const string ReadySpec = "# Title\n\n## Rating\nRISK: low\nSURFACES: none\n\nREADY\n";
    private const string QuestionSpec = "# Title\n\n## Questions\n1. Which page?\n\nQUESTION\n";
    private const string SecuritySpec = "# Title\n\n## Rating\nRISK: high\nSURFACES: ui, security\n\nREADY\n";
    private const string CriteriaSpec = "# Title\n\n## Rating\nRISK: low\nSURFACES: none\n\n## Acceptance criteria\n1. The list shows.\n2. Save keeps the value.\n\nREADY\n";
    private const string ProvenVerify = "# Verify\n\n## Criteria\n1. The list shows: proven\n2. Save keeps the value: proven\n\npassed\n";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-station-" + Guid.NewGuid().ToString("N"));
    private readonly string _worktree;
    private readonly string _commonAgents;
    private readonly string _clientFolder;
    private readonly JobStore _store;
    private readonly FakeRunner _runner;
    private readonly List<string> _checksCalls = [];
    private readonly Queue<ScriptResult> _checksResults = new();
    private readonly List<string> _prepareCalls = [];
    private readonly Queue<ScriptResult> _prepareResults = new();

    public StationRunnerTests()
    {
        _worktree = Path.Combine(_root, "worktree");
        _commonAgents = Path.Combine(_root, "agents");
        _clientFolder = Path.Combine(_root, "client");
        _store = new JobStore(Path.Combine(_root, "jobs"));
        _runner = new FakeRunner(_store);

        Directory.CreateDirectory(_commonAgents);
        Directory.CreateDirectory(_clientFolder);
        foreach (string role in ClientConfig.RequiredRoles)
        {
            File.WriteAllText(Path.Combine(_commonAgents, role + ".md"), "prompt of " + role);
        }

        InitScratchRepo();
        NewJob();
    }

    public void Dispose()
    {
        DeleteFolder(_root);
    }

    private string JobFolder => _store.GetJobFolder(JobId);

    private string RoundFile(int round, string name)
    {
        return Path.Combine(JobFolder, StationRunner.RoundFolderName(round), name);
    }

    private JobRecord Saved => _store.Load(JobId)!;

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
        Git("init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(_worktree, "code.txt"), "code\n");
        File.WriteAllText(Path.Combine(_worktree, ProtectedFile), "pins\n");
        Git("add", "-A");
        Commit("seed");
        Git("checkout", "-q", "-b", "job");
    }

    private void Commit(string message)
    {
        Git("-c", "user.name=Test", "-c", "user.email=test@test.invalid", "commit", "-q", "--no-verify", "-m", message);
    }

    private void Git(params string[] arguments)
    {
        ChildProcessResult result = RunGit(arguments);
        Assert.True(result.ExitCode == 0, $"git {string.Join(' ', arguments)} exited with {result.ExitCode}: {System.Text.Encoding.UTF8.GetString(result.Stderr)}");
    }

    private ChildProcessResult RunGit(params string[] arguments)
    {
        ProcessStartInfo startInfo = new("git");
        startInfo.ArgumentList.Add("-C");
        startInfo.ArgumentList.Add(_worktree);
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using CancellationTokenSource bound = new(Bound);

        return ChildProcess.RunAsync(startInfo, killOnClose: true, bound.Token).GetAwaiter().GetResult();
    }

    /// <summary>Leaves the job's branch in an open merge of main, the way a conflicted Sync does: both sides change code.txt, and main also moves the protected file.</summary>
    private void OpenConflictedMerge(string? jobProtectedText = null, string targetProtectedText = "pins moved by the target\n")
    {
        File.WriteAllText(Path.Combine(_worktree, "code.txt"), "the job's code\n");
        if (jobProtectedText is not null)
        {
            File.WriteAllText(Path.Combine(_worktree, ProtectedFile), jobProtectedText);
        }

        Git("add", "-A");
        Commit("the job's commit");
        Git("checkout", "-q", "main");
        File.WriteAllText(Path.Combine(_worktree, "code.txt"), "the target's code\n");
        File.WriteAllText(Path.Combine(_worktree, ProtectedFile), targetProtectedText);
        Git("add", "-A");
        Commit("target moved");
        Git("checkout", "-q", "job");
        Assert.NotEqual(0, RunGit("-c", "user.name=Test", "-c", "user.email=test@test.invalid", "merge", "--no-edit", "main").ExitCode);
        Assert.Equal(0, RunGit("rev-parse", "--verify", "--quiet", "MERGE_HEAD").ExitCode);
    }

    private void NewJob(string jobId = JobId)
    {
        _store.Save(new JobRecord { Id = jobId, TicketId = "t1", TicketUrl = "https://tracker.test/t1" });
        _store.SaveTicket(jobId, "Please do this. " + TicketMarker);
    }

    private ClientConfig Config(int rounds = 3, IReadOnlyList<string>? securityPaths = null, bool baselineGate = false, IReadOnlyList<JobRisk>? specApproval = null)
    {
        Dictionary<string, RoleModel> models = ClientConfig.RequiredRoles.ToDictionary(role => role, _ => new RoleModel("sonnet", "sonnet", "opus"));

        return new ClientConfig
        {
            RootFolder = _root,
            ClientFolder = _clientFolder,
            Port = 5199,
            Concurrency = 1,
            Rounds = rounds,
            TimeLimits = ClientConfig.RequiredRoles.Select((role, index) => (role, index)).ToDictionary(pair => pair.role, pair => pair.index + 1),
            Models = models,
            AllowLists = ClientConfig.RequiredRoles.ToDictionary(role => role, role => new[] { "Read", $"Write({{jobFolder}}/{role}.md)" }),
            DenyRules = ["Read(//x/secrets/**)"],
            ProtectedPaths = [ProtectedFile, "locked/"],
            SecurityPaths = securityPaths ?? [],
            BaselineGate = baselineGate,
            SpecApproval = specApproval ?? [],
            RepoTargets = new Dictionary<string, string>(),
            DisplayNames = new DisplayNames("ticket", "change"),
        };
    }

    private StationRunner NewStation(int rounds = 3, IReadOnlyList<string>? securityPaths = null, bool baselineGate = false, IReadOnlyList<JobRisk>? specApproval = null)
    {
        return new StationRunner(Config(rounds, securityPaths, baselineGate, specApproval), _store, new JobStateMachine(rounds), _runner, FakePrepare, FakeChecks, _commonAgents);
    }

    private static string RatedSpec(string risk)
    {
        return $"# Title\n\n## Rating\nRISK: {risk}\nSURFACES: none\n\nREADY\n";
    }

    private static string ApprovalQuestion(string risk)
    {
        return $"The spec is ready in `spec.md`. The spec writer rated its risk {risk}. The answer `approve` starts the build with this spec. Any other answer goes to the spec writer as a correction.";
    }

    private string ReadQuestions()
    {
        return File.ReadAllText(Path.Combine(JobFolder, StationRunner.QuestionsFileName));
    }

    private static int CountOf(string text, string part)
    {
        return text.Split(part).Length - 1;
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

    private Task<ScriptResult> FakePrepare(string jobFolder, CancellationToken cancellationToken)
    {
        _prepareCalls.Add(jobFolder);
        if (_prepareResults.TryDequeue(out ScriptResult? result))
        {
            return Task.FromResult(result);
        }

        JsonObject json = new() { ["worktree"] = _worktree, ["branch"] = "job", ["target"] = "main" };

        return Task.FromResult(Script(0, json.ToJsonString()));
    }

    private Task<ScriptResult> FakeChecks(string jobFolder, CancellationToken cancellationToken)
    {
        _checksCalls.Add(jobFolder);

        return Task.FromResult(_checksResults.TryDequeue(out ScriptResult? result) ? result : Script(0));
    }

    private Task<JobRecord> Drive(StationRunner station)
    {
        return station.RunAsync(JobId).WaitAsync(Bound);
    }

    private static FakeRunner.Step Writes(string fileName, string text, RunResult? result = null)
    {
        return (runner, request) =>
        {
            runner.Write(request, fileName, text);

            return Task.FromResult(result ?? FakeRunner.Ok());
        };
    }

    private static FakeRunner.Step WritesInRound(string fileName, string text)
    {
        return (runner, request) =>
        {
            runner.WriteInRound(request, fileName, text);

            return Task.FromResult(FakeRunner.Ok());
        };
    }

    private static FakeRunner.Step Returns(RunResult result)
    {
        return (_, _) => Task.FromResult(result);
    }

    private static RunResult Failed(string message = "it crashed")
    {
        return new RunResult { Outcome = RunOutcome.Failed, ExitCode = 1, Message = message };
    }

    private static RunResult Paused(RunOutcome outcome)
    {
        return new RunResult { Outcome = outcome, ExitCode = 1, Message = "limit text" };
    }

    private List<RunLogEntry> ReadRunLog()
    {
        return File.ReadAllLines(Path.Combine(JobFolder, StationRunner.RunsFileName))
            .Select(line => JsonSerializer.Deserialize<RunLogEntry>(line, StationRunner.RunLogOptions)!)
            .ToList();
    }

    [Fact]
    public async Task RunAsync_CleanJob_PreparesAndReachesYou()
    {
        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        Assert.Null(job.ParkedFor);
        Assert.Equal(1, job.Round);
        Assert.Equal(_worktree, job.WorktreeFolder);
        Assert.Equal("main", job.TargetBranch);
        Assert.Equal(JobRisk.Low, job.Risk);
        Assert.Equal([SpecWriter, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
        Assert.Equal([JobFolder], _prepareCalls);
        Assert.Equal([JobFolder], _checksCalls);
        Assert.StartsWith("# Gate: passed", File.ReadAllText(RoundFile(1, StationRunner.GateFileName)));
        Assert.Equal(job, Saved with { DeniedCommands = job.DeniedCommands, AllowedProtectedPaths = job.AllowedProtectedPaths, OpenBlockers = job.OpenBlockers });
    }

    [Fact]
    public async Task RunAsync_SummaryWriter_RunsWhileTheJobIsAtReview()
    {
        await Drive(NewStation());

        Assert.Equal(Station.Review, _runner.Calls.Single(call => call.Role == SummaryWriter).JobAtStart.Station);
    }

    [Fact]
    public async Task RunAsync_EachRun_GetsItsRoleSettingsAndTheClientAddition()
    {
        Directory.CreateDirectory(Path.Combine(_clientFolder, "agents"));
        File.WriteAllText(Path.Combine(_clientFolder, "agents", Builder + ".md"), "client text of builder");
        ClientConfig config = Config();

        await Drive(NewStation());

        Assert.All(_runner.Calls, call =>
        {
            Assert.Equal("prompt of " + call.Role, call.Request.CommonPrompt);
            Assert.Equal(_root, call.Request.ClientRoot);
            Assert.Equal(_worktree, call.Request.WorktreeFolder);
            Assert.Equal("main", call.Request.TargetBranch);
            Assert.Equal(JobFolder, call.Request.JobFolder);
            Assert.Equal(config.AllowLists[call.Role], call.Request.AllowList);
            Assert.Equal(config.DenyRules, call.Request.DenyRules);
            Assert.Equal(TimeSpan.FromMinutes(config.TimeLimits[call.Role]), call.Request.TimeLimit);
            Assert.Equal(call.Role == Builder ? "client text of builder" : null, call.Request.ClientAddition);
        });
    }

    [Fact]
    public async Task RunAsync_TicketText_ReachesNoRunRequest()
    {
        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        Assert.Contains(TicketMarker, File.ReadAllText(Path.Combine(JobFolder, JobStore.TicketFileName)));
        Assert.All(_runner.Calls, call => Assert.DoesNotContain(TicketMarker, JsonSerializer.Serialize(call.Request)));
    }

    [Theory]
    [InlineData(1, """{"worktree":"x","target":"main"}""")]
    [InlineData(2, "")]
    [InlineData(0, "")]
    [InlineData(0, """{"worktree":"Z:/no/such/folder","target":"main"}""")]
    [InlineData(0, """{"target":"main"}""")]
    public async Task RunAsync_PrepareProblem_ParksAtQueueThenTryAgainStartsTheJob(int exitCode, string stdout)
    {
        _prepareResults.Enqueue(Script(exitCode, stdout, "no disk"));
        StationRunner station = NewStation();

        JobRecord parked = await Drive(station);

        Assert.Equal(Station.Queue, parked.Station);
        Assert.Equal(ParkReason.Environment, parked.ParkedFor);
        Assert.Empty(_runner.Calls);

        station.TryAgain(JobId);
        JobRecord job = await Drive(station);

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(2, _prepareCalls.Count);
    }

    [Fact]
    public async Task RunAsync_FailingGate_ReturnsToBuildWithTheLogAndNoAgentRun()
    {
        _checksResults.Enqueue(Script(1, """{"result":"fail"}""", "test X failed"));

        JobRecord job = await Drive(NewStation());

        Assert.Equal([SpecWriter, Builder, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
        Assert.Equal(2, job.Round);
        Assert.Equal(2, _checksCalls.Count);

        JobRecord secondBuild = _runner.Calls.Where(call => call.Role == Builder).Last().JobAtStart;
        Assert.Equal(2, secondBuild.Round);
        Assert.Contains("round-1/gate.md", secondBuild.Reason);

        string gate = File.ReadAllText(RoundFile(1, StationRunner.GateFileName));
        Assert.StartsWith("# Gate: failed", gate);
        Assert.Contains("test X failed", gate);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task RunAsync_GateEnvironmentFailure_ParksWithNoRoundThenTryAgainContinues(int exitCode)
    {
        _checksResults.Enqueue(Script(exitCode, string.Empty, "Docker is down"));
        StationRunner station = NewStation();

        JobRecord parked = await Drive(station);

        Assert.Equal(Station.Verify, parked.Station);
        Assert.Equal(ParkReason.Environment, parked.ParkedFor);
        Assert.Equal(1, parked.Round);
        Assert.Contains("Docker is down", parked.Reason);
        Assert.Equal([SpecWriter, Builder], _runner.Roles);
        Assert.StartsWith("# Gate: environment failure", File.ReadAllText(RoundFile(1, StationRunner.GateFileName)));

        station.TryAgain(JobId);
        JobRecord job = await Drive(station);

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(1, job.Round);
        Assert.Equal([SpecWriter, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
    }

    [Fact]
    public async Task RunAsync_BaselineGatePasses_RunsTheChecksOnceBeforeTheSpecWriter()
    {
        int checksBeforeSpec = -1;
        _runner.Next(SpecWriter, (runner, request) =>
        {
            checksBeforeSpec = _checksCalls.Count;
            runner.Write(request, "spec.md", ReadySpec);

            return Task.FromResult(FakeRunner.Ok());
        });

        JobRecord job = await Drive(NewStation(baselineGate: true));

        Assert.Equal(Station.You, job.Station);
        Assert.True(job.IsBaselineGateDone);
        Assert.Equal(1, checksBeforeSpec);
        Assert.Equal([JobFolder, JobFolder], _checksCalls);
        Assert.False(File.Exists(Path.Combine(JobFolder, StationRunner.BaselineGateFileName)));
    }

    [Fact]
    public async Task RunAsync_BaselineGateFails_ParksForAnAnswerWithTheLogAndTheAnswerRunsTheSpecWriterWithNoSecondBaseline()
    {
        _checksResults.Enqueue(Script(1, """{"result":"fail"}""", "test X fails on main"));
        StationRunner station = NewStation(baselineGate: true);

        JobRecord parked = await Drive(station);

        Assert.Equal(Station.Spec, parked.Station);
        Assert.Equal(ParkReason.Question, parked.ParkedFor);
        Assert.True(parked.IsBaselineGateDone);
        Assert.Equal(0, parked.Round);
        Assert.Contains(StationRunner.BaselineGateFileName, parked.Reason);
        Assert.Empty(_runner.Calls);
        string baseline = File.ReadAllText(Path.Combine(JobFolder, StationRunner.BaselineGateFileName));
        Assert.StartsWith("# Baseline gate: failed", baseline);
        Assert.Contains("test X fails on main", baseline);
        Assert.Throws<IllegalJobMoveException>(() => station.TryAgain(JobId));

        station.Answer(JobId, "Build on it. Leave test X alone.");
        JobRecord job = await Drive(station);

        Assert.Equal(Station.You, job.Station);
        Assert.Equal([SpecWriter, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
        Assert.Equal(2, _checksCalls.Count);
        string questions = File.ReadAllText(Path.Combine(JobFolder, StationRunner.QuestionsFileName));
        Assert.Contains("## Question: the target branch fails the checks", questions);
        Assert.Contains("Leave test X alone.", questions);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task RunAsync_BaselineGateEnvironmentFailure_ParksWithoutTheFlagAndTryAgainRunsTheBaselineAgain(int exitCode)
    {
        _checksResults.Enqueue(Script(exitCode, string.Empty, "Docker is down"));
        StationRunner station = NewStation(baselineGate: true);

        JobRecord parked = await Drive(station);

        Assert.Equal(Station.Spec, parked.Station);
        Assert.Equal(ParkReason.Environment, parked.ParkedFor);
        Assert.False(parked.IsBaselineGateDone);
        Assert.Contains("Docker is down", parked.Reason);
        Assert.Empty(_runner.Calls);
        Assert.False(File.Exists(Path.Combine(JobFolder, StationRunner.BaselineGateFileName)));

        station.TryAgain(JobId);
        JobRecord job = await Drive(station);

        Assert.Equal(Station.You, job.Station);
        Assert.True(job.IsBaselineGateDone);
        Assert.Equal(3, _checksCalls.Count);
    }

    [Fact]
    public async Task RunAsync_SecondJobOnAPassedCommit_TakesTheBaselineFromTheCache()
    {
        const string secondJob = "job-2";
        StationRunner station = NewStation(baselineGate: true);
        await Drive(station);
        NewJob(secondJob);

        JobRecord job = await station.RunAsync(secondJob).WaitAsync(Bound);

        Assert.Equal(Station.You, job.Station);
        Assert.True(job.IsBaselineGateDone);
        Assert.Equal([JobFolder, JobFolder, _store.GetJobFolder(secondJob)], _checksCalls);
    }

    [Fact]
    public async Task RunAsync_FailedBaselineGate_IsNeverCached()
    {
        const string secondJob = "job-2";
        _checksResults.Enqueue(Script(1, string.Empty, "test X fails on main"));
        _runner.Next(SpecWriter, Writes("spec.md", QuestionSpec));
        StationRunner station = NewStation(baselineGate: true);
        await Drive(station);
        NewJob(secondJob);

        JobRecord job = await station.RunAsync(secondJob).WaitAsync(Bound);

        Assert.Equal(ParkReason.Question, job.ParkedFor);
        Assert.True(job.IsBaselineGateDone);
        Assert.Equal([JobFolder, _store.GetJobFolder(secondJob)], _checksCalls);
    }

    [Fact]
    public async Task RunAsync_GitCannotResolveTheCommit_RunsTheBaselineAndCachesNothing()
    {
        const string secondJob = "job-2";
        string unborn = Path.Combine(_root, "unborn");
        TestGit.Run(_root, "init", "-q", "-b", "main", unborn);
        JsonObject prepared = new() { ["worktree"] = unborn, ["branch"] = "main", ["target"] = "main" };
        _prepareResults.Enqueue(Script(0, prepared.ToJsonString()));
        _prepareResults.Enqueue(Script(0, prepared.ToJsonString()));
        _runner.Next(SpecWriter, Writes("spec.md", QuestionSpec));
        _runner.Next(SpecWriter, Writes("spec.md", QuestionSpec));
        StationRunner station = NewStation(baselineGate: true);
        await Drive(station);
        NewJob(secondJob);

        JobRecord job = await station.RunAsync(secondJob).WaitAsync(Bound);

        Assert.Equal(ParkReason.Question, job.ParkedFor);
        Assert.True(job.IsBaselineGateDone);
        Assert.Equal([JobFolder, _store.GetJobFolder(secondJob)], _checksCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_SpecParksAfterAPassedBaseline_ARestartAndTheReleaseRunNoSecondBaseline(bool question)
    {
        _runner.Next(SpecWriter, question ? Writes("spec.md", QuestionSpec) : Returns(Paused(RunOutcome.SessionLimit)));

        JobRecord parked = await Drive(NewStation(baselineGate: true));

        Assert.Equal(Station.Spec, parked.Station);
        Assert.Equal(question ? ParkReason.Question : ParkReason.UsageLimit, parked.ParkedFor);
        Assert.Single(_checksCalls);

        StationRunner restarted = NewStation(baselineGate: true);
        if (question)
        {
            restarted.Answer(JobId, "The first page.");
        }
        else
        {
            restarted.TryAgain(JobId);
        }

        JobRecord job = await Drive(restarted);

        Assert.Equal(Station.You, job.Station);
        Assert.Equal([SpecWriter, SpecWriter, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
        Assert.Equal(2, _checksCalls.Count);
    }

    /// <summary>An unreadable <c>RISK:</c> line counts as high.</summary>
    [Theory]
    [InlineData("low", null)]
    [InlineData("medium", "medium")]
    [InlineData("high", "high")]
    [InlineData("severe", "high")]
    public async Task RunAsync_ReadySpecWithARiskInTheApprovalList_ParksWithTheQuestionAndOtherwiseGoesToBuild(string risk, string? askedRisk)
    {
        _runner.Next(SpecWriter, Writes("spec.md", RatedSpec(risk)));

        JobRecord job = await Drive(NewStation(specApproval: [JobRisk.Medium, JobRisk.High]));

        if (askedRisk is null)
        {
            Assert.Equal(Station.You, job.Station);
            Assert.Null(job.SpecApproval);
            Assert.False(File.Exists(Path.Combine(JobFolder, StationRunner.QuestionsFileName)));
            return;
        }

        Assert.Equal(Station.Spec, job.Station);
        Assert.Equal(ParkReason.Question, job.ParkedFor);
        Assert.Equal(SpecApproval.Asked, job.SpecApproval);
        Assert.Equal(0, job.Round);
        Assert.Null(job.Risk);
        Assert.Equal(ApprovalQuestion(askedRisk), job.Reason);
        Assert.Equal([SpecWriter], _runner.Roles);
        Assert.Contains($"## Question: the spec waits for approval\n\n{ApprovalQuestion(askedRisk)}\n\n", ReadQuestions());
    }

    /// <summary>The answer and the run come from fresh station runners, so the approval also holds across an engine restart before the build starts.</summary>
    [Theory]
    [InlineData("approve")]
    [InlineData("Approve.")]
    [InlineData("  APPROVE  ")]
    [InlineData("\napprove.\n")]
    public async Task RunAsync_ApproveAnswer_StartsTheBuildFromTheSameSpecWithNoSecondSpecWriterRun(string answer)
    {
        string spec = RatedSpec("high");
        _runner.Next(SpecWriter, Writes("spec.md", spec));
        await Drive(NewStation(specApproval: [JobRisk.High]));

        NewStation(specApproval: [JobRisk.High]).Answer(JobId, answer);

        Assert.Equal(SpecApproval.Approved, Saved.SpecApproval);
        Assert.Null(Saved.ParkedFor);

        JobRecord job = await Drive(NewStation(specApproval: [JobRisk.High]));

        Assert.Equal(Station.You, job.Station);
        Assert.Null(job.SpecApproval);
        Assert.Equal(JobRisk.High, job.Risk);
        Assert.Equal(1, job.Round);
        Assert.Equal(0, job.SpecRounds);
        Assert.Equal([SpecWriter, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
        Assert.Equal(spec, File.ReadAllText(Path.Combine(JobFolder, StationRunner.SpecFileName)));
        Assert.Equal(1, CountOf(ReadQuestions(), "## Question: the spec waits for approval"));
    }

    [Theory]
    [InlineData("high", true)]
    [InlineData("low", false)]
    public async Task RunAsync_CorrectionAnswer_RunsTheSpecWriterAgainAndAsksAgainOnlyForARiskInTheList(string newRisk, bool asksAgain)
    {
        _runner.Next(SpecWriter, Writes("spec.md", RatedSpec("high")));
        _runner.Next(SpecWriter, Writes("spec.md", RatedSpec(newRisk)));
        StationRunner station = NewStation(specApproval: [JobRisk.High]);
        await Drive(station);

        station.Answer(JobId, "Name the page Settings.");

        Assert.Null(Saved.SpecApproval);

        JobRecord job = await Drive(station);

        string questions = ReadQuestions();
        Assert.Contains("Name the page Settings.", questions);
        Assert.Equal(asksAgain ? 2 : 1, CountOf(questions, "## Question: the spec waits for approval"));
        Assert.All(ReadRunLog().Where(entry => entry.Agent == SpecWriter), entry => Assert.Equal(0, entry.Round));
        if (asksAgain)
        {
            Assert.Equal(ParkReason.Question, job.ParkedFor);
            Assert.Equal(SpecApproval.Asked, job.SpecApproval);
            Assert.Equal(0, job.Round);
            Assert.Equal([SpecWriter, SpecWriter], _runner.Roles);
            return;
        }

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(1, job.Round);
        Assert.Equal(0, job.SpecRounds);
        Assert.Equal([SpecWriter, SpecWriter, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
    }

    [Fact]
    public async Task RunAsync_CorrectionThenASpecWriterQuestion_TreatsTheNextAnswerAsAnAnswerToTheSpecWriter()
    {
        _runner.Next(SpecWriter, Writes("spec.md", RatedSpec("high")));
        _runner.Next(SpecWriter, Writes("spec.md", QuestionSpec));
        StationRunner station = NewStation(specApproval: [JobRisk.High]);
        await Drive(station);
        station.Answer(JobId, "Name the page Settings.");

        JobRecord parked = await Drive(station);

        Assert.Equal(ParkReason.Question, parked.ParkedFor);
        Assert.Null(parked.SpecApproval);
        Assert.Equal("1. Which page?", parked.Reason);
        Assert.Contains("## Question from the spec-writer, round 0", ReadQuestions());

        station.Answer(JobId, "approve");

        Assert.Null(Saved.SpecApproval);

        JobRecord job = await Drive(station);

        Assert.Equal(Station.You, job.Station);
        Assert.Equal([SpecWriter, SpecWriter, SpecWriter, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("# Title\n\n## Rating\nRISK: high\n\n## Questions\n1. Which page?\n\nQUESTION\n")]
    [InlineData("# Title\n\n## Rating\nRISK: high\n")]
    public async Task RunAsync_ApproveAnswerWithAMissingOrUnreadySpec_RunsTheSpecWriterAgainAndAsksAgain(string? specAtApproval)
    {
        _runner.Next(SpecWriter, Writes("spec.md", RatedSpec("high")));
        _runner.Next(SpecWriter, Writes("spec.md", RatedSpec("high")));
        StationRunner station = NewStation(specApproval: [JobRisk.High]);
        await Drive(station);
        station.Answer(JobId, "approve");
        string specFile = Path.Combine(JobFolder, StationRunner.SpecFileName);
        if (specAtApproval is null)
        {
            File.Delete(specFile);
        }
        else
        {
            File.WriteAllText(specFile, specAtApproval);
        }

        JobRecord job = await Drive(station);

        Assert.Equal(Station.Spec, job.Station);
        Assert.Equal(ParkReason.Question, job.ParkedFor);
        Assert.Equal(SpecApproval.Asked, job.SpecApproval);
        Assert.Equal([SpecWriter, SpecWriter], _runner.Roles);
        Assert.Equal(2, CountOf(ReadQuestions(), "## Question: the spec waits for approval"));
    }

    [Fact]
    public async Task RunAsync_FailedBaselineThenAReadySpecInTheList_AsksTheTwoEngineQuestionsInTurn()
    {
        _checksResults.Enqueue(Script(1, string.Empty, "test X fails on main"));
        _runner.Next(SpecWriter, Writes("spec.md", RatedSpec("high")));
        StationRunner station = NewStation(baselineGate: true, specApproval: [JobRisk.High]);
        await Drive(station);
        station.Answer(JobId, "Build on it.");

        Assert.Null(Saved.SpecApproval);

        JobRecord parked = await Drive(station);

        Assert.Equal(ParkReason.Question, parked.ParkedFor);
        Assert.Equal(SpecApproval.Asked, parked.SpecApproval);
        Assert.Equal(ApprovalQuestion("high"), parked.Reason);

        station.Answer(JobId, "approve");
        JobRecord job = await Drive(station);

        Assert.Equal(Station.You, job.Station);
        Assert.Equal([SpecWriter, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
        string questions = ReadQuestions();
        int baseline = questions.IndexOf("## Question: the target branch fails the checks", StringComparison.Ordinal);
        int baselineAnswer = questions.IndexOf("Build on it.", StringComparison.Ordinal);
        int approval = questions.IndexOf("## Question: the spec waits for approval", StringComparison.Ordinal);
        int approveAnswer = questions.IndexOf("### Answer\n\napprove", StringComparison.Ordinal);
        Assert.True(baseline >= 0 && baseline < baselineAnswer && baselineAnswer < approval && approval < approveAnswer, questions);
    }

    [Fact]
    public async Task RunAsync_FeedbackAfterAnApprovedSpec_GoesToBuildWithNoSecondApproval()
    {
        _runner.Next(SpecWriter, Writes("spec.md", RatedSpec("high")));
        StationRunner station = NewStation(specApproval: [JobRisk.High]);
        await Drive(station);
        station.Answer(JobId, "approve");
        await Drive(station);
        _store.Save(new JobStateMachine().Apply(Saved, new JobMove.Feedback()));

        JobRecord job = await Drive(station);

        Assert.Equal(Station.You, job.Station);
        Assert.Null(job.ParkedFor);
        Assert.Equal([SpecWriter, Builder, Verifier, CodeReviewer, SummaryWriter, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
        Assert.Equal(1, CountOf(ReadQuestions(), "## Question: the spec waits for approval"));
    }

    [Fact]
    public async Task RunAsync_ProtectedPathInDiff_FailsTheGateWithoutChecksOrAgent()
    {
        _runner.Next(Builder, (runner, request) =>
        {
            File.WriteAllText(Path.Combine(_worktree, ProtectedFile), "changed pins\n");
            runner.Write(request, "build.md", "READY\n");

            return Task.FromResult(FakeRunner.Ok());
        });
        _runner.Next(Builder, (runner, request) =>
        {
            Git("checkout", "--", ProtectedFile);
            runner.Write(request, "build.md", "READY\n");

            return Task.FromResult(FakeRunner.Ok());
        });

        JobRecord job = await Drive(NewStation());

        Assert.Equal([SpecWriter, Builder, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
        Assert.Equal(2, job.Round);
        Assert.Single(_checksCalls);
        Assert.Contains(ProtectedFile, _runner.Calls.Where(call => call.Role == Builder).Last().JobAtStart.Reason);
        Assert.Contains(ProtectedFile, File.ReadAllText(RoundFile(1, StationRunner.GateFileName)));
    }

    [Fact]
    public async Task RunGateAsync_CommittedChangeToProtectedPath_Fails()
    {
        File.WriteAllText(Path.Combine(_worktree, ProtectedFile), "changed pins\n");
        Git("add", "-A");
        Commit("the one commit");

        GateResult gate = await NewStation().RunGateAsync(JobInProgress());

        Assert.Equal(GateOutcome.Failed, gate.Outcome);
        Assert.Contains(ProtectedFile, gate.Reason);
        Assert.Empty(_checksCalls);
    }

    [Fact]
    public async Task RunGateAsync_AllowedProtectedPath_PassesToTheChecks()
    {
        File.WriteAllText(Path.Combine(_worktree, ProtectedFile), "changed pins\n");

        GateResult gate = await NewStation().RunGateAsync(JobInProgress() with { AllowedProtectedPaths = [ProtectedFile.ToUpperInvariant()] });

        Assert.Equal(GateOutcome.Passed, gate.Outcome);
        Assert.Single(_checksCalls);
    }

    [Fact]
    public async Task RunGateAsync_OneProtectedPathAllowedAndOneNot_FailsOnTheOther()
    {
        File.WriteAllText(Path.Combine(_worktree, ProtectedFile), "changed pins\n");
        Directory.CreateDirectory(Path.Combine(_worktree, "locked"));
        File.WriteAllText(Path.Combine(_worktree, "locked", "new.txt"), "new\n");

        GateResult gate = await NewStation().RunGateAsync(JobInProgress() with { AllowedProtectedPaths = [ProtectedFile] });

        Assert.Equal(GateOutcome.Failed, gate.Outcome);
        Assert.Contains("locked/new.txt", gate.Reason);
        Assert.DoesNotContain(ProtectedFile, gate.Reason);
        Assert.Empty(_checksCalls);
    }

    [Fact]
    public async Task RunGateAsync_NewFileInProtectedFolder_Fails()
    {
        Directory.CreateDirectory(Path.Combine(_worktree, "locked"));
        File.WriteAllText(Path.Combine(_worktree, "locked", "new.txt"), "new\n");

        GateResult gate = await NewStation().RunGateAsync(JobInProgress());

        Assert.Equal(GateOutcome.Failed, gate.Outcome);
        Assert.Contains("locked/new.txt", gate.Reason);
    }

    [Fact]
    public async Task RunGateAsync_ProtectedPathRenamedAway_Fails()
    {
        Git("mv", ProtectedFile, "other.props");

        GateResult gate = await NewStation().RunGateAsync(JobInProgress());

        Assert.Equal(GateOutcome.Failed, gate.Outcome);
        Assert.Contains(ProtectedFile, gate.Reason);
    }

    [Fact]
    public async Task RunGateAsync_TargetMovedOnAProtectedPath_DoesNotCountAsTheJobsChange()
    {
        Git("checkout", "-q", "main");
        File.WriteAllText(Path.Combine(_worktree, ProtectedFile), "pins moved by someone else\n");
        Git("add", "-A");
        Commit("target moved");
        Git("checkout", "-q", "job");
        File.WriteAllText(Path.Combine(_worktree, "code.txt"), "the job's change\n");

        GateResult gate = await NewStation().RunGateAsync(JobInProgress());

        Assert.Equal(GateOutcome.Passed, gate.Outcome);
        Assert.Single(_checksCalls);
    }

    [Fact]
    public async Task RunGateAsync_OpenMerge_TheTargetsProtectedChangeDoesNotCount()
    {
        OpenConflictedMerge();

        GateResult gate = await NewStation().RunGateAsync(JobInProgress());

        Assert.Equal(GateOutcome.Passed, gate.Outcome);
        Assert.Single(_checksCalls);
    }

    [Fact]
    public async Task RunGateAsync_OpenMerge_TheJobsOwnConflictOnAProtectedPathCounts()
    {
        OpenConflictedMerge(jobProtectedText: "pins moved by the job\n");

        GateResult gate = await NewStation().RunGateAsync(JobInProgress());

        Assert.Equal(GateOutcome.Failed, gate.Outcome);
        Assert.Contains(ProtectedFile, gate.Reason);
        Assert.Empty(_checksCalls);
    }

    [Fact]
    public async Task RunGateAsync_OpenMerge_AnEditOnTopOfTheTargetsProtectedChangeCounts()
    {
        OpenConflictedMerge();
        File.WriteAllText(Path.Combine(_worktree, ProtectedFile), "pins moved by the builder\n");

        GateResult gate = await NewStation().RunGateAsync(JobInProgress());

        Assert.Equal(GateOutcome.Failed, gate.Outcome);
        Assert.Contains(ProtectedFile, gate.Reason);
    }

    [Fact]
    public async Task RunGateAsync_OpenMerge_ANewFileInAProtectedFolderCounts()
    {
        OpenConflictedMerge();
        Directory.CreateDirectory(Path.Combine(_worktree, "locked"));
        File.WriteAllText(Path.Combine(_worktree, "locked", "new.txt"), "new\n");

        GateResult gate = await NewStation().RunGateAsync(JobInProgress());

        Assert.Equal(GateOutcome.Failed, gate.Outcome);
        Assert.Contains("locked/new.txt", gate.Reason);
    }

    [Fact]
    public async Task RunGateAsync_OpenMerge_AProtectedChangeInTheJobsCommitWaitsForTheFinishedMerge()
    {
        OpenConflictedMerge(jobProtectedText: "pins moved by the job\n", targetProtectedText: "pins\n");

        GateResult during = await NewStation().RunGateAsync(JobInProgress());

        Assert.Equal(GateOutcome.Passed, during.Outcome);

        File.WriteAllText(Path.Combine(_worktree, "code.txt"), "both sides' code\n");
        Git("add", "-A");
        Commit("finish the merge");

        GateResult after = await NewStation().RunGateAsync(JobInProgress());

        Assert.Equal(GateOutcome.Failed, after.Outcome);
        Assert.Contains(ProtectedFile, after.Reason);
    }

    [Fact]
    public async Task RunGateAsync_UnknownTarget_IsAnEnvironmentFailure()
    {
        GateResult gate = await NewStation().RunGateAsync(JobInProgress() with { TargetBranch = "no-such-branch" });

        Assert.Equal(GateOutcome.EnvironmentFailure, gate.Outcome);
        Assert.Contains("diff", gate.Reason);
        Assert.Empty(_checksCalls);
    }

    private JobRecord JobInProgress()
    {
        return Saved with { Station = Station.Verify, Round = 1, WorktreeFolder = _worktree, TargetBranch = "main" };
    }

    [Theory]
    [InlineData("Directory.Packages.props", "Directory.Packages.props", true)]
    [InlineData("src/app/directory.packages.props", "Directory.Packages.props", true)]
    [InlineData("Directory.Packages.props.bak", "Directory.Packages.props", false)]
    [InlineData("tests/check.sh", "tests/", true)]
    [InlineData("src/tests/check.sh", "tests/", false)]
    [InlineData("TESTS/check.sh", "tests\\", true)]
    [InlineData("tests/check.sh", "tests", true)]
    [InlineData("src/tests/check.sh", "tests", true)]
    [InlineData("build/ci.yml", "build/ci.yml", true)]
    [InlineData("src/build/ci.yml", "build/ci.yml", false)]
    [InlineData("build/ci.yml", "./build/ci.yml", true)]
    [InlineData("code.txt", "tests/", false)]
    [InlineData(".env", ".env", true)]
    [InlineData("src/app/.env", ".env", true)]
    [InlineData(".env.local", ".env.*", true)]
    [InlineData("src/app/.env.production", ".env.*", true)]
    [InlineData(".env", ".env.*", false)]
    [InlineData("my.env.local", ".env.*", false)]
    [InlineData("deploy/site.pem", "*.pem", true)]
    [InlineData("SITE.PEM", "*.pem", true)]
    [InlineData("site.pem.txt", "*.pem", false)]
    [InlineData("certs/site.pfx", "*.pfx", true)]
    [InlineData("src/app/signing.key", "*.key", true)]
    [InlineData("src/app/ApiKey.cs", "*.key", false)]
    [InlineData("src/app/keys/data.xml", "keys", true)]
    [InlineData("keys/data.xml", "keys", true)]
    [InlineData("src/app/monkeys/data.xml", "keys", false)]
    [InlineData("build/x.pem", "build/*.pem", false)]
    public void MatchesAny_Entry_MatchesItsKindOfPath(string path, string entry, bool expected)
    {
        Assert.Equal(expected, ChangedPaths.MatchesAny(path, [entry]));
    }

    [Fact]
    public async Task RunAsync_VerifierFindsGaps_ReturnsToBuild()
    {
        _runner.Next(Verifier, WritesInRound("verify.md", "# Verify\n\ngaps_found\n"));

        JobRecord job = await Drive(NewStation());

        Assert.Equal([SpecWriter, Builder, Verifier, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
        Assert.Equal(2, job.Round);
        Assert.Contains("round-1/verify.md", _runner.Calls.Where(call => call.Role == Builder).Last().JobAtStart.Reason);
    }

    /// <summary>The first run fails, fails after it wrote a verdict, or writes no verdict. The second run never sees the first run's file.</summary>
    [Theory]
    [InlineData(true, null)]
    [InlineData(true, "passed")]
    [InlineData(false, "no such word")]
    public async Task RunAsync_VerifierProblemOnce_RunsItAgainAndKeepsTheRound(bool failedRun, string? lastLine)
    {
        _runner.Next(Verifier, (runner, request) =>
        {
            if (lastLine is not null)
            {
                runner.WriteInRound(request, "verify.md", "# Verify\n\n" + lastLine + "\n");
            }

            return Task.FromResult(failedRun ? Failed() : FakeRunner.Ok());
        });
        bool firstFileLeft = true;
        _runner.Next(Verifier, (runner, request) =>
        {
            firstFileLeft = File.Exists(RoundFile(1, "verify.md"));
            runner.WriteInRound(request, "verify.md", "# Verify\n\npassed\n");

            return Task.FromResult(FakeRunner.Ok());
        });

        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(1, job.Round);
        Assert.Null(job.Reason);
        Assert.Equal([SpecWriter, Builder, Verifier, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
        Assert.Equal([failedRun ? RunOutcome.Failed : RunOutcome.Succeeded, RunOutcome.Succeeded], ReadRunLog().Where(entry => entry.Agent == Verifier).Select(entry => entry.Outcome));
        Assert.False(firstFileLeft);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_VerifierProblemTwice_ReturnsToBuildWithTheReason(bool failedRun)
    {
        for (int run = 0; run < 2; run++)
        {
            _runner.Next(Verifier, failedRun ? Returns(Failed()) : WritesInRound("verify.md", "# Verify\n\nno such word\n"));
        }

        JobRecord job = await Drive(NewStation());

        Assert.Equal([SpecWriter, Builder, Verifier, Verifier, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
        Assert.Equal(2, job.Round);
        string reason = _runner.Calls.Where(call => call.Role == Builder).Last().JobAtStart.Reason!;
        Assert.Contains("The verifier failed twice.", reason);
        Assert.Contains(failedRun ? "it crashed" : "round-1/verify.md", reason);
    }

    /// <summary>The first file lists too few entries, or holds an entry that its verdict forbids.</summary>
    [Theory]
    [InlineData("1. The list shows: proven\n")]
    [InlineData("1. The list shows: proven\n2. Save keeps the value: unverified\n")]
    public async Task RunAsync_VerifyMismatchOnce_RunsItAgainAndKeepsTheRound(string criteria)
    {
        _runner.Next(SpecWriter, Writes("spec.md", CriteriaSpec));
        _runner.Next(Verifier, WritesInRound("verify.md", $"# Verify\n\n## Criteria\n{criteria}\npassed\n"));
        _runner.Next(Verifier, WritesInRound("verify.md", ProvenVerify));

        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(1, job.Round);
        Assert.Null(job.Reason);
        Assert.Equal([SpecWriter, Builder, Verifier, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
    }

    [Theory]
    [InlineData("1. The list shows: proven\n", "too few entries: 1")]
    [InlineData("1. The list shows: proven\n2. Save keeps the value: failed\n", "Entry 2 says failed")]
    public async Task RunAsync_VerifyMismatchTwice_ReturnsToBuildWithTheMismatch(string criteria, string expected)
    {
        _runner.Next(SpecWriter, Writes("spec.md", CriteriaSpec));
        for (int run = 0; run < 2; run++)
        {
            _runner.Next(Verifier, WritesInRound("verify.md", $"# Verify\n\n## Criteria\n{criteria}\npassed\n"));
        }

        _runner.Next(Verifier, WritesInRound("verify.md", ProvenVerify));

        JobRecord job = await Drive(NewStation());

        Assert.Equal([SpecWriter, Builder, Verifier, Verifier, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
        Assert.Equal(2, job.Round);
        string reason = _runner.Calls.Where(call => call.Role == Builder).Last().JobAtStart.Reason!;
        Assert.Contains("The verifier failed twice.", reason);
        Assert.Contains(expected, reason);
        Assert.Contains("round-1/verify.md", reason);
        Assert.Contains(expected, File.ReadAllText(RoundFile(1, StationRunner.FailReasonFileName)));
    }

    [Fact]
    public async Task RunAsync_RuntimeUnverified_Continues()
    {
        _runner.Next(Verifier, WritesInRound("verify.md", "# Verify\n\nruntime-unverified\n"));

        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(1, job.Round);
    }

    private async Task<string> FingerprintNowAsync()
    {
        FingerprintResult now = await WorktreeFingerprint.TakeAsync(_worktree).WaitAsync(Bound);
        Assert.Null(now.Error);

        return now.Fingerprint;
    }

    [Fact]
    public async Task RunAsync_WorktreeUnchangedAfterTheGate_ReachesYouWithItsFingerprint()
    {
        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(1, job.Round);
        Assert.Equal(await FingerprintNowAsync(), job.GateFingerprint);
    }

    [Theory]
    [InlineData(Verifier, "verify.md", "# Verify\n\npassed\n", "The verifier changed the worktree after the gate: stray.txt.")]
    [InlineData(CodeReviewer, "review-code.md", "VERDICT: PASS\n", "The worktree changed between the gate and the end of the review: stray.txt.")]
    public async Task RunAsync_RunChangesTheWorktreeAfterTheGate_FailsTheRoundAndNamesThePath(string role, string fileName, string text, string expected)
    {
        _runner.Next(role, (runner, request) =>
        {
            File.WriteAllText(Path.Combine(_worktree, "stray.txt"), "stray\n");
            runner.WriteInRound(request, fileName, text);

            return Task.FromResult(FakeRunner.Ok());
        });

        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(2, job.Round);
        Assert.Equal(expected, _runner.Calls.Where(call => call.Role == Builder).Last().JobAtStart.Reason);
        Assert.Contains(expected, File.ReadAllText(RoundFile(1, StationRunner.FailReasonFileName)));
    }

    [Theory]
    [InlineData(Verifier, "verify.md", "# Verify\n\npassed\n", Station.Verify)]
    [InlineData(CodeReviewer, "review-code.md", "VERDICT: PASS\n", Station.Review)]
    public async Task RunAsync_GitCannotTakeTheFingerprint_ParksForTheEnvironmentAndTryAgainRunsTheStationAgain(string role, string fileName, string text, Station parkedAt)
    {
        string gitFolder = Path.Combine(_worktree, ".git");
        string movedGitFolder = Path.Combine(_root, "moved-git");
        _runner.Next(role, (runner, request) =>
        {
            Directory.Move(gitFolder, movedGitFolder);
            runner.WriteInRound(request, fileName, text);

            return Task.FromResult(FakeRunner.Ok());
        });
        StationRunner station = NewStation();

        JobRecord parked = await Drive(station);

        Assert.Equal(parkedAt, parked.Station);
        Assert.Equal(ParkReason.Environment, parked.ParkedFor);
        Assert.Equal(1, parked.Round);
        Assert.Contains("fingerprint", parked.Reason);

        Directory.Move(movedGitFolder, gitFolder);
        station.TryAgain(JobId);
        JobRecord job = await Drive(station);

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(1, job.Round);
        Assert.Equal(2, _runner.Roles.Count(called => called == role));
    }

    [Fact]
    public async Task RunAsync_BuilderStarts_ClearsTheGateFingerprint()
    {
        _runner.Next(Verifier, WritesInRound("verify.md", "# Verify\n\ngaps_found\n"));

        await Drive(NewStation());

        Assert.NotNull(_runner.Calls.First(call => call.Role == Verifier).JobAtStart.GateFingerprint);
        Assert.Null(_runner.Calls.Where(call => call.Role == Builder).Last().JobAtStart.GateFingerprint);
    }

    [Fact]
    public async Task RunAsync_FailingGate_ClearsTheGateFingerprint()
    {
        _store.Save(JobInProgress() with { RoutedBuilderModel = "sonnet", Risk = JobRisk.Low, GateFingerprint = "an older fingerprint" });
        _checksResults.Enqueue(Script(1, stderr: "a check failed"));

        JobRecord job = await Drive(NewStation(rounds: 1));

        Assert.Equal(Station.You, job.Station);
        Assert.Null(job.GateFingerprint);
    }

    [Fact]
    public async Task RunAsync_RunThatLeavesAnOlderFile_CountsAsNoResult()
    {
        _runner.Next(Builder, Returns(FakeRunner.Ok()));

        Directory.CreateDirectory(JobFolder);
        File.WriteAllText(Path.Combine(JobFolder, "build.md"), "READY\n");

        JobRecord job = await Drive(NewStation());

        Assert.Equal(2, job.Round);
        Assert.Equal([SpecWriter, Builder, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
    }

    [Fact]
    public async Task RunAsync_AnyChanges_ReturnsToBuildWithTheReviewFile()
    {
        _runner.Next(SpecWriter, Writes("spec.md", SecuritySpec));
        _runner.Next(SecurityReviewer, WritesInRound("review-security.md", "VERDICT: CHANGES\n\nfix it\n"));

        JobRecord job = await Drive(NewStation());

        Assert.Equal(2, job.Round);
        Assert.Equal(Station.You, job.Station);
        Assert.Equal(2, _runner.Roles.Count(role => role == Builder));
        Assert.Single(_runner.Roles, SummaryWriter);
        string reason = _runner.Calls.Where(call => call.Role == Builder).Last().JobAtStart.Reason!;
        Assert.Contains("round-1/review-security.md", reason);
        Assert.DoesNotContain("review-code.md", reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("SURFACES: maybe\n")]
    [InlineData("SURFACES: none | ui\n")]
    public async Task RunAsync_MissingOrMalformedSurfaces_RunsTheSecurityReviewer(string surfaces)
    {
        _runner.Next(SpecWriter, Writes("spec.md", $"# Title\n\n## Rating\nRISK: low\n{surfaces}\nREADY\n"));

        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        Assert.Contains(SecurityReviewer, _runner.Roles);
    }

    /// <summary>The spec flags no security. The builder writes the path, and the reviewer runs only when a security path matches it. A new file counts, with or without a commit.</summary>
    [Theory]
    [InlineData("db/schema.sql", "db/", false, true)]
    [InlineData("db/schema.sql", "db/", true, true)]
    [InlineData("src/Auth/Login.cs", "Auth", false, true)]
    [InlineData("deploy/site.pem", "*.pem", true, true)]
    [InlineData("src/db/schema.sql", "db/", false, false)]
    [InlineData("src/ui/page.cs", "db/", false, false)]
    [InlineData("site.pem.txt", "*.pem", false, false)]
    public async Task RunAsync_SpecWithoutSecurity_RunsTheSecurityReviewerOnlyWhenTheDiffChangesASecurityPath(string changedPath, string securityPath, bool commit, bool expected)
    {
        _runner.Next(Builder, (runner, request) =>
        {
            string file = Path.Combine(_worktree, changedPath);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "changed\n");
            if (commit)
            {
                Git("add", "-A");
                Commit("the builder's commit");
            }

            runner.Write(request, "build.md", "READY\n");

            return Task.FromResult(FakeRunner.Ok());
        });

        JobRecord job = await Drive(NewStation(securityPaths: [securityPath]));

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(expected, _runner.Roles.Contains(SecurityReviewer));
        Assert.Equal(expected, File.Exists(RoundFile(1, StationRunner.SecurityTriggerFileName)));
    }

    [Fact]
    public async Task RunAsync_SpecWithSecurityAndASecurityPathList_RunsTheSecurityReviewerWithoutATriggerFile()
    {
        _runner.Next(SpecWriter, Writes("spec.md", SecuritySpec));

        JobRecord job = await Drive(NewStation(securityPaths: ["db/"]));

        Assert.Equal(Station.You, job.Station);
        Assert.Contains(SecurityReviewer, _runner.Roles);
        Assert.False(File.Exists(RoundFile(1, StationRunner.SecurityTriggerFileName)));
    }

    /// <summary>The target branch does not exist, so git cannot read the diff. Only a job with a security path list needs that diff, so only it fails closed.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_GitCannotReadTheDiff_RunsTheSecurityReviewerOnlyWithASecurityPathList(bool listed)
    {
        StartAtReview(ReadySpec, "no-such-branch");

        JobRecord job = await Drive(NewStation(securityPaths: listed ? ["db/"] : []));

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(listed, _runner.Roles.Contains(SecurityReviewer));
        Assert.Equal(listed, File.Exists(RoundFile(1, StationRunner.SecurityTriggerFileName)));
    }

    [Fact]
    public async Task RunAsync_ReviewWithoutATargetBranch_KeepsTheSpecsAnswer()
    {
        StartAtReview(ReadySpec, targetBranch: null);

        JobRecord job = await Drive(NewStation(securityPaths: ["db/"]));

        Assert.Equal(Station.You, job.Station);
        Assert.DoesNotContain(SecurityReviewer, _runner.Roles);
    }

    [Fact]
    public async Task RunAsync_ReviewRunAgainWithoutASecurityPathHit_RemovesTheOldTriggerFile()
    {
        StartAtReview(ReadySpec, "main");
        Directory.CreateDirectory(Path.GetDirectoryName(RoundFile(1, StationRunner.SecurityTriggerFileName))!);
        File.WriteAllText(RoundFile(1, StationRunner.SecurityTriggerFileName), "left by an earlier pass\n");

        await Drive(NewStation(securityPaths: ["db/"]));

        Assert.DoesNotContain(SecurityReviewer, _runner.Roles);
        Assert.False(File.Exists(RoundFile(1, StationRunner.SecurityTriggerFileName)));
    }

    /// <summary>Puts the job at Review in round 1 with a spec, as a restart or a try again finds it.</summary>
    private void StartAtReview(string spec, string? targetBranch)
    {
        File.WriteAllText(Path.Combine(JobFolder, "spec.md"), spec);
        _store.Save(Saved with { Station = Station.Review, Round = 1, Risk = JobRisk.Low, WorktreeFolder = _worktree, TargetBranch = targetBranch });
    }

    [Fact]
    public async Task RunAsync_FailedRoundThenPause_KeepsTheFailReasonInTheRoundFolder()
    {
        _checksResults.Enqueue(Script(1, stderr: "a check failed"));
        _runner.Next(Builder, Writes("build.md", "# Build\n\nREADY\n"));
        _runner.Next(Builder, Returns(Paused(RunOutcome.SessionLimit)));
        StationRunner station = NewStation();

        JobRecord paused = await Drive(station);

        Assert.Equal(ParkReason.UsageLimit, paused.ParkedFor);
        Assert.DoesNotContain("checks failed", paused.Reason);
        Assert.Null(station.TryAgain(JobId).Reason);
        string reason = File.ReadAllText(RoundFile(1, "fail-reason.md"));
        Assert.StartsWith("# Round 1 failed\n\n## Summary\n- ", reason);
        Assert.Contains("The checks failed", reason);
    }

    [Fact]
    public async Task RunAsync_LastRoundFails_TheSummaryWriterCanReadTheFailReason()
    {
        string? seenBySummaryWriter = null;
        _runner.Next(CodeReviewer, WritesInRound("review-code.md", "VERDICT: CHANGES\n\nfix it\n"));
        _runner.Next(SummaryWriter, (runner, request) =>
        {
            seenBySummaryWriter = File.ReadAllText(Path.Combine(request.JobFolder, "round-1", "fail-reason.md"));
            runner.Write(request, "summary.md", "# Summary\n\nREADY\n");
            runner.Write(request, "delivery.json", """{"commitMessage":"fix: x","changeTitle":"Fix x","changeDescription":"It fixes x."}""");

            return Task.FromResult(FakeRunner.Ok());
        });

        JobRecord job = await Drive(NewStation(rounds: 1));

        Assert.Equal(Station.You, job.Station);
        Assert.Contains("round-1/review-code.md", seenBySummaryWriter);
    }

    /// <summary>A null text is a failed run.</summary>
    [Theory]
    [InlineData("no verdict line\n")]
    [InlineData("Looks fine.\nVERDICT: PASS\n")]
    [InlineData(null)]
    public async Task RunAsync_ReviewerProblemTwice_ReturnsToBuildWithTheReason(string? text)
    {
        for (int run = 0; run < 2; run++)
        {
            _runner.Next(CodeReviewer, text is null ? Returns(Failed()) : WritesInRound("review-code.md", text));
        }

        JobRecord job = await Drive(NewStation());

        Assert.Equal(2, job.Round);
        Assert.Equal([SpecWriter, Builder, Verifier, CodeReviewer, CodeReviewer, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
        string reason = _runner.Calls.Where(call => call.Role == Builder).Last().JobAtStart.Reason!;
        Assert.Contains("The reviewer-code failed twice.", reason);
        Assert.Contains(text is null ? "it crashed" : "round-1/review-code.md", reason);
    }

    /// <summary>The code reviewer fails or writes no verdict, and the security reviewer passes. Only the code reviewer runs again, and it never sees its first file.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_ReviewerProblemOnce_RunsOnlyThatReviewerAgainAndKeepsTheRound(bool failedRun)
    {
        _runner.Next(SpecWriter, Writes("spec.md", SecuritySpec));
        _runner.Next(CodeReviewer, (runner, request) =>
        {
            runner.WriteInRound(request, "review-code.md", failedRun ? "VERDICT: PASS\n" : "no verdict line\n");

            return Task.FromResult(failedRun ? Failed() : FakeRunner.Ok());
        });
        bool firstFileLeft = true;
        _runner.Next(CodeReviewer, (runner, request) =>
        {
            firstFileLeft = File.Exists(RoundFile(1, "review-code.md"));
            runner.WriteInRound(request, "review-code.md", "VERDICT: PASS\n");

            return Task.FromResult(FakeRunner.Ok());
        });

        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(1, job.Round);
        Assert.Null(job.Reason);
        Assert.Equal([CodeReviewer, SecurityReviewer], _runner.Roles.Skip(3).Take(2).Order(StringComparer.Ordinal));
        Assert.Equal([CodeReviewer, SummaryWriter], _runner.Roles.Skip(5));
        Assert.Equal(2, ReadRunLog().Count(entry => entry.Agent == CodeReviewer));
        Assert.False(firstFileLeft);
    }

    [Fact]
    public async Task RunAsync_BothReviewersFailOnce_RunBothAgainAtTheSameTime()
    {
        _runner.Next(SpecWriter, Writes("spec.md", SecuritySpec));
        _runner.Next(CodeReviewer, Returns(Failed()));
        _runner.Next(SecurityReviewer, Returns(Failed()));
        TaskCompletionSource codeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource securityStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.Next(CodeReviewer, async (runner, request) =>
        {
            codeStarted.SetResult();
            await securityStarted.Task.WaitAsync(Bound);
            runner.WriteInRound(request, "review-code.md", "VERDICT: PASS\n");

            return FakeRunner.Ok();
        });
        _runner.Next(SecurityReviewer, async (runner, request) =>
        {
            securityStarted.SetResult();
            await codeStarted.Task.WaitAsync(Bound);
            runner.WriteInRound(request, "review-security.md", "VERDICT: PASS\n");

            return FakeRunner.Ok();
        });

        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(1, job.Round);
        Assert.Equal([CodeReviewer, CodeReviewer, SecurityReviewer, SecurityReviewer], _runner.Roles.Skip(3).Take(4).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task RunAsync_OneReviewerAsksForChangesAndTheOtherFails_RunsNoReviewerAgain()
    {
        _runner.Next(SpecWriter, Writes("spec.md", SecuritySpec));
        _runner.Next(CodeReviewer, WritesInRound("review-code.md", "VERDICT: CHANGES\n\nfix it\n"));
        _runner.Next(SecurityReviewer, Returns(Failed()));

        JobRecord job = await Drive(NewStation());

        Assert.Equal(2, job.Round);
        Assert.Equal([CodeReviewer, SecurityReviewer], _runner.Roles.Skip(3).Take(2).Order(StringComparer.Ordinal));
        Assert.Equal(Builder, _runner.Roles[5]);
        string reason = _runner.Calls.Where(call => call.Role == Builder).Last().JobAtStart.Reason!;
        Assert.Contains("it crashed", reason);
        Assert.DoesNotContain("twice", reason);
    }

    [Theory]
    [InlineData(Verifier, Station.Verify)]
    [InlineData(CodeReviewer, Station.Review)]
    public async Task RunAsync_SecondRunHitsALimit_PausesWithNoRoundThenTryAgainContinues(string role, Station station)
    {
        _runner.Next(role, Returns(Failed()));
        _runner.Next(role, Returns(Paused(RunOutcome.SessionLimit)));
        StationRunner runner = NewStation();

        JobRecord parked = await Drive(runner);

        Assert.Equal(station, parked.Station);
        Assert.Equal(ParkReason.UsageLimit, parked.ParkedFor);
        Assert.Equal(1, parked.Round);
        Assert.Equal(2, _runner.Roles.Count(called => called == role));

        runner.TryAgain(JobId);
        JobRecord job = await Drive(runner);

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(1, job.Round);
    }

    [Fact]
    public async Task RunAsync_SecuritySurface_RunsBothReviewersAtTheSameTime()
    {
        _runner.Next(SpecWriter, Writes("spec.md", SecuritySpec));
        TaskCompletionSource codeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource securityStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.Next(CodeReviewer, async (runner, request) =>
        {
            codeStarted.SetResult();
            await securityStarted.Task.WaitAsync(Bound);
            runner.WriteInRound(request, "review-code.md", "VERDICT: PASS\n");

            return FakeRunner.Ok();
        });
        _runner.Next(SecurityReviewer, async (runner, request) =>
        {
            securityStarted.SetResult();
            await codeStarted.Task.WaitAsync(Bound);
            runner.WriteInRound(request, "review-security.md", "VERDICT: PASS\n");

            return FakeRunner.Ok();
        });

        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        IReadOnlyList<string> roles = _runner.Roles;
        Assert.Equal([SpecWriter, Builder, Verifier], roles.Take(3));
        Assert.Equal([CodeReviewer, SecurityReviewer], roles.Skip(3).Take(2).Order(StringComparer.Ordinal));
        Assert.Equal([SummaryWriter], roles.Skip(5));
    }

    [Fact]
    public async Task RunAsync_OneReviewerStillRunning_TheEngineWaitsForIt()
    {
        _runner.Next(SpecWriter, Writes("spec.md", SecuritySpec));
        TaskCompletionSource securityStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.Next(CodeReviewer, WritesInRound("review-code.md", "VERDICT: CHANGES\n\nfix it\n"));
        _runner.Next(SecurityReviewer, async (runner, request) =>
        {
            securityStarted.SetResult();
            await release.Task.WaitAsync(Bound);
            runner.WriteInRound(request, "review-security.md", "VERDICT: PASS\n");

            return FakeRunner.Ok();
        });

        Task<JobRecord> running = Drive(NewStation());
        await securityStarted.Task.WaitAsync(Bound);
        await Task.Delay(200);

        Assert.False(running.IsCompleted);
        Assert.Equal(Station.Review, Saved.Station);
        Assert.Equal(1, Saved.Round);

        release.SetResult();
        JobRecord job = await running;

        Assert.Equal(2, job.Round);
    }

    [Fact]
    public async Task RunAsync_ReviewerAtALimit_PausesEvenWithAChangesVerdict()
    {
        _runner.Next(SpecWriter, Writes("spec.md", SecuritySpec));
        _runner.Next(CodeReviewer, WritesInRound("review-code.md", "VERDICT: CHANGES\n"));
        _runner.Next(SecurityReviewer, Returns(Paused(RunOutcome.SessionLimit)));

        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.Review, job.Station);
        Assert.Equal(ParkReason.UsageLimit, job.ParkedFor);
        Assert.Equal(1, job.Round);
    }

    [Fact]
    public async Task RunAsync_RatedRisk_RoutesModelsAndSurvivesARestart()
    {
        _runner.Next(SpecWriter, Writes("spec.md", SecuritySpec));
        _checksResults.Enqueue(Script(2));

        await Drive(NewStation());

        Assert.Equal(JobRisk.High, Saved.Risk);

        StationRunner restarted = NewStation();
        restarted.TryAgain(JobId);
        await Drive(restarted);

        Assert.Equal("sonnet", _runner.Calls.Single(call => call.Role == SpecWriter).Request.Model);
        Assert.All(_runner.Calls.Where(call => call.Role != SpecWriter), call => Assert.Equal("opus", call.Request.Model));
        Assert.Contains(SecurityReviewer, _runner.Roles);
    }

    [Fact]
    public async Task RunAsync_SonnetBuilderFailingTwoRounds_RunsTheThirdOnOpus()
    {
        _checksResults.Enqueue(Script(1));
        _checksResults.Enqueue(Script(1));

        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(["sonnet", "sonnet", "opus"], _runner.Calls.Where(call => call.Role == Builder).Select(call => call.Request.Model));
    }

    [Fact]
    public async Task RunAsync_SpecQuestion_ParksAndHisAnswerResumesIt()
    {
        _runner.Next(SpecWriter, Writes("spec.md", "# Title\n\n## Questions\n1. Which page?\n\nQUESTION\n"));
        StationRunner station = NewStation();

        JobRecord parked = await Drive(station);

        Assert.Equal(Station.Spec, parked.Station);
        Assert.Equal(ParkReason.Question, parked.ParkedFor);
        Assert.Equal(0, parked.Round);
        Assert.Equal("1. Which page?", parked.Reason);
        Assert.Equal([SpecWriter], _runner.Roles);

        station.Answer(JobId, "The first page.");
        JobRecord job = await Drive(station);

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(1, job.Round);
        Assert.Equal([SpecWriter, SpecWriter, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
        string questions = File.ReadAllText(Path.Combine(JobFolder, StationRunner.QuestionsFileName));
        Assert.Contains("1. Which page?", questions);
        Assert.Contains("The first page.", questions);
        Assert.DoesNotContain("QUESTION\n", questions);
    }

    [Fact]
    public async Task RunAsync_Blocked_ParksAndHisAnswerResumesIt()
    {
        _runner.Next(Builder, Writes("build.md", "# Build\n\n## Blocked\nThe spec needs a new package.\n\n## Command\n\nBLOCKED\n"));
        StationRunner station = NewStation();

        JobRecord parked = await Drive(station);

        Assert.Equal(Station.Build, parked.Station);
        Assert.Equal(ParkReason.Question, parked.ParkedFor);
        Assert.Equal(1, parked.Round);
        Assert.Equal("The spec needs a new package.", parked.Reason);

        station.Answer(JobId, "Use the existing helper.");
        JobRecord job = await Drive(station);

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(1, job.Round);
        Assert.Contains("Use the existing helper.", File.ReadAllText(Path.Combine(JobFolder, StationRunner.QuestionsFileName)));
    }

    [Fact]
    public async Task RunAsync_Environment_PausesWithNoQuestionThenTryAgainContinues()
    {
        _runner.Next(Builder, Writes("build.md", "# Build\n\n## Environment\nThe repo beside the worktree is missing.\n\n## Command\n\nENVIRONMENT\n"));
        StationRunner station = NewStation();

        JobRecord parked = await Drive(station);

        Assert.Equal(Station.Build, parked.Station);
        Assert.Equal(ParkReason.Environment, parked.ParkedFor);
        Assert.Equal(1, parked.Round);
        Assert.Equal("The repo beside the worktree is missing.", parked.Reason);
        Assert.False(File.Exists(Path.Combine(JobFolder, StationRunner.QuestionsFileName)));

        station.TryAgain(JobId);
        JobRecord job = await Drive(station);

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(1, job.Round);
    }

    [Fact]
    public async Task RunAsync_Command_ParksWithTheExactCommandAndHisResultResumesIt()
    {
        const string command = "ssh host.test uptime -p";
        _runner.Next(Builder, Writes("build.md", $"# Build\n\n## Command\nI need the uptime.\n\nCOMMAND: {command}\n", FakeRunner.Ok(new DeniedCall("Bash", command))));
        StationRunner station = NewStation();

        JobRecord parked = await Drive(station);

        Assert.Equal(Station.Build, parked.Station);
        Assert.Equal(ParkReason.Command, parked.ParkedFor);
        Assert.Equal(1, parked.Round);
        Assert.Equal(command, parked.Reason);
        Assert.Equal([command], parked.DeniedCommands);

        station.Answer(JobId, "up 3 days");
        JobRecord job = await Drive(station);

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(1, job.Round);
        string questions = File.ReadAllText(Path.Combine(JobFolder, StationRunner.QuestionsFileName));
        Assert.Contains($"`{command}`", questions);
        Assert.Contains("I need the uptime.", questions);
        Assert.Contains("up 3 days", questions);
    }

    [Fact]
    public async Task Answer_JobThatWaitsForNoAnswer_IsRefusedAndWritesNothing()
    {
        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        Assert.Throws<IllegalJobMoveException>(() => NewStation().Answer(JobId, "an answer"));
        Assert.False(File.Exists(Path.Combine(JobFolder, StationRunner.QuestionsFileName)));
    }

    public static TheoryData<string, RunOutcome> PauseCases()
    {
        TheoryData<string, RunOutcome> cases = [];
        foreach (string role in new[] { SpecWriter, Builder, Verifier, CodeReviewer, SummaryWriter })
        {
            cases.Add(role, RunOutcome.LoginFailure);
        }

        cases.Add(Builder, RunOutcome.SessionLimit);
        cases.Add(Builder, RunOutcome.WeeklyLimit);
        cases.Add(Builder, RunOutcome.UsageLimit);

        return cases;
    }

    [Theory]
    [MemberData(nameof(PauseCases))]
    public async Task RunAsync_UsageLimitOrLoginFailure_PausesWithNoRoundThenTryAgainContinues(string role, RunOutcome outcome)
    {
        _runner.Next(role, Returns(Paused(outcome)));
        StationRunner station = NewStation();

        JobRecord parked = await Drive(station);

        Assert.Equal(ParkReason.UsageLimit, parked.ParkedFor);
        Assert.Equal(role == SpecWriter ? 0 : 1, parked.Round);
        Assert.Contains("limit text", parked.Reason);
        Assert.Contains(outcome == RunOutcome.LoginFailure ? "login" : "limit", parked.Reason);
        Assert.Equal(_runner.Calls[^1].JobAtStart.Station, parked.Station);
        Assert.Equal(outcome, ReadRunLog()[^1].Outcome);
        Assert.Equal(outcome == RunOutcome.LoginFailure, parked.IsLoginFailure);

        await Drive(station);
        Assert.Equal(ParkReason.UsageLimit, Saved.ParkedFor);

        station.TryAgain(JobId);
        JobRecord job = await Drive(station);

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(1, job.Round);
        Assert.False(job.IsLoginFailure);
    }

    [Fact]
    public async Task RunAsync_ReaderHoldsTheRunLogWhenARunEnds_KeepsTheRecord()
    {
        string runLog = Path.Combine(JobFolder, StationRunner.RunsFileName);
        File.WriteAllText(runLog, string.Empty);
        _runner.Next(SpecWriter, (runner, request) =>
        {
            runner.Write(request, "spec.md", ReadySpec);
            HoldForAMoment(runLog);

            return Task.FromResult(FakeRunner.Ok());
        });

        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(SpecWriter, ReadRunLog()[0].Agent);
    }

    [Fact]
    public async Task RunAsync_ReaderHoldsTheQuestionsWhenAJobParks_KeepsTheQuestion()
    {
        string questions = Path.Combine(JobFolder, StationRunner.QuestionsFileName);
        File.WriteAllText(questions, string.Empty);
        _runner.Next(SpecWriter, (runner, request) =>
        {
            runner.Write(request, "spec.md", "# Title\n\n## Questions\nWhich name?\n\nQUESTION\n");
            HoldForAMoment(questions);

            return Task.FromResult(FakeRunner.Ok());
        });

        JobRecord job = await Drive(NewStation());

        Assert.Equal(ParkReason.Question, job.ParkedFor);
        Assert.Contains("Which name?", File.ReadAllText(questions));
    }

    /// <summary>Opens the file as the board does, and closes it a moment later, within the store's tries.</summary>
    private static void HoldForAMoment(string path)
    {
        FileStream reader = JobStore.OpenForRead(path);
        _ = Task.Delay(TimeSpan.FromMilliseconds(150)).ContinueWith(_ => reader.Dispose(), TaskScheduler.Default);
    }

    [Fact]
    public async Task RunAsync_LastRoundFails_RunsTheSummaryAndGoesToYouWithTheReason()
    {
        _checksResults.Enqueue(Script(1));
        _checksResults.Enqueue(Script(1));
        _checksResults.Enqueue(Script(1));

        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        Assert.Null(job.ParkedFor);
        Assert.Equal(3, job.Round);
        Assert.Contains("round-3/gate.md", job.Reason);
        Assert.Equal([SpecWriter, Builder, Builder, Builder, SummaryWriter], _runner.Roles);
        Assert.Equal(Station.Verify, _runner.Calls[^1].JobAtStart.Station);
        Assert.True(File.Exists(Path.Combine(JobFolder, StationRunner.DeliveryFileName)));
    }

    [Fact]
    public async Task RunAsync_LastRoundFailsAndTheSummaryFails_GoesToYouWithBothReasons()
    {
        _checksResults.Enqueue(Script(1));
        _runner.Next(SummaryWriter, Returns(Failed("no summary")));

        JobRecord job = await Drive(NewStation(rounds: 1));

        Assert.Equal(Station.You, job.Station);
        Assert.Contains("round-1/gate.md", job.Reason);
        Assert.Contains("no summary", job.Reason);
        Assert.Single(_runner.Roles, SummaryWriter);
    }

    [Fact]
    public async Task RunAsync_LastRoundFailsAndTheSummaryHitsALimit_PausesThenFinishesTheStation()
    {
        _checksResults.Enqueue(Script(1));
        _runner.Next(SummaryWriter, Returns(Paused(RunOutcome.WeeklyLimit)));
        StationRunner station = NewStation(rounds: 1);

        JobRecord parked = await Drive(station);

        Assert.Equal(Station.Verify, parked.Station);
        Assert.Equal(ParkReason.UsageLimit, parked.ParkedFor);

        station.TryAgain(JobId);
        JobRecord job = await Drive(station);

        Assert.Equal(Station.You, job.Station);
    }

    [Fact]
    public async Task RunAsync_FeedbackFileExists_BuilderRequestNamesItAndNoOtherRoleDoes()
    {
        string feedbackFile = Path.Combine(JobFolder, DeliveryService.FeedbackFileName);
        File.WriteAllText(feedbackFile, "secret feedback text");

        await Drive(NewStation());

        FakeRunner.Call[] builderCalls = [.. _runner.Calls.Where(call => call.Role == Builder)];
        Assert.NotEmpty(builderCalls);
        Assert.All(builderCalls, call =>
        {
            Assert.Contains(feedbackFile, call.Request.TaskNote);
            Assert.Contains("## Answers", call.Request.TaskNote);
            Assert.DoesNotContain("secret feedback text", call.Request.TaskNote);
        });
        Assert.All(_runner.Calls.Where(call => call.Role != Builder), call => Assert.Null(call.Request.TaskNote));
    }

    [Fact]
    public async Task RunAsync_NoFeedbackFile_BuilderRequestHasNoNote()
    {
        await Drive(NewStation());

        Assert.All(_runner.Calls, call => Assert.Null(call.Request.TaskNote));
    }

    [Fact]
    public async Task RunAsync_BuilderRunFails_UsesARound()
    {
        _runner.Next(Builder, Returns(Failed()));

        JobRecord job = await Drive(NewStation());

        Assert.Equal(2, job.Round);
        Assert.Contains("it crashed", _runner.Calls.Where(call => call.Role == Builder).Last().JobAtStart.Reason);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RunAsync_SummaryWriterGivesNoUsableFiles_RunsItAgainAndKeepsTheRound(bool failedRun, bool badDelivery)
    {
        if (failedRun)
        {
            _runner.Next(SummaryWriter, Returns(Failed("summary crashed")));
        }

        if (badDelivery)
        {
            _runner.Next(SummaryWriter, (runner, request) =>
            {
                runner.Write(request, StationRunner.SummaryFileName, "# Summary\n\nREADY\n");
                runner.Write(request, StationRunner.DeliveryFileName, """{"commitMessage":"fix: x"}""");

                return Task.FromResult(FakeRunner.Ok());
            });
        }

        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(1, job.Round);
        Assert.Null(job.Reason);
        Assert.Equal([SpecWriter, Builder, Verifier, CodeReviewer, SummaryWriter, SummaryWriter], _runner.Roles);
    }

    /// <summary>An earlier delivery left a complete file. A run that leaves it as it was, or writes it without a field, fails, and the reason tells the two apart.</summary>
    [Theory]
    [InlineData(false, "did not write delivery.json again")]
    [InlineData(true, "delivery.json that lacks one of")]
    public async Task RunAsync_SummaryWriterFailsTwice_GoesToYouWithTheReasonAndKeepsTheRound(bool writesDelivery, string expected)
    {
        File.WriteAllText(Path.Combine(JobFolder, StationRunner.DeliveryFileName), """{"commitMessage":"fix: x","changeTitle":"Fix x","changeDescription":"It fixes x."}""");
        for (int run = 0; run < 2; run++)
        {
            _runner.Next(SummaryWriter, (runner, request) =>
            {
                runner.Write(request, StationRunner.SummaryFileName, "# Summary\n\nREADY\n");
                if (writesDelivery)
                {
                    runner.Write(request, StationRunner.DeliveryFileName, """{"commitMessage":"fix: x"}""");
                }

                return Task.FromResult(FakeRunner.Ok());
            });
        }

        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(1, job.Round);
        Assert.Contains("The review passed", job.Reason);
        Assert.Contains(expected, job.Reason);
        Assert.Equal(2, _runner.Roles.Count(role => role == SummaryWriter));
    }

    [Fact]
    public async Task RunAsync_SpecWriterFails_UsesARoundAndRunsAgain()
    {
        _runner.Next(SpecWriter, Returns(Failed()));

        JobRecord job = await Drive(NewStation());

        Assert.Equal([SpecWriter, SpecWriter, Builder, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
        Assert.Equal(2, job.Round);
        Assert.Equal(1, job.SpecRounds);
    }

    [Fact]
    public async Task RunAsync_SpecWriterFailsToTheLimit_ParksForHisAnswerWithTheReason()
    {
        _runner.Next(SpecWriter, Writes("spec.md", "no result word\n"));
        _runner.Next(SpecWriter, Returns(Failed()));
        _runner.Next(SpecWriter, Returns(Failed("third crash")));
        StationRunner station = NewStation();

        JobRecord parked = await Drive(station);

        Assert.Equal(Station.Spec, parked.Station);
        Assert.Equal(ParkReason.Question, parked.ParkedFor);
        Assert.Contains("third crash", parked.Reason);
        Assert.Contains("third crash", File.ReadAllText(Path.Combine(JobFolder, StationRunner.QuestionsFileName)));

        station.Answer(JobId, "Try again.");
        JobRecord job = await Drive(station);

        Assert.Equal(Station.You, job.Station);
    }

    [Fact]
    public async Task RunAsync_DeniedCommands_GoToTheRunLogAndTheJobOnce()
    {
        _runner.Next(SpecWriter, Writes("spec.md", ReadySpec, FakeRunner.Ok(new DeniedCall("Bash", "ssh -V"), new DeniedCall("PowerShell", "ssh -V"))));
        _runner.Next(Builder, Writes("build.md", "READY\n", FakeRunner.Ok(new DeniedCall("Bash", "psql -l"))));
        _runner.Next(Verifier, (runner, _) => Task.FromResult(Paused(RunOutcome.SessionLimit) with { DeniedCalls = [new DeniedCall("Bash", "aws s3 ls")] }));
        StationRunner station = NewStation();

        JobRecord parked = await Drive(station);

        Assert.Equal(["ssh -V", "psql -l", "aws s3 ls"], parked.DeniedCommands);
        List<RunLogEntry> log = ReadRunLog();
        Assert.Equal(2, log[0].DeniedCalls.Count);
        Assert.Equal(new DeniedCall("Bash", "psql -l"), Assert.Single(log[1].DeniedCalls));
        Assert.Equal(new DeniedCall("Bash", "aws s3 ls"), Assert.Single(log[2].DeniedCalls));
        Assert.Equal("limit text", log[2].Message);
        Assert.Null(log[0].Message);

        station.TryAgain(JobId);
        JobRecord job = await Drive(station);

        Assert.Equal(["ssh -V", "psql -l", "aws s3 ls"], job.DeniedCommands);
    }

    [Fact]
    public async Task RunAsync_ParallelReviewers_EachKeepTheirDeniedCommandsAndOneLogLine()
    {
        _runner.Next(SpecWriter, Writes("spec.md", SecuritySpec));
        _runner.Next(CodeReviewer, (runner, request) =>
        {
            runner.WriteInRound(request, "review-code.md", "VERDICT: PASS\n");

            return Task.FromResult(FakeRunner.Ok(new DeniedCall("Bash", "code command")));
        });
        _runner.Next(SecurityReviewer, (runner, request) =>
        {
            runner.WriteInRound(request, "review-security.md", "VERDICT: PASS\n");

            return Task.FromResult(FakeRunner.Ok(new DeniedCall("Bash", "security command")));
        });

        JobRecord job = await Drive(NewStation());

        Assert.Contains("code command", job.DeniedCommands);
        Assert.Contains("security command", job.DeniedCommands);
        List<RunLogEntry> log = ReadRunLog();
        Assert.Single(log, entry => entry.Agent == CodeReviewer);
        Assert.Single(log, entry => entry.Agent == SecurityReviewer);
    }

    [Fact]
    public async Task RunAsync_EachRun_LogsAgentModelSessionDurationTokensAndCost()
    {
        RunResult result = new()
        {
            Outcome = RunOutcome.Succeeded,
            ExitCode = 0,
            Message = "READY",
            SessionId = "session-1",
            DurationMilliseconds = 1234,
            InputTokens = 10,
            OutputTokens = 20,
            CacheReadTokens = 30,
            CacheCreationTokens = 40,
            EstimatedCostUsd = 0.05m,
        };
        _runner.Next(SpecWriter, Writes("spec.md", ReadySpec, result));

        await Drive(NewStation());

        List<RunLogEntry> log = ReadRunLog();
        Assert.Equal(_runner.Roles, log.Select(entry => entry.Agent));
        RunLogEntry first = log[0];
        Assert.Equal((SpecWriter, "sonnet", Station.Spec, 0, RunOutcome.Succeeded), (first.Agent, first.Model, first.Station, first.Round, first.Outcome));
        Assert.Equal(("session-1", 1234L, 10L, 20L, 30L, 40L, 0.05m), (first.SessionId, first.DurationMilliseconds, first.InputTokens, first.OutputTokens, first.CacheReadTokens, first.CacheCreationTokens, first.EstimatedCostUsd));
        Assert.Contains("\"sessionId\":\"session-1\"", File.ReadAllLines(Path.Combine(JobFolder, StationRunner.RunsFileName))[0]);
    }

    [Fact]
    public async Task RunAsync_CancelledDuringARun_StaysAtTheStationAndARestartContinuesThere()
    {
        using CancellationTokenSource stop = new();
        _runner.Next(Verifier, async (_, _) =>
        {
            stop.Cancel();
            await Task.Delay(Timeout.Infinite, stop.Token);

            return FakeRunner.Ok();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NewStation().RunAsync(JobId, stop.Token).WaitAsync(Bound));

        Assert.Equal(Station.Verify, Saved.Station);
        Assert.Null(Saved.ParkedFor);
        Assert.Equal(1, Saved.Round);

        JobRecord job = await Drive(NewStation());

        Assert.Equal(Station.You, job.Station);
        Assert.Equal([SpecWriter, Builder, Verifier, Verifier, CodeReviewer, SummaryWriter], _runner.Roles);
    }

    [Theory]
    [InlineData(Station.You, null, false)]
    [InlineData(Station.Deliver, null, false)]
    [InlineData(Station.Merged, null, false)]
    [InlineData(Station.Build, ParkReason.Question, false)]
    [InlineData(Station.Queue, ParkReason.Blocker, false)]
    [InlineData(Station.You, null, true)]
    public async Task RunAsync_JobThatMayNotRun_ReturnsAsItIs(Station station, ParkReason? parkedFor, bool isRejected)
    {
        _store.Save(Saved with { Station = station, ParkedFor = parkedFor, IsRejected = isRejected });

        JobRecord job = await Drive(NewStation());

        Assert.Equal((station, parkedFor), (job.Station, job.ParkedFor));
        Assert.Empty(_runner.Calls);
        Assert.Empty(_prepareCalls);
    }

    [Fact]
    public async Task RunAsync_UnknownJob_Throws()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => NewStation().RunAsync("no-such-job").WaitAsync(Bound));
    }

    [Fact]
    public void Constructor_MissingCommonPrompt_NamesTheRole()
    {
        File.Delete(Path.Combine(_commonAgents, Verifier + ".md"));

        ClientConfigException refused = Assert.Throws<ClientConfigException>(() => NewStation());

        Assert.Contains(Verifier, refused.Message);
    }

    [Fact]
    public async Task RunAsync_RealClientScripts_ReadWorktreeAndGateFromTheTextFileClient()
    {
        ClientConfig config = ClientConfig.Load(FindTextFileClient());
        ClientScripts scripts = new(config);
        StationRunner station = new(config, _store, new JobStateMachine(config.Rounds), _runner, scripts.PrepareAsync, scripts.ChecksAsync, _commonAgents);
        _runner.Next(Builder, (runner, request) =>
        {
            File.AppendAllText(Path.Combine(request.WorktreeFolder, "tests", "check.sh"), "# changed\n");
            runner.Write(request, "build.md", "READY\n");

            return Task.FromResult(FakeRunner.Ok());
        });
        _runner.Next(Builder, (runner, request) =>
        {
            File.WriteAllText(Path.Combine(request.WorktreeFolder, "tests", "check.sh"), File.ReadAllText(Path.Combine(JobFolder, "repo", "tests", "check.sh")));
            runner.Write(request, "build.md", "READY\n");

            return Task.FromResult(FakeRunner.Ok());
        });

        JobRecord job = await Drive(station);

        Assert.Equal(Path.Combine(JobFolder, "worktree"), job.WorktreeFolder);
        Assert.Equal("main", job.TargetBranch);
        Assert.Equal(Station.You, job.Station);
        Assert.Equal(2, job.Round);
        Assert.Contains("tests/check.sh", File.ReadAllText(RoundFile(1, StationRunner.GateFileName)));
        Assert.StartsWith("# Gate: passed", File.ReadAllText(RoundFile(2, StationRunner.GateFileName)));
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

    /// <summary>Stands in for Claude. It writes each role's output file like the agent would, reading the round from <c>job.json</c>, unless a test scripted the next run of that role.</summary>
    private sealed class FakeRunner(JobStore store) : IAgentRunner
    {
        public delegate Task<RunResult> Step(FakeRunner runner, AgentRunRequest request);

        public sealed record Call(string Role, AgentRunRequest Request, JobRecord JobAtStart);

        private readonly Lock _lock = new();
        private readonly List<Call> _calls = [];
        private readonly Dictionary<string, Queue<Step>> _steps = [];
        private long _clock = DateTime.UtcNow.Ticks;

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

        public static RunResult Ok(params DeniedCall[] denied)
        {
            return new RunResult { Outcome = RunOutcome.Succeeded, ExitCode = 0, Message = "READY", DeniedCalls = denied };
        }

        public void Next(string role, Step step)
        {
            if (!_steps.TryGetValue(role, out Queue<Step>? queue))
            {
                queue = new Queue<Step>();
                _steps[role] = queue;
            }

            queue.Enqueue(step);
        }

        public async Task<RunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            string role = request.CommonPrompt["prompt of ".Length..];
            Step? step;
            lock (_lock)
            {
                _calls.Add(new Call(role, request, store.Load(JobId)!));
                step = _steps.TryGetValue(role, out Queue<Step>? queue) && queue.TryDequeue(out Step? next) ? next : null;
            }

            if (step is not null)
            {
                return await step(this, request);
            }

            WriteDefaultOutput(role, request);

            return Ok();
        }

        private void WriteDefaultOutput(string role, AgentRunRequest request)
        {
            switch (role)
            {
                case SpecWriter:
                    Write(request, "spec.md", ReadySpec);
                    break;
                case Builder:
                    Write(request, "build.md", "# Build\n\nREADY\n");
                    break;
                case Verifier:
                    WriteInRound(request, "verify.md", "# Verify\n\npassed\n");
                    break;
                case CodeReviewer:
                    WriteInRound(request, "review-code.md", "VERDICT: PASS\n");
                    break;
                case SecurityReviewer:
                    WriteInRound(request, "review-security.md", "VERDICT: PASS\n");
                    break;
                case SummaryWriter:
                    Write(request, "summary.md", "# Summary\n\nREADY\n");
                    Write(request, "delivery.json", """{"commitMessage":"fix: x","changeTitle":"Fix x","changeDescription":"It fixes x."}""");
                    break;
                default:
                    throw new InvalidOperationException($"No default output for {role}.");
            }
        }

        public void WriteInRound(AgentRunRequest request, string fileName, string text)
        {
            Write(request, Path.Combine(StationRunner.RoundFolderName(store.Load(JobId)!.Round), fileName), text);
        }

        /// <summary>Writes a file with a time later than any earlier write, because two quick writes can share one clock tick.</summary>
        public void Write(AgentRunRequest request, string relativePath, string text)
        {
            string path = Path.Combine(request.JobFolder, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            File.SetLastWriteTimeUtc(path, new DateTime(Interlocked.Add(ref _clock, TimeSpan.TicksPerSecond), DateTimeKind.Utc));
        }
    }
}
