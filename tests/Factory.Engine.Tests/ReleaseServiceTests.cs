using System.Text.Json;
using Factory.Engine.Clients;
using Factory.Engine.Jobs;
using Factory.Engine.Orchestration;
using Xunit;

namespace Factory.Engine.Tests;

public sealed class ReleaseServiceTests : IDisposable
{
    private const string JobId = "job-1";

    /// <summary>A merged job as the engine wrote it before releases existed, so it holds no IsReleased field.</summary>
    private const string MergedJobBeforeReleases = """
        {
          "Id": "job-1",
          "TicketId": "group/app#2",
          "TicketUrl": "https://tracker.test/group/app/2",
          "Station": "Merged",
          "ParkedFor": null,
          "IsLoginFailure": false,
          "Reason": null,
          "WorktreeFolder": "W:\\work\\job-1\\app",
          "TargetBranch": "origin/dev",
          "Round": 2,
          "SpecRounds": 0,
          "RoutedBuilderModel": "sonnet",
          "Risk": "Low",
          "DeniedCommands": [],
          "IsRejected": false,
          "IsDeliveryPending": false,
          "ChangeUrl": "https://code.test/group/app/change/3",
          "ChangeNextStep": "merge 3"
        }
        """;

    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(30);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-release-" + Guid.NewGuid().ToString("N"));
    private readonly JobStore _store;
    private readonly JobStateMachine _machine = new();
    private readonly Queue<ScriptResult> _results = new();
    private int _calls;

    public ReleaseServiceTests()
    {
        _store = new JobStore(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Load_MergedJobFromBeforeReleases_LoadsAsNotReleased()
    {
        WriteOldJob();

        JobRecord job = _store.Load(JobId)!;

        Assert.Equal(Station.Merged, job.Station);
        Assert.False(job.IsReleased);
    }

    [Fact]
    public void GetDueChecks_MergedJobFromBeforeReleasesWithItsWrapUpDone_IsDueAtOnce()
    {
        WriteOldJob();
        MarkWrappedUp();

        Assert.Equal([JobId], NewService().GetDueChecks(DateTimeOffset.UtcNow).Select(job => job.Id));
    }

    [Fact]
    public void GetDueChecks_MergedJobStillWrappingUp_IsNotDue()
    {
        SaveMerged();

        Assert.Empty(NewService().GetDueChecks(DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData(Station.Deliver)]
    [InlineData(Station.You)]
    public void GetDueChecks_JobBeforeTheMerge_IsNotDue(Station station)
    {
        _store.Save(NewJob() with { Station = station });
        MarkWrappedUp();

        Assert.Empty(NewService().GetDueChecks(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task CheckAsync_Released_MarksTheJobAndKeepsItsFolder()
    {
        SaveMerged();
        MarkWrappedUp();
        _results.Enqueue(Answer(released: true));
        ReleaseService service = NewService();

        await service.CheckAsync(JobId);

        JobRecord job = _store.Load(JobId)!;
        Assert.True(job.IsReleased);
        Assert.Equal(Station.Merged, job.Station);
        Assert.Empty(service.GetDueChecks(DateTimeOffset.UtcNow + Interval));
    }

    [Fact]
    public async Task CheckAsync_NotReleased_KeepsTheJobAndWaitsOneInterval()
    {
        SaveMerged();
        MarkWrappedUp();
        _results.Enqueue(Answer(released: false));
        ReleaseService service = NewService();

        await service.CheckAsync(JobId);

        Assert.False(_store.Load(JobId)!.IsReleased);
        Assert.Empty(service.GetDueChecks(DateTimeOffset.UtcNow));
        Assert.Single(service.GetDueChecks(DateTimeOffset.UtcNow + Interval + TimeSpan.FromSeconds(1)));
        Assert.Empty(service.Problems);
    }

    [Theory]
    [InlineData(2, "")]
    [InlineData(0, "{\"state\":\"merged\"}")]
    [InlineData(0, "{\"released\":\"yes\"}")]
    public async Task CheckAsync_UnreadableAnswer_KeepsTheJobAndShowsTheProblem(int exitCode, string stdout)
    {
        SaveMerged();
        MarkWrappedUp();
        _results.Enqueue(Result(exitCode, stdout));
        ReleaseService service = NewService();

        await service.CheckAsync(JobId);

        Assert.False(_store.Load(JobId)!.IsReleased);
        Assert.Contains("release script", service.Problems[JobId]);
    }

    [Fact]
    public async Task CheckAsync_ReadsAgainAfterAProblem_ClearsTheProblem()
    {
        SaveMerged();
        MarkWrappedUp();
        _results.Enqueue(Result(2, string.Empty));
        _results.Enqueue(Answer(released: true));
        ReleaseService service = NewService();

        await service.CheckAsync(JobId);
        await service.CheckAsync(JobId);

        Assert.True(_store.Load(JobId)!.IsReleased);
        Assert.Empty(service.Problems);
    }

    [Fact]
    public async Task CheckAsync_ReleasedJob_CallsNoScript()
    {
        _store.Save(NewJob() with { Station = Station.Merged, IsReleased = true });

        await NewService().CheckAsync(JobId);

        Assert.Equal(0, _calls);
    }

    [Fact]
    public async Task CheckAsync_NoReleaseScript_ReleasesTheJobAfterItsWrapUp()
    {
        SaveMerged();
        MarkWrappedUp();
        ReleaseService service = new(_store, _machine, null, Interval);

        await service.CheckAsync(service.GetDueChecks(DateTimeOffset.UtcNow).Single().Id);

        Assert.True(_store.Load(JobId)!.IsReleased);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task WholeCheck_RealFixtureScript_ReleasesOnlyOnceTheScriptSaysSo()
    {
        string clientFolder = Path.Combine(_root, "client");
        CopyFolder(Path.Combine(AppContext.BaseDirectory, "Fixtures", "client"), clientFolder);
        ClientScripts scripts = new(ClientConfig.Load(clientFolder));
        SaveMerged();
        MarkWrappedUp();
        ReleaseService service = new(_store, _machine, scripts.ReleaseStateAsync, TimeSpan.FromMilliseconds(1));

        await service.CheckAsync(JobId);
        Assert.False(_store.Load(JobId)!.IsReleased);

        File.WriteAllText(Path.Combine(_store.GetJobFolder(JobId), "released.txt"), "yes");
        await service.CheckAsync(JobId);
        Assert.True(_store.Load(JobId)!.IsReleased);
    }

    [Fact]
    public async Task MakeAllDue_JobCheckedJustNow_IsDueAtOnce()
    {
        SaveMerged();
        MarkWrappedUp();
        _results.Enqueue(Answer(released: false));
        ReleaseService service = NewService();
        await service.CheckAsync(JobId);
        Assert.Empty(service.GetDueChecks(DateTimeOffset.UtcNow));

        service.MakeAllDue();

        Assert.Equal([JobId], service.GetDueChecks(DateTimeOffset.UtcNow).Select(job => job.Id));
    }

    private ReleaseService NewService()
    {
        return new ReleaseService(_store, _machine, FakeReleaseState, Interval);
    }

    private Task<ScriptResult> FakeReleaseState(string jobFolder, CancellationToken cancellationToken)
    {
        _calls++;

        return Task.FromResult(_results.Dequeue());
    }

    private static JobRecord NewJob()
    {
        return new JobRecord { Id = JobId, TicketId = "t1", TicketUrl = "https://tracker.test/t1", ChangeUrl = "https://code.test/change/1" };
    }

    private void SaveMerged()
    {
        _store.Save(NewJob() with { Station = Station.Merged });
    }

    private void WriteOldJob()
    {
        Directory.CreateDirectory(_store.GetJobFolder(JobId));
        File.WriteAllText(Path.Combine(_store.GetJobFolder(JobId), JobStore.JobFileName), MergedJobBeforeReleases);
    }

    private void MarkWrappedUp()
    {
        File.WriteAllText(Path.Combine(_store.GetJobFolder(JobId), DeliveryService.CleanupFileName), "done");
    }

    private static ScriptResult Answer(bool released)
    {
        return Result(0, released ? "{\"released\":true}" : "{\"released\":false}");
    }

    private static ScriptResult Result(int exitCode, string stdout)
    {
        ScriptOutcome outcome = exitCode switch
        {
            0 => ScriptOutcome.Success,
            1 => ScriptOutcome.Failure,
            _ => ScriptOutcome.EnvironmentFailure,
        };
        JsonElement? json = string.IsNullOrEmpty(stdout) ? null : JsonDocument.Parse(stdout).RootElement.Clone();

        return new ScriptResult(exitCode, outcome, stdout, exitCode == 0 ? string.Empty : "read failed", json, null);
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
