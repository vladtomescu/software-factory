using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Factory.Engine.Board;
using Factory.Engine.Clients;
using Factory.Engine.Jobs;
using Factory.Engine.Orchestration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Factory.Engine.Tests;

/// <summary>Runs the whole engine program in memory on a scratch copy of the fixture client, so the tests write job folders nowhere else. The factory's loop runs too, and it starts the stub in place of the claude executable, so no test reaches a real run.</summary>
public sealed class BoardWebFactory : WebApplicationFactory<Program>
{
    private const string TicketsScript = """
        #Requires -Version 7
        param([string]$Url)
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        if ($Url -eq 'https://tracker.test/refused') { [Console]::Error.WriteLine('ticket refused'); exit 1 }
        if ($Url) { @{ id = $Url.Split('/')[-1]; url = $Url; title = 'One ticket'; text = 'Body'; startMode = 'manual'; blockersDone = $true } | ConvertTo-Json -Compress; exit 0 }
        ConvertTo-Json -Compress -InputObject @(@{ id = '2'; url = 'https://tracker.test/2'; title = 'Second'; text = 'Body'; startMode = 'manual'; blockersDone = $true })
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-board-" + Guid.NewGuid().ToString("N"));
    private readonly bool _startPanels;

    private FactoryHost? _engine;
    private PanelService? _panels;

    public BoardWebFactory()
        : this(startPanels: false)
    {
    }

    /// <param name="startPanels">True leaves out <c>--no-panel-start</c>, so the program starts the panels itself.</param>
    internal BoardWebFactory(bool startPanels)
    {
        _startPanels = startPanels;
        ClientFolder = Path.Combine(_root, "client");
        CopyFolder(Path.Combine(AppContext.BaseDirectory, "Fixtures", "client"), ClientFolder);
        File.WriteAllText(Path.Combine(ClientFolder, "scripts", "tickets.ps1"), TicketsScript);
    }

    public string ClientFolder { get; }

    public FactoryHost Host => Services.GetRequiredService<FactoryHost>();

    protected override IHost CreateHost(IHostBuilder builder)
    {
        Dictionary<string, string?> settings = new() { ["client"] = ClientFolder, ["claude"] = TestProcesses.StubPath };
        if (!_startPanels)
        {
            settings["no-panel-start"] = "true";
        }

        builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(settings));

        IHost host = base.CreateHost(builder);

        // The program starts the loop on its own thread once the host runs. A stop before that start would miss the loop.
        _engine = host.Services.GetRequiredService<FactoryHost>();
        _panels = host.Services.GetRequiredService<PanelService>();
        Assert.True(SpinWait.SpinUntil(() => _engine.ExecuteTask is not null, TestProcesses.Bound), "The program never started the loop.");

        return host;
    }

    /// <summary>The loop's scripts run in the client folder, and Windows refuses to delete a folder that a process runs in. So the loop ends first, and that kills its scripts.</summary>
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(_root))
        {
            using CancellationTokenSource bound = new(TestProcesses.Bound);
            _engine?.StopAsync(bound.Token).GetAwaiter().GetResult();
            _panels?.DisposeAsync().AsTask().GetAwaiter().GetResult();

            foreach (string file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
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
}

[Trait("Category", "Slow")]
public sealed class ProgramPanelStartTests
{
    [Fact]
    public void Program_NoSwitch_StartsThePanelThatHasNoFileForToday()
    {
        using BoardWebFactory factory = new(startPanels: true);
        PanelService panels = factory.Services.GetRequiredService<PanelService>();
        PanelConfig panel = factory.Services.GetRequiredService<ClientConfig>().Panels[0];

        bool ran = SpinWait.SpinUntil(() => panels.GetStatus(panel).LastRun is not null, TestProcesses.Bound);

        Assert.True(ran, "The program never started the panel run.");
        Assert.True(File.Exists(Path.Combine(factory.ClientFolder, PanelService.RunFolderName, panel.Name, PanelService.LastRunFileName)));
    }

    [Fact]
    public async Task Program_SwitchSet_StartsNoPanelRun()
    {
        using BoardWebFactory factory = new(startPanels: false);
        PanelService panels = factory.Services.GetRequiredService<PanelService>();
        PanelConfig panel = factory.Services.GetRequiredService<ClientConfig>().Panels[0];

        // The factory returns once the loop runs, and the program's next step is the panel start.
        await Task.Delay(TimeSpan.FromSeconds(2));

        Assert.False(panels.GetStatus(panel).IsRunning);
        Assert.Null(panels.GetStatus(panel).LastRun);
    }
}

public sealed class EngineArgumentsTests
{
    [Theory]
    [InlineData("--no-panel-start", "--client", "folder", "--claude", "stub")]
    [InlineData("--client", "folder", "--no-panel-start", "--claude", "stub")]
    [InlineData("--client", "folder", "--claude", "stub", "--no-panel-start")]
    [InlineData("--no-panel-start=true", "--client", "folder", "--claude", "stub")]
    public void Parse_SwitchAnywhere_SetsItAndLeavesTheOtherSettingsWhole(params string[] args)
    {
        EngineArguments parsed = EngineArguments.Parse(args);

        Assert.True(parsed.NoPanelStart);
        Assert.Equal(["--client", "folder", "--claude", "stub"], parsed.Settings);
        IConfiguration settings = new ConfigurationBuilder().AddCommandLine(parsed.Settings).Build();
        Assert.Equal("folder", settings["client"]);
        Assert.Equal("stub", settings["claude"]);
    }

    [Theory]
    [InlineData("--client", "folder")]
    [InlineData("--client", "folder", "--no-panel-start=false")]
    public void Parse_NoSwitchOrFalse_LeavesItOff(params string[] args)
    {
        Assert.False(EngineArguments.Parse(args).NoPanelStart);
    }
}

[Trait("Category", "Slow")]
public sealed class BoardApiTests : IClassFixture<BoardWebFactory>
{
    private const string DeliveryText = """{"commitMessage":"fix: change it","changeTitle":"Change it","changeDescription":"It changes it."}""";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private static readonly byte[] PngFile = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02];

    private readonly BoardWebFactory _factory;
    private readonly HttpClient _client;

    public BoardApiTests(BoardWebFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _client.Timeout = Bound;
    }

    [Fact]
    public async Task GetState_JobExists_ListsCardWithTitleFromTicketFile()
    {
        AddJob("state-1", Station.Build);

        JsonElement state = await GetJsonAsync("/api/state");

        JsonElement card = state.GetProperty("jobs").EnumerateArray().Single(job => job.GetProperty("id").GetString() == "state-1");
        Assert.Equal("Title state-1", card.GetProperty("title").GetString());
        Assert.Equal("Build", card.GetProperty("station").GetString());
        Assert.Equal("ticket", state.GetProperty("displayNames").GetProperty("ticket").GetString());
        Assert.Equal("brief", state.GetProperty("panels")[0].GetProperty("name").GetString());
        Assert.False(state.GetProperty("panels")[0].TryGetProperty("collectScript", out _));
        Assert.Equal("sandbox", state.GetProperty("jobActions")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task GetState_OneJobFileDamaged_ListsTheOtherJobsAndNamesTheDamagedOne()
    {
        AddJob("damaged-good", Station.Build);
        string damagedFolder = _factory.Host.Store.GetJobFolder("damaged-bad");
        Directory.CreateDirectory(damagedFolder);
        File.WriteAllText(Path.Combine(damagedFolder, JobStore.JobFileName), """{"Station":"Build"}""");
        try
        {
            HttpResponseMessage response = await _client.GetAsync("/api/state");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using JsonDocument state = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Contains(state.RootElement.GetProperty("jobs").EnumerateArray(), job => job.GetProperty("id").GetString() == "damaged-good");
            Assert.DoesNotContain(state.RootElement.GetProperty("jobs").EnumerateArray(), job => job.GetProperty("id").GetString() == "damaged-bad");
            JsonElement unreadable = Assert.Single(state.RootElement.GetProperty("unreadableJobs").EnumerateArray(), job => job.GetProperty("id").GetString() == "damaged-bad");
            Assert.Contains("is not a readable job", unreadable.GetProperty("problem").GetString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(damagedFolder, recursive: true);
        }
    }

    [Fact]
    public async Task GetJob_FolderHoldsInternalFiles_ListsOnlyShowableFiles()
    {
        string folder = AddJob("files-1", Station.You);
        File.WriteAllText(Path.Combine(folder, "summary.md"), "summary");
        File.WriteAllText(Path.Combine(folder, "system-prompt-abc.md"), "prompt");
        File.WriteAllText(Path.Combine(folder, "job.json.tmp"), "{}");
        Directory.CreateDirectory(Path.Combine(folder, "round-1"));
        File.WriteAllText(Path.Combine(folder, "round-1", "verify.md"), "verify");
        Directory.CreateDirectory(Path.Combine(folder, "worktree"));
        File.WriteAllText(Path.Combine(folder, "worktree", "code.txt"), "code");

        JsonElement detail = await GetJsonAsync("/api/jobs/files-1");

        string[] names = [.. detail.GetProperty("files").EnumerateArray().Select(file => file.GetProperty("name").GetString()!)];
        Assert.Contains("summary.md", names);
        Assert.Contains("round-1/verify.md", names);
        Assert.Contains("ticket.md", names);
        Assert.DoesNotContain(names, name => name.StartsWith("system-prompt-", StringComparison.Ordinal) || name.Contains("job.json") || name.StartsWith("worktree", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetJob_UnknownOrMalformedId_ReturnsNotFound()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/jobs/nope")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/jobs/..%2Fclient")).StatusCode);
    }

    [Fact]
    public async Task GetFile_ShowableFile_ReturnsItsText()
    {
        string folder = AddJob("file-1", Station.You);
        Directory.CreateDirectory(Path.Combine(folder, "round-1"));
        File.WriteAllText(Path.Combine(folder, "round-1", "verify.md"), "verify text");

        HttpResponseMessage response = await _client.GetAsync("/api/jobs/file-1/files/round-1/verify.md");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("verify text", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("..%2Fother-job%2Fticket.md")]
    [InlineData("round-1%2F..%2F..%2Fother-job%2Fticket.md")]
    [InlineData("..%5Cother-job%5Cticket.md")]
    [InlineData("C%3A%5CWindows%5Cwin.ini")]
    [InlineData("%2Fetc%2Fpasswd")]
    public async Task GetFile_PathLeavesJobFolder_ReturnsBadRequest(string name)
    {
        AddJob("path-1", Station.You);
        AddJob("other-job", Station.You);

        HttpResponseMessage response = await _client.GetAsync($"/api/jobs/path-1/files/{name}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task GetFile_HiddenOrUnlistedFile_ReturnsNotFound()
    {
        string folder = AddJob("hidden-1", Station.You);
        File.WriteAllText(Path.Combine(folder, "system-prompt-abc.md"), "prompt");
        Directory.CreateDirectory(Path.Combine(folder, "worktree"));
        File.WriteAllText(Path.Combine(folder, "worktree", "code.txt"), "code");

        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/jobs/hidden-1/files/system-prompt-abc.md")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/jobs/hidden-1/files/job.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/jobs/hidden-1/files/worktree/code.txt")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/jobs/hidden-1/files/missing.md")).StatusCode);
    }

    [Fact]
    public async Task StartTicket_NewTicket_CreatesJobOnce()
    {
        HttpResponseMessage first = await PostJsonAsync("/api/tickets/start", new { url = "https://tracker.test/seven" });
        HttpResponseMessage second = await PostJsonAsync("/api/tickets/start", new { url = "https://tracker.test/seven" });

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("seven", (await ReadJsonAsync(first)).GetProperty("ticketId").GetString());
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains("already has job", (await ReadJsonAsync(second)).GetProperty("error").GetString());
        Assert.Single(_factory.Host.Store.LoadAll(), job => job.TicketId == "seven");
    }

    [Fact]
    public async Task StartTicket_ScriptRefusesOrNoAddress_ReturnsBadRequest()
    {
        HttpResponseMessage refused = await PostJsonAsync("/api/tickets/start", new { url = "https://tracker.test/refused" });
        HttpResponseMessage blank = await PostJsonAsync("/api/tickets/start", new { url = " " });

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("ticket refused", (await ReadJsonAsync(refused)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
    }

    [Fact]
    public async Task StartJob_ManualTicketWaits_StartsItById()
    {
        Assert.True(await _factory.Host.Queue.PollAsync().WaitAsync(Bound));
        Assert.Contains(_factory.Host.Queue.PendingManual, ticket => ticket.Id == "2");

        HttpResponseMessage response = await _client.PostAsync("/api/jobs/2/start", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("2", (await ReadJsonAsync(response)).GetProperty("ticketId").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/api/jobs/2/start", null)).StatusCode);
    }

    [Fact]
    public async Task Post_JobAtYouWithDeliveryText_MovesToDeliver()
    {
        string folder = AddJob("approve-1", Station.You);
        File.WriteAllText(Path.Combine(folder, "delivery.json"), DeliveryText);

        HttpResponseMessage response = await _client.PostAsync("/api/jobs/approve-1/post", null);

        JsonElement card = await ReadJsonAsync(response);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Deliver", card.GetProperty("station").GetString());
        Assert.True(card.GetProperty("isDeliveryPending").GetBoolean());
    }

    [Fact]
    public async Task Post_RefusedByTheEngine_ReturnsConflictWithMessage()
    {
        AddJob("approve-2", Station.You);
        AddJob("approve-3", Station.Build);

        HttpResponseMessage noDelivery = await _client.PostAsync("/api/jobs/approve-2/post", null);
        HttpResponseMessage wrongStation = await _client.PostAsync("/api/jobs/approve-3/post", null);

        Assert.Equal(HttpStatusCode.Conflict, noDelivery.StatusCode);
        Assert.Contains("delivery.json", (await ReadJsonAsync(noDelivery)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Conflict, wrongStation.StatusCode);
        Assert.Contains("post", (await ReadJsonAsync(wrongStation)).GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/api/jobs/nope/post", null)).StatusCode);
    }

    [Fact]
    public async Task RunNext_JobPastQueue_ReturnsConflictAndUnknownJobReturnsNotFound()
    {
        AddJob("run-next-1", Station.Build);

        HttpResponseMessage wrongStation = await _client.PostAsync("/api/jobs/run-next-1/run-next", null);

        Assert.Equal(HttpStatusCode.Conflict, wrongStation.StatusCode);
        Assert.Contains("RunNext", (await ReadJsonAsync(wrongStation)).GetProperty("error").GetString());
        Assert.Null(_factory.Host.Store.Load("run-next-1")!.RunNextAt);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/api/jobs/nope/run-next", null)).StatusCode);
    }

    [Fact]
    public async Task KeepLocalThenBackToReview_JobAtYou_RefusesFeedbackUntilBackToReview()
    {
        AddJob("hold-1", Station.You);

        HttpResponseMessage kept = await _client.PostAsync("/api/jobs/hold-1/keep-local", null);
        HttpResponseMessage feedback = await PostJsonAsync("/api/jobs/hold-1/feedback", new { text = "change it" });
        HttpResponseMessage back = await _client.PostAsync("/api/jobs/hold-1/back-to-review", null);

        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
        Assert.True((await ReadJsonAsync(kept)).GetProperty("isKeptLocal").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, feedback.StatusCode);
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        Assert.False((await ReadJsonAsync(back)).GetProperty("isKeptLocal").GetBoolean());
        Assert.Equal(Station.You, _factory.Host.Store.Load("hold-1")!.Station);
    }

    [Fact]
    public async Task Post_JobKeptLocal_MovesToDeliverInOneClick()
    {
        string folder = AddJob("kept-1", Station.You, job => job with { IsKeptLocal = true });
        File.WriteAllText(Path.Combine(folder, "delivery.json"), DeliveryText);

        HttpResponseMessage response = await _client.PostAsync("/api/jobs/kept-1/post", null);

        JsonElement card = await ReadJsonAsync(response);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Deliver", card.GetProperty("station").GetString());
        Assert.True(card.GetProperty("isDeliveryPending").GetBoolean());
        Assert.False(card.GetProperty("isKeptLocal").GetBoolean());
    }

    [Fact]
    public async Task GetState_JobWithSpecAndRuns_ShowsItsFactsAndTodaysCost()
    {
        string folder = AddJob("facts-1", Station.You);
        File.WriteAllText(Path.Combine(folder, "spec.md"), "RISK: low\nSIZE: M\nHOURS: 2\n");
        string now = DateTimeOffset.Now.ToString("O");
        File.WriteAllText(Path.Combine(folder, "runs.jsonl"), $$"""
            {"at":"{{now}}","agent":"builder","durationMilliseconds":1800000,"estimatedCostUsd":1.5}
            {"at":"2020-01-01T10:00:00+00:00","agent":"verifier","durationMilliseconds":1800000,"estimatedCostUsd":0.25}

            """);

        JsonElement state = await ReadJsonAsync(await _client.GetAsync("/api/state"));

        JsonElement card = state.GetProperty("jobs").EnumerateArray().Single(job => job.GetProperty("id").GetString() == "facts-1");
        Assert.Equal("low", card.GetProperty("risk").GetString());
        Assert.Equal("M", card.GetProperty("size").GetString());
        Assert.Equal(2, card.GetProperty("estimatedHours").GetDouble());
        Assert.Equal(1.0, card.GetProperty("actualHours").GetDouble(), precision: 6);
        Assert.Equal(1.75m, card.GetProperty("costUsd").GetDecimal());
        Assert.Equal(2, card.GetProperty("runCount").GetInt32());
        Assert.Equal(1.5m, state.GetProperty("costTodayUsd").GetDecimal());
    }

    [Fact]
    public async Task GetState_JobWithRounds_ShowsEachPassWithItsStepChips()
    {
        string folder = AddJob("rounds-1", Station.You, job => job with { Round = 1 });
        Directory.CreateDirectory(Path.Combine(folder, "feedback-1", "round-1"));
        File.WriteAllText(Path.Combine(folder, "feedback-1", "round-1", "gate.md"), "# Gate: failed\n");
        Directory.CreateDirectory(Path.Combine(folder, "round-1"));
        File.WriteAllText(Path.Combine(folder, "round-1", "gate.md"), "# Gate: passed\n");
        File.WriteAllText(Path.Combine(folder, "round-1", "verify.md"), "runtime-unverified\n");
        File.WriteAllText(Path.Combine(folder, "round-1", "review-code.md"), "VERDICT: PASS\n");

        JsonElement state = await ReadJsonAsync(await _client.GetAsync("/api/state"));

        JsonElement card = state.GetProperty("jobs").EnumerateArray().Single(job => job.GetProperty("id").GetString() == "rounds-1");
        JsonElement[] passes = [.. card.GetProperty("passes").EnumerateArray()];
        Assert.Equal(2, passes.Length);
        JsonElement firstGate = passes[0].GetProperty("rounds")[0].GetProperty("steps")[0];
        Assert.Equal("Failed", firstGate.GetProperty("state").GetString());
        Assert.Equal("gate failed", firstGate.GetProperty("reason").GetString());
        JsonElement verify = passes[1].GetProperty("rounds")[0].GetProperty("steps")[1];
        Assert.Equal("verify", verify.GetProperty("name").GetString());
        Assert.Equal("Partly", verify.GetProperty("state").GetString());
        Assert.Equal("round-1/verify.md", verify.GetProperty("file").GetString());
    }

    [Fact]
    public async Task GetState_JobFileWrittenWithOnHold_ShowsAsKeptLocal()
    {
        string folder = AddJob("legacy-1", Station.You);
        string path = Path.Combine(folder, "job.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"IsKeptLocal\": false", "\"IsOnHold\": true", StringComparison.Ordinal));
        Assert.Contains("\"IsOnHold\": true", File.ReadAllText(path), StringComparison.Ordinal);

        JsonElement state = await ReadJsonAsync(await _client.GetAsync("/api/state"));

        JsonElement card = state.GetProperty("jobs").EnumerateArray().Single(job => job.GetProperty("id").GetString() == "legacy-1");
        Assert.True(card.GetProperty("isKeptLocal").GetBoolean());
        Assert.False(card.GetProperty("waitsOnReader").GetBoolean());
    }

    [Fact]
    public async Task KeepLocalAndBackToReview_WrongStateOrUnknownJob_AreRefused()
    {
        AddJob("hold-2", Station.Build);
        AddJob("hold-3", Station.You);

        HttpResponseMessage holdAtBuild = await _client.PostAsync("/api/jobs/hold-2/keep-local", null);
        HttpResponseMessage resumeNotHeld = await _client.PostAsync("/api/jobs/hold-3/back-to-review", null);

        Assert.Equal(HttpStatusCode.Conflict, holdAtBuild.StatusCode);
        Assert.Contains("KeepLocal", (await ReadJsonAsync(holdAtBuild)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Conflict, resumeNotHeld.StatusCode);
        Assert.False(_factory.Host.Store.Load("hold-2")!.IsKeptLocal);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/api/jobs/nope/keep-local", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/api/jobs/nope/back-to-review", null)).StatusCode);
    }

    [Fact]
    public async Task AllowProtected_WrongStateNoWorktreeOrUnknownJob_AreRefused()
    {
        AddJob("allow-1", Station.Build, job => job with { WorktreeFolder = Path.GetTempPath(), TargetBranch = "main" });
        AddJob("allow-2", Station.You);

        HttpResponseMessage atBuild = await _client.PostAsync("/api/jobs/allow-1/allow-protected", null);
        HttpResponseMessage noWorktree = await _client.PostAsync("/api/jobs/allow-2/allow-protected", null);

        Assert.Equal(HttpStatusCode.Conflict, atBuild.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, noWorktree.StatusCode);
        Assert.Contains("worktree", (await ReadJsonAsync(noWorktree)).GetProperty("error").GetString());
        Assert.Empty(_factory.Host.Store.Load("allow-2")!.AllowedProtectedPaths);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/api/jobs/nope/allow-protected", null)).StatusCode);
    }

    [Fact]
    public async Task GetJob_JobWithAllowedPathsAndNoWorktree_ShowsTheAllowanceAndNoProtectedChanges()
    {
        AddJob("allow-3", Station.You, job => job with { AllowedProtectedPaths = ["Directory.Packages.props"] });

        JsonElement detail = await GetJsonAsync("/api/jobs/allow-3");

        Assert.Empty(detail.GetProperty("protectedChanges").EnumerateArray());
        Assert.Equal("Directory.Packages.props", detail.GetProperty("job").GetProperty("allowedProtectedPaths")[0].GetString());
    }

    [Fact]
    public async Task GetState_HeldAndParkedJobs_CountOnlyWhatNeedsTheReader()
    {
        AddJob("wait-1", Station.You);
        AddJob("wait-2", Station.You, job => job with { IsKeptLocal = true });
        AddJob("wait-3", Station.Build, job => job with { ParkedFor = ParkReason.Question, Reason = "Which one?" });
        AddJob("wait-4", Station.Queue, job => job with { ParkedFor = ParkReason.Blocker, Reason = "Waits." });

        JsonElement[] jobs = [.. (await GetJsonAsync("/api/state")).GetProperty("jobs").EnumerateArray()];
        bool Waits(string id) => jobs.Single(job => job.GetProperty("id").GetString() == id).GetProperty("waitsOnReader").GetBoolean();

        Assert.True(Waits("wait-1"));
        Assert.False(Waits("wait-2"));
        Assert.True(Waits("wait-3"));
        Assert.False(Waits("wait-4"));
    }

    [Fact]
    public async Task GetFile_ImageFile_ServesTheBytesWithItsImageType()
    {
        string folder = AddJob("image-file-1", Station.You);
        Directory.CreateDirectory(Path.Combine(folder, "round-1"));
        File.WriteAllBytes(Path.Combine(folder, "round-1", "screen.png"), PngFile);

        HttpResponseMessage response = await _client.GetAsync("/api/jobs/image-file-1/files/round-1/screen.png");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(PngFile, await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Feedback_JobAtYou_ReturnsToBuildAndKeepsText()
    {
        string folder = AddJob("feedback-1", Station.You);

        HttpResponseMessage blank = await PostJsonAsync("/api/jobs/feedback-1/feedback", new { text = "" });
        HttpResponseMessage response = await PostJsonAsync("/api/jobs/feedback-1/feedback", new { text = "Use a shorter name." });

        Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
        Assert.Equal("Build", (await ReadJsonAsync(response)).GetProperty("station").GetString());
        Assert.Contains("Use a shorter name.", File.ReadAllText(Path.Combine(folder, "feedback.md")));
    }

    [Fact]
    public async Task Feedback_JobAtDeliverWithNoDeliveryToRun_ReturnsToBuildAndKeepsTheChange()
    {
        const string changeUrl = "https://host.test/change/7";
        string folder = AddJob("feedback-deliver-1", Station.Deliver, job => job with { ChangeUrl = changeUrl });

        HttpResponseMessage response = await PostJsonAsync("/api/jobs/feedback-deliver-1/feedback", new { text = "The button is too small." });

        JsonElement card = await ReadJsonAsync(response);
        Assert.Equal("Build", card.GetProperty("station").GetString());
        Assert.Equal(changeUrl, card.GetProperty("changeUrl").GetString());
        Assert.Contains("The button is too small.", File.ReadAllText(Path.Combine(folder, "feedback.md")));
    }

    [Fact]
    public async Task PauseThenResume_Queue_ShowsInTheStateAndSurvivesInTheJobsFolder()
    {
        try
        {
            HttpResponseMessage paused = await _client.PostAsync("/api/queue/pause", null);

            Assert.Equal(HttpStatusCode.OK, paused.StatusCode);
            Assert.True((await GetJsonAsync("/api/state")).GetProperty("isQueuePaused").GetBoolean());
            Assert.True(new JobStore(Path.Combine(_factory.ClientFolder, FactoryHost.JobsFolderName)).IsQueuePaused);
        }
        finally
        {
            await _client.PostAsync("/api/queue/resume", null);
        }

        Assert.False((await GetJsonAsync("/api/state")).GetProperty("isQueuePaused").GetBoolean());
    }

    [Fact]
    public async Task Feedback_ImageWithoutText_ReturnsToBuildAndServesTheImage()
    {
        string folder = AddJob("feedback-image-1", Station.You);

        HttpResponseMessage response = await PostJsonAsync("/api/jobs/feedback-image-1/feedback", new { text = "", images = new[] { Convert.ToBase64String(PngFile) } });

        Assert.Equal("Build", (await ReadJsonAsync(response)).GetProperty("station").GetString());
        string stored = Assert.Single(Directory.GetFiles(Path.Combine(folder, DeliveryService.FeedbackImagesFolderName)));
        Assert.Equal(PngFile, File.ReadAllBytes(stored));
        Assert.Contains($"- {Path.GetFullPath(stored)}\n", File.ReadAllText(Path.Combine(folder, "feedback.md")));

        string listed = $"{DeliveryService.FeedbackImagesFolderName}/{Path.GetFileName(stored)}";
        JsonElement detail = await GetJsonAsync("/api/jobs/feedback-image-1");
        Assert.Contains(detail.GetProperty("files").EnumerateArray(), file => file.GetProperty("name").GetString() == listed);
        HttpResponseMessage image = await _client.GetAsync($"/api/jobs/feedback-image-1/files/{listed}");
        Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
        Assert.Equal(PngFile, await image.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Feedback_RefusedImages_AnswerWithAClearMessageAndLeaveTheJobAtYou()
    {
        string folder = AddJob("feedback-image-2", Station.You);
        string gif = Convert.ToBase64String("GIF89a"u8.ToArray());
        string png = Convert.ToBase64String(PngFile);

        HttpResponseMessage noImageNoText = await PostJsonAsync("/api/jobs/feedback-image-2/feedback", new { text = " ", images = Array.Empty<string>() });
        HttpResponseMessage notBase64 = await PostJsonAsync("/api/jobs/feedback-image-2/feedback", new { text = "text", images = new[] { "not base64!" } });
        HttpResponseMessage wrongType = await PostJsonAsync("/api/jobs/feedback-image-2/feedback", new { text = "text", images = new[] { png, gif } });
        HttpResponseMessage tooMany = await PostJsonAsync("/api/jobs/feedback-image-2/feedback", new { text = "text", images = Enumerable.Repeat(png, 11).ToArray() });

        Assert.Equal(HttpStatusCode.BadRequest, noImageNoText.StatusCode);
        Assert.Contains("text or an image", (await ReadJsonAsync(noImageNoText)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, notBase64.StatusCode);
        Assert.Contains("Image 1 is not valid base64", (await ReadJsonAsync(notBase64)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Conflict, wrongType.StatusCode);
        Assert.Contains("Image 2 is no PNG or JPEG file", (await ReadJsonAsync(wrongType)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Conflict, tooMany.StatusCode);
        Assert.Contains("at most 10 images", (await ReadJsonAsync(tooMany)).GetProperty("error").GetString());
        Assert.False(Directory.Exists(Path.Combine(folder, DeliveryService.FeedbackImagesFolderName)));
        Assert.False(File.Exists(Path.Combine(folder, "feedback.md")));
        Assert.Equal(Station.You, _factory.Host.Store.Load("feedback-image-2")!.Station);
    }

    [Fact]
    public async Task Answer_JobParkedForQuestion_ReleasesIt()
    {
        string folder = AddJob("answer-1", Station.Spec, job => job with { ParkedFor = ParkReason.Question, Reason = "Which name?" });

        HttpResponseMessage blank = await PostJsonAsync("/api/jobs/answer-1/answer", new { text = " " });
        HttpResponseMessage response = await PostJsonAsync("/api/jobs/answer-1/answer", new { text = "The short one." });

        JsonElement card = await ReadJsonAsync(response);
        Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
        Assert.Equal(JsonValueKind.Null, card.GetProperty("parkedFor").ValueKind);
        Assert.Contains("The short one.", File.ReadAllText(Path.Combine(folder, "questions.md")));
        Assert.Equal(HttpStatusCode.Conflict, (await PostJsonAsync("/api/jobs/answer-1/answer", new { text = "again" })).StatusCode);
    }

    [Fact]
    public async Task Resync_ChangeOpenAtDeliver_MarksDeliveryPending()
    {
        AddJob("resync-1", Station.Deliver, job => job with { ChangeUrl = "https://code.test/change/1" });
        AddJob("resync-2", Station.You);

        HttpResponseMessage response = await _client.PostAsync("/api/jobs/resync-1/resync", null);
        HttpResponseMessage refused = await _client.PostAsync("/api/jobs/resync-2/resync", null);

        Assert.True((await ReadJsonAsync(response)).GetProperty("isDeliveryPending").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
    }

    [Fact]
    public async Task TakeBranchHead_ChangeOpenAtDeliver_ReturnsTheJobToYou()
    {
        string worktree = Path.Combine(_factory.ClientFolder, "take-1-worktree");
        TestGit.Init(worktree);
        AddJob("take-1", Station.Deliver, job => job with { WorktreeFolder = worktree, ChangeUrl = "https://code.test/change/t1", ChangeNextStep = "merge t1" });
        AddJob("take-2", Station.You, job => job with { ChangeUrl = "https://code.test/change/t2" });

        HttpResponseMessage response = await _client.PostAsync("/api/jobs/take-1/take-branch-head", null);
        HttpResponseMessage refused = await _client.PostAsync("/api/jobs/take-2/take-branch-head", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonElement card = await ReadJsonAsync(response);
        Assert.Equal("You", card.GetProperty("station").GetString());
        Assert.False(card.GetProperty("branchMoved").GetBoolean());
        Assert.Contains("outside the factory", card.GetProperty("reason").GetString());
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(Station.You, _factory.Host.Store.Load("take-2")!.Station);
    }

    [Fact]
    public async Task RejectAndRetry_JobAtYou_RejectsThenRestartsFromQueue()
    {
        AddJob("reject-1", Station.You);

        HttpResponseMessage rejected = await _client.PostAsync("/api/jobs/reject-1/reject", null);
        HttpResponseMessage retried = await _client.PostAsync("/api/jobs/reject-1/retry", null);

        Assert.True((await ReadJsonAsync(rejected)).GetProperty("isRejected").GetBoolean());
        JsonElement card = await ReadJsonAsync(retried);
        Assert.False(card.GetProperty("isRejected").GetBoolean());
        Assert.Equal("Queue", card.GetProperty("station").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsync("/api/jobs/reject-1/retry", null)).StatusCode);
    }

    [Fact]
    public async Task Reject_ChangeStillOpen_ReturnsConflictAndKeepsJob()
    {
        AddJob("reject-2", Station.You, job => job with { ChangeUrl = "https://code.test/change/2" });

        HttpResponseMessage response = await _client.PostAsync("/api/jobs/reject-2/reject", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("still open", (await ReadJsonAsync(response)).GetProperty("error").GetString());
        Assert.False(_factory.Host.Store.Load("reject-2")!.IsRejected);
    }

    [Fact]
    public async Task GetState_TicketIdsWithProjects_GiveEachCardItsProjectAndNumber()
    {
        AddJob("tag-1", Station.Build, job => job with { TicketId = "team/web-app#3" });
        AddJob("tag-2", Station.Build, job => job with { TicketId = "team/other-repo#8" });
        AddJob("tag-3", Station.Build, job => job with { TicketId = "plain-9" });

        JsonElement[] jobs = [.. (await GetJsonAsync("/api/state")).GetProperty("jobs").EnumerateArray()];

        JsonElement named = jobs.Single(job => job.GetProperty("id").GetString() == "tag-1");
        Assert.Equal("Web app", named.GetProperty("project").GetString());
        Assert.Equal("3", named.GetProperty("number").GetString());
        JsonElement fallback = jobs.Single(job => job.GetProperty("id").GetString() == "tag-2");
        Assert.Equal("other-repo", fallback.GetProperty("project").GetString());
        Assert.Equal("8", fallback.GetProperty("number").GetString());
        JsonElement plain = jobs.Single(job => job.GetProperty("id").GetString() == "tag-3");
        Assert.Equal(JsonValueKind.Null, plain.GetProperty("project").ValueKind);
        Assert.Equal("plain-9", plain.GetProperty("number").GetString());
    }

    [Fact]
    public async Task GetJob_TicketIdWithProject_GivesTheCardItsProjectAndNumber()
    {
        AddJob("tag-4", Station.You, job => job with { TicketId = "team/web-app#4" });

        JsonElement card = (await GetJsonAsync("/api/jobs/tag-4")).GetProperty("job");

        Assert.Equal("Web app", card.GetProperty("project").GetString());
        Assert.Equal("4", card.GetProperty("number").GetString());
    }

    [Fact]
    public async Task GetState_ClientNamesBoardAndMergeScript_ShowsTheTitleAndOffersMerge()
    {
        JsonElement state = await GetJsonAsync("/api/state");

        Assert.Equal("Test board", state.GetProperty("boardTitle").GetString());
        Assert.True(state.GetProperty("canMerge").GetBoolean());
    }

    [Fact]
    public async Task GetState_MergedJob_IsWrappingUpUntilItsCleanupMarkerExists()
    {
        string pending = AddJob("wrap-1", Station.Merged, job => job with { ChangeUrl = "https://code.test/change/w1" });
        File.WriteAllText(Path.Combine(pending, "exit.txt"), "2");
        string done = AddJob("wrap-2", Station.Merged, job => job with { ChangeUrl = "https://code.test/change/w2" });
        File.WriteAllText(Path.Combine(done, DeliveryService.CleanupFileName), "done");
        AddJob("wrap-3", Station.Build);

        JsonElement[] jobs = [.. (await GetJsonAsync("/api/state")).GetProperty("jobs").EnumerateArray()];

        Assert.True(jobs.Single(job => job.GetProperty("id").GetString() == "wrap-1").GetProperty("isWrappingUp").GetBoolean());
        Assert.False(jobs.Single(job => job.GetProperty("id").GetString() == "wrap-2").GetProperty("isWrappingUp").GetBoolean());
        Assert.False(jobs.Single(job => job.GetProperty("id").GetString() == "wrap-3").GetProperty("isWrappingUp").GetBoolean());
    }

    [Fact]
    public async Task GetState_ReleasedJob_LeavesTheBoardAndKeepsItsOwnPage()
    {
        string folder = AddJob("rel-1", Station.Merged, job => job with { ChangeUrl = "https://code.test/change/r1", IsReleased = true });
        File.WriteAllText(Path.Combine(folder, DeliveryService.CleanupFileName), "done");

        JsonElement[] jobs = [.. (await GetJsonAsync("/api/state")).GetProperty("jobs").EnumerateArray()];
        HttpResponseMessage page = await _client.GetAsync("/api/jobs/rel-1");

        Assert.DoesNotContain(jobs, job => job.GetProperty("id").GetString() == "rel-1");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public async Task Loop_MergedJobWithItsWrapUpDone_StaysUntilTheReleaseScriptSaysReleased()
    {
        string folder = AddJob("rel-2", Station.Merged, job => job with { ChangeUrl = "https://code.test/change/r2" });
        File.WriteAllText(Path.Combine(folder, "released.txt"), "yes");
        File.WriteAllText(Path.Combine(folder, DeliveryService.CleanupFileName), "done");
        AddJob("rel-3", Station.Merged, job => job with { ChangeUrl = "https://code.test/change/r3" });
        File.WriteAllText(Path.Combine(_factory.Host.Store.GetJobFolder("rel-3"), DeliveryService.CleanupFileName), "done");

        bool released = SpinWait.SpinUntil(() => _factory.Host.Store.Load("rel-2")!.IsReleased, TestProcesses.Bound);
        JsonElement[] jobs = [.. (await GetJsonAsync("/api/state")).GetProperty("jobs").EnumerateArray()];

        Assert.True(released, "The loop never released the job.");
        Assert.DoesNotContain(jobs, job => job.GetProperty("id").GetString() == "rel-2");
        JsonElement waiting = jobs.Single(job => job.GetProperty("id").GetString() == "rel-3");
        Assert.Equal("Merged", waiting.GetProperty("station").GetString());
        Assert.False(waiting.GetProperty("isReleased").GetBoolean());
    }

    [Fact]
    public async Task Merge_JobWaitsForMerge_RunsTheMergeScriptAndMarksTheMergeSent()
    {
        string folder = AddJob("merge-1", Station.Deliver, job => job with { ChangeUrl = "https://code.test/change/m1", ChangeNextStep = "merge m1" });

        HttpResponseMessage response = await _client.PostAsync("/api/jobs/merge-1/merge", null);
        HttpResponseMessage second = await _client.PostAsync("/api/jobs/merge-1/merge", null);
        JsonElement card = (await GetJsonAsync("/api/state")).GetProperty("jobs").EnumerateArray().Single(job => job.GetProperty("id").GetString() == "merge-1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Deliver", (await ReadJsonAsync(response)).GetProperty("station").GetString());
        Assert.True(File.Exists(Path.Combine(folder, "merged.txt")));
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains("The merge already went through", (await ReadJsonAsync(second)).GetProperty("error").GetString());
        Assert.Equal(JsonValueKind.String, card.GetProperty("mergeSentAt").ValueKind);
        Assert.False(card.GetProperty("waitsOnReader").GetBoolean());
    }

    [Fact]
    public async Task Merge_ScriptRefuses_ReturnsConflictWithItsReason()
    {
        string folder = AddJob("merge-2", Station.Deliver, job => job with { ChangeUrl = "https://code.test/change/m2", ChangeNextStep = "merge m2" });
        File.WriteAllText(Path.Combine(folder, "merge-refusal.txt"), "SHA does not match HEAD of source branch");

        HttpResponseMessage response = await _client.PostAsync("/api/jobs/merge-2/merge", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        string error = (await ReadJsonAsync(response)).GetProperty("error").GetString()!;
        Assert.Contains("The merge did not happen", error);
        Assert.Contains("SHA does not match HEAD of source branch", error);
        Assert.False(File.Exists(Path.Combine(folder, "merged.txt")));
    }

    [Fact]
    public async Task Merge_JobDoesNotWaitForMerge_ReturnsConflictAndRunsNothing()
    {
        string atYou = AddJob("merge-3", Station.You, job => job with { ChangeUrl = "https://code.test/change/m3", ChangeNextStep = "merge m3" });
        string noNextStep = AddJob("merge-4", Station.Deliver, job => job with { ChangeUrl = "https://code.test/change/m4" });

        HttpResponseMessage first = await _client.PostAsync("/api/jobs/merge-3/merge", null);
        HttpResponseMessage second = await _client.PostAsync("/api/jobs/merge-4/merge", null);

        Assert.Equal(HttpStatusCode.Conflict, first.StatusCode);
        Assert.Contains("does not wait for a merge", (await ReadJsonAsync(first)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.False(File.Exists(Path.Combine(atYou, "merged.txt")));
        Assert.False(File.Exists(Path.Combine(noNextStep, "merged.txt")));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/api/jobs/merge-unknown/merge", null)).StatusCode);
    }

    [Fact]
    public async Task Merge_ForeignOrigin_ReturnsForbiddenAndRunsNothing()
    {
        string folder = AddJob("merge-5", Station.Deliver, job => job with { ChangeUrl = "https://code.test/change/m5", ChangeNextStep = "merge m5" });

        HttpResponseMessage foreign = await SendAsync(HttpMethod.Post, "/api/jobs/merge-5/merge", ("Origin", "http://evil.test"));
        HttpResponseMessage crossSite = await SendAsync(HttpMethod.Post, "/api/jobs/merge-5/merge", ("Sec-Fetch-Site", "cross-site"));

        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, crossSite.StatusCode);
        Assert.False(File.Exists(Path.Combine(folder, "merged.txt")));
    }

    [Fact]
    public async Task Board_ServedPages_UseTheTitleTheMergeRouteAndTheWorkingLabel()
    {
        string index = await _client.GetStringAsync("/");
        string jobScript = await _client.GetStringAsync("/job.js");

        Assert.Contains("state.boardTitle", index);
        Assert.Contains(".working-label", index);
        Assert.Contains("prefers-reduced-motion", index);
        Assert.Contains("'/merge'", jobScript);
        Assert.Contains("'/take-branch-head'", jobScript);
        Assert.Contains("job.branchMoved", index);
        Assert.Contains("window.confirm(", jobScript);
        Assert.Contains("working-label", jobScript);
    }

    [Fact]
    public async Task JobAction_ConfiguredName_RunsClientScriptForTheJob()
    {
        string folder = AddJob("action-1", Station.You);

        HttpResponseMessage started = await _client.PostAsync("/api/jobs/action-1/action/sandbox", null);
        JsonElement running = (await GetJsonAsync("/api/jobs/action-1")).GetProperty("actions")[0];
        HttpResponseMessage stopped = await _client.PostAsync("/api/jobs/action-1/action/sandbox/stop", null);
        JsonElement offered = (await GetJsonAsync("/api/jobs/action-1")).GetProperty("actions")[0];

        Assert.True(running.GetProperty("isRunning").GetBoolean());
        Assert.Equal("start", running.GetProperty("output").GetProperty("action").GetString());
        Assert.False(offered.GetProperty("isRunning").GetBoolean());
        Assert.Equal("Open sandbox", offered.GetProperty("label").GetString());

        JsonElement startBody = await ReadJsonAsync(started);
        Assert.Equal("Success", startBody.GetProperty("outcome").GetString());
        Assert.Equal("start", startBody.GetProperty("output").GetProperty("action").GetString());
        Assert.Equal(Path.GetFullPath(folder), Path.GetFullPath(startBody.GetProperty("output").GetProperty("jobFolder").GetString()!));
        Assert.Equal("stop", (await ReadJsonAsync(stopped)).GetProperty("output").GetProperty("action").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/api/jobs/action-1/action/unknown", null)).StatusCode);
    }

    [Fact]
    public async Task JobAction_ParkedJob_StartsAndShowsAsRunning()
    {
        string folder = AddJob("action-parked", Station.Deliver, job => job with { ParkedFor = ParkReason.Environment, WorktreeFolder = "worktree" });

        JsonElement offered = (await GetJsonAsync("/api/jobs/action-parked")).GetProperty("actions")[0];
        HttpResponseMessage started = await _client.PostAsync("/api/jobs/action-parked/action/sandbox", null);
        JsonElement running = (await GetJsonAsync("/api/jobs/action-parked")).GetProperty("actions")[0];
        HttpResponseMessage stopped = await _client.PostAsync("/api/jobs/action-parked/action/sandbox/stop", null);

        Assert.False(offered.GetProperty("isRunning").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        Assert.True(running.GetProperty("isRunning").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
        Assert.False(File.Exists(Path.Combine(folder, "action-sandbox.json")));
    }

    [Fact]
    public async Task TryAgain_JobParkedForItsEnvironment_UnparksIt()
    {
        AddJob("try-again-1", Station.Deliver, job => job with { ParkedFor = ParkReason.Environment, Reason = "Docker is not running." });

        HttpResponseMessage response = await _client.PostAsync("/api/jobs/try-again-1/try-again", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonElement card = await ReadJsonAsync(response);
        Assert.Equal(JsonValueKind.Null, card.GetProperty("parkedFor").ValueKind);
        Assert.Equal("Deliver", card.GetProperty("station").GetString());
    }

    [Fact]
    public async Task TryAgain_JobNotPausedOrUnknown_IsRefused()
    {
        AddJob("try-again-2", Station.You);
        AddJob("try-again-3", Station.Queue, job => job with { ParkedFor = ParkReason.Blocker, Reason = "Waits." });

        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsync("/api/jobs/try-again-2/try-again", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsync("/api/jobs/try-again-3/try-again", null)).StatusCode);
        Assert.Equal(ParkReason.Blocker, _factory.Host.Store.Load("try-again-3")!.ParkedFor);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/api/jobs/nope/try-again", null)).StatusCode);
    }

    [Fact]
    public async Task TryAgain_JobActionRuns_IsRefusedAndTheJobStaysParked()
    {
        AddJob("try-again-4", Station.Deliver, job => job with { ParkedFor = ParkReason.Environment, WorktreeFolder = "worktree" });

        HttpResponseMessage started = await _client.PostAsync("/api/jobs/try-again-4/action/sandbox", null);
        HttpResponseMessage refused = await _client.PostAsync("/api/jobs/try-again-4/try-again", null);
        await _client.PostAsync("/api/jobs/try-again-4/action/sandbox/stop", null);

        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("running action", (await ReadJsonAsync(refused)).GetProperty("error").GetString());
        Assert.Equal(ParkReason.Environment, _factory.Host.Store.Load("try-again-4")!.ParkedFor);
    }

    [Fact]
    public async Task GetState_BlockedJob_ShowsItsOpenBlockersAndTheRetryInterval()
    {
        AddJob("blocked-1", Station.Queue, job => job with { ParkedFor = ParkReason.Blocker, Reason = "Waits for group/repo#1.", OpenBlockers = [new BlockerLink("group/repo#1", "https://tracker.test/group/repo/1")] });

        JsonElement state = await GetJsonAsync("/api/state");

        JsonElement card = state.GetProperty("jobs").EnumerateArray().Single(job => job.GetProperty("id").GetString() == "blocked-1");
        JsonElement blocker = Assert.Single(card.GetProperty("openBlockers").EnumerateArray());
        Assert.Equal("group/repo#1", blocker.GetProperty("ref").GetString());
        Assert.Equal("https://tracker.test/group/repo/1", blocker.GetProperty("url").GetString());
        Assert.True(state.GetProperty("pausedRetryMinutes").GetDouble() > 0);
    }

    [Fact]
    public async Task JobAction_NotAtYou_ReturnsConflict()
    {
        AddJob("action-2", Station.Build);

        HttpResponseMessage notAtYou = await _client.PostAsync("/api/jobs/action-2/action/sandbox", null);

        Assert.Equal(HttpStatusCode.Conflict, notAtYou.StatusCode);
        Assert.Contains("waits neither at You", (await ReadJsonAsync(notAtYou)).GetProperty("error").GetString());
        Assert.Empty((await GetJsonAsync("/api/jobs/action-2")).GetProperty("actions").EnumerateArray());
    }

    [Fact]
    public async Task GetJob_ActionMarkerInFolder_StaysOutOfTheFileList()
    {
        string folder = AddJob("action-4", Station.You);
        File.WriteAllText(Path.Combine(folder, "action-sandbox.json"), "{}");

        JsonElement detail = await GetJsonAsync("/api/jobs/action-4");

        Assert.DoesNotContain(detail.GetProperty("files").EnumerateArray(), file => file.GetProperty("name").GetString() == "action-sandbox.json");
        Assert.True(detail.GetProperty("actions")[0].GetProperty("isRunning").GetBoolean());
        File.Delete(Path.Combine(folder, "action-sandbox.json"));
    }

    [Fact]
    public async Task Panel_UnknownName_ReturnsNotFound()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/api/panels/unknown/run", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/panels/unknown")).StatusCode);
    }

    [Fact]
    public async Task RunPanel_KnownName_StartsARunAndTheViewShowsItsFailure()
    {
        Assert.Equal(HttpStatusCode.Accepted, (await _client.PostAsync("/api/panels/brief/run", null)).StatusCode);
        await _factory.Services.GetRequiredService<PanelService>().WhenIdle("brief");

        JsonElement view = await GetJsonAsync("/api/panels/brief");

        Assert.Equal("Brief", view.GetProperty("title").GetString());
        Assert.False(view.GetProperty("isRunning").GetBoolean());
        Assert.Equal(JsonValueKind.Null, view.GetProperty("text").ValueKind);
        Assert.Equal("The run ended without writing the panel file.", view.GetProperty("problem").GetString());
        JsonElement lastRun = view.GetProperty("lastRun");
        Assert.Equal("Failed", lastRun.GetProperty("result").GetString());
        Assert.False(lastRun.GetProperty("wroteFile").GetBoolean());
        Assert.Equal("The run ended without writing the panel file.", lastRun.GetProperty("reason").GetString());
        Assert.Equal(0, lastRun.GetProperty("deniedCalls").GetInt32());
    }

    [Fact]
    public async Task Post_ForeignOrigin_ReturnsForbiddenAndChangesNothing()
    {
        string folder = AddJob("origin-1", Station.You);
        File.WriteAllText(Path.Combine(folder, "delivery.json"), DeliveryText);

        HttpResponseMessage foreign = await SendAsync(HttpMethod.Post, "/api/jobs/origin-1/post", ("Origin", "http://evil.test"));
        HttpResponseMessage nullOrigin = await SendAsync(HttpMethod.Post, "/api/jobs/origin-1/post", ("Origin", "null"));
        HttpResponseMessage otherPort = await SendAsync(HttpMethod.Post, "/api/jobs/origin-1/post", ("Origin", "http://localhost:9"));
        HttpResponseMessage crossSite = await SendAsync(HttpMethod.Post, "/api/jobs/origin-1/post", ("Sec-Fetch-Site", "cross-site"));

        Assert.All([foreign, nullOrigin, otherPort, crossSite], response => Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode));
        Assert.Equal(Station.You, _factory.Host.Store.Load("origin-1")!.Station);

        HttpResponseMessage own = await SendAsync(HttpMethod.Post, "/api/jobs/origin-1/post", ("Origin", "http://localhost"), ("Sec-Fetch-Site", "same-origin"));
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
    }

    [Fact]
    public async Task Get_ForeignHostName_ReturnsForbidden()
    {
        HttpResponseMessage response = await SendAsync(HttpMethod.Get, "/api/state", ("Host", "rebind.test"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Stop_Requested_StopsTheApplication()
    {
        using BoardWebFactory factory = new();
        HttpClient client = factory.CreateClient();
        client.Timeout = Bound;
        IHostApplicationLifetime lifetime = factory.Services.GetRequiredService<IHostApplicationLifetime>();
        FactoryHost engine = factory.Host;

        HttpResponseMessage response = await client.PostAsync("/api/stop", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True(lifetime.ApplicationStopping.WaitHandle.WaitOne(Bound));
        await engine.ExecuteTask!.WaitAsync(Bound);
    }

    [Fact]
    public async Task Stop_RunningJobAction_AnswersAtOnceAndTheEngineEndsAfterTheStopScript()
    {
        using BoardWebFactory factory = new();
        File.WriteAllText(Path.Combine(factory.ClientFolder, "actions", "stop.ps1"), """
            #Requires -Version 7
            param([Parameter(Mandatory)][string]$JobFolder)
            [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
            Start-Sleep -Seconds 5
            Set-Content -LiteralPath (Join-Path $JobFolder 'stopped.txt') -Value 'stopped'
            '{}'
            """);
        HttpClient client = factory.CreateClient();
        client.Timeout = Bound;
        FactoryHost engine = factory.Host;
        const string JobId = "engine-stop-1";
        engine.Store.SaveTicket(JobId, $"{JobId}: Title");
        engine.Store.Save(new JobRecord { Id = JobId, TicketId = JobId, TicketUrl = "https://tracker.test/" + JobId, Station = Station.You });
        string folder = engine.Store.GetJobFolder(JobId);
        HttpResponseMessage started = await client.PostAsync($"/api/jobs/{JobId}/action/sandbox", null);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        Assert.True(File.Exists(Path.Combine(folder, "action-sandbox.json")));

        HttpResponseMessage response = await client.PostAsync("/api/stop", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.False(File.Exists(Path.Combine(folder, "stopped.txt")), "The answer waited for the stop script.");
        Assert.True(SpinWait.SpinUntil(() => !File.Exists(Path.Combine(folder, "action-sandbox.json")), Bound), "The stop script never cleared the marker.");
        Assert.True(File.Exists(Path.Combine(folder, "stopped.txt")));
    }

    [Fact]
    public async Task GetJob_FileRewrittenAtTheSameSize_ChangesItsEntry()
    {
        string folder = AddJob("rewrite-1", Station.You);
        string file = Path.Combine(folder, "delivery.json");
        DateTime firstWrite = new(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc);

        File.WriteAllText(file, DeliveryText);
        File.SetLastWriteTimeUtc(file, firstWrite);
        JsonElement before = await GetFileEntryAsync("rewrite-1", "delivery.json");

        File.WriteAllText(file, DeliveryText.Replace("change it", "alter it!"));
        File.SetLastWriteTimeUtc(file, firstWrite.AddSeconds(1));
        JsonElement after = await GetFileEntryAsync("rewrite-1", "delivery.json");

        Assert.Equal(before.GetProperty("size").GetInt64(), after.GetProperty("size").GetInt64());
        Assert.NotEqual(before.GetRawText(), after.GetRawText());
        Assert.Contains("${file.writtenAt}", await _client.GetStringAsync("/job.js"));
    }

    [Theory]
    [InlineData("/", HttpStatusCode.OK, "localhost")]
    [InlineData("/api/state", HttpStatusCode.OK, "localhost")]
    [InlineData("/api/state", HttpStatusCode.Forbidden, "rebind.test")]
    public async Task Get_AnyAnswer_ForbidsFrames(string path, HttpStatusCode status, string host)
    {
        HttpResponseMessage response = await SendAsync(HttpMethod.Get, path, ("Host", host));

        Assert.Equal(status, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("X-Frame-Options", out IEnumerable<string>? values), "The answer has no X-Frame-Options header.");
        Assert.Equal(["DENY"], values);
    }

    private async Task<JsonElement> GetFileEntryAsync(string jobId, string fileName)
    {
        JsonElement detail = await GetJsonAsync($"/api/jobs/{jobId}");

        return detail.GetProperty("files").EnumerateArray().Single(file => file.GetProperty("name").GetString() == fileName);
    }

    private string AddJob(string id, Station station, Func<JobRecord, JobRecord>? change = null)
    {
        JobRecord job = new() { Id = id, TicketId = id, TicketUrl = $"https://tracker.test/{id}", Station = station };
        job = change?.Invoke(job) ?? job;
        JobStore store = _factory.Host.Store;
        store.SaveTicket(id, $"{id}: Title {id}\n\nBody of {id}");
        store.Save(job);
        File.WriteAllText(Path.Combine(store.GetJobFolder(id), "exit.txt"), "0");

        return store.GetJobFolder(id);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, params (string Name, string Value)[] headers)
    {
        using HttpRequestMessage request = new(method, path);
        foreach ((string name, string value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await _client.SendAsync(request);
    }

    private Task<HttpResponseMessage> PostJsonAsync(string path, object body)
    {
        return _client.PostAsync(path, JsonContent.Create(body));
    }

    private async Task<JsonElement> GetJsonAsync(string path)
    {
        HttpResponseMessage response = await _client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await ReadJsonAsync(response);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).Clone();
    }
}

/// <summary>Starts a real run through the program's loop. The stub reads the process's variables, so these tests share a collection with the other tests that change them.</summary>
[Collection("Environment variables")]
[Trait("Category", "Slow")]
public sealed class BoardLoopTests
{
    private const string CaptureVariable = "STUB_CAPTURE";

    /// <summary>The worktree is a real repo, because the Claude runner reads the project rules from the target branch.</summary>
    private static string PrepareScript(string worktree)
    {
        return $$"""
            #Requires -Version 7
            param([Parameter(Mandatory)][string]$JobFolder)
            [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
            @{ worktree = '{{worktree}}'; target = '{{TestGit.Target}}' } | ConvertTo-Json -Compress
            """;
    }

    [Fact]
    public async Task Loop_JobGetsAWorktree_StartsTheStub()
    {
        string? savedCapture = Environment.GetEnvironmentVariable(CaptureVariable);
        using BoardWebFactory factory = new();
        string capture = Path.Combine(factory.ClientFolder, "stub-capture.json");
        string worktree = Path.Combine(factory.ClientFolder, "worktree");
        TestGit.Init(worktree);
        File.WriteAllText(Path.Combine(factory.ClientFolder, "scripts", "prepare.ps1"), PrepareScript(worktree));
        Environment.SetEnvironmentVariable(CaptureVariable, capture);
        try
        {
            HttpResponseMessage response = await factory.CreateClient().PostAsync("/api/tickets/start", JsonContent.Create(new { url = "https://tracker.test/run-1" }));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await TestProcesses.WaitForPidAsync(capture + ".pid");
        }
        finally
        {
            Environment.SetEnvironmentVariable(CaptureVariable, savedCapture);
        }
    }
}
