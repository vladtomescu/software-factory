using System.Text.Json;
using Factory.Engine.Board;
using Factory.Engine.Clients;
using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

/// <summary>Runs the panel service on a scratch copy of the fixture client, with a fake collect script and a fake agent.</summary>
public sealed class PanelServiceTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 11, 7);
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-panel-" + Guid.NewGuid().ToString("N"));
    private readonly ClientConfig _config;
    private readonly PanelConfig _panel;
    private readonly FakeAgent _agent = new();
    private readonly PanelService _service;

    private ScriptResult _collected = new(0, ScriptOutcome.Success, "{\"items\":3}", string.Empty, null, null);

    public PanelServiceTests()
    {
        string clientFolder = Path.Combine(_root, "client");
        CopyFolder(Path.Combine(AppContext.BaseDirectory, "Fixtures", "client"), clientFolder);
        _config = ClientConfig.Load(clientFolder);
        _panel = Assert.Single(_config.Panels);
        _service = new PanelService(_config, (_, _) => Task.FromResult(_collected), _agent, () => Today);
    }

    public void Dispose()
    {
        _service.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task StartMissing_NoFileForToday_StartsOneRunThatWritesTheFile()
    {
        _agent.Writes = "# Brief\n\nThree items.\n";

        _service.StartMissing();
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);

        Assert.Equal(1, _agent.Calls);
        Assert.Equal("# Brief\n\nThree items.\n", File.ReadAllText(TodayFile()));
        Assert.Null(_service.GetStatus(_panel).Problem);
        Assert.False(_service.GetStatus(_panel).IsRunning);
    }

    [Fact]
    public async Task StartMissing_FileForTodayExists_StartsNoRun()
    {
        WriteFile(Today, "already here");

        _service.StartMissing();
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);

        Assert.Equal(0, _agent.Calls);
        Assert.Equal("already here", File.ReadAllText(TodayFile()));
    }

    [Fact]
    public async Task StartMissing_OnlyAnOlderFileExists_StartsARun()
    {
        WriteFile(Today.AddDays(-1), "yesterday");
        _agent.Writes = "today";

        _service.StartMissing();
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);

        Assert.Equal(1, _agent.Calls);
        Assert.Equal("today", File.ReadAllText(TodayFile()));
        Assert.Equal(Today, _service.FindLatestFile(_panel)!.Date);
    }

    [Fact]
    public async Task Start_FileForTodayExists_RunsAgainAndReplacesTheFile()
    {
        WriteFile(Today, "first");
        _agent.Writes = "second";

        _service.Start(_panel);
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);

        Assert.Equal(1, _agent.Calls);
        Assert.Equal("second", File.ReadAllText(TodayFile()));
        Assert.False(File.Exists(TodayFile() + PanelService.StagingSuffix));
    }

    [Fact]
    public async Task Start_RunFails_KeepsTheLastGoodFileAndNamesTheReason()
    {
        WriteFile(Today, "good");
        _agent.Writes = "half a text";
        _agent.Result = new RunResult { Outcome = RunOutcome.Failed, ExitCode = 1, Message = "The model stopped." };

        _service.Start(_panel);
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);

        Assert.Equal("good", File.ReadAllText(TodayFile()));
        Assert.False(File.Exists(TodayFile() + PanelService.StagingSuffix));
        PanelStatus status = _service.GetStatus(_panel);
        Assert.Equal("The model stopped.", status.Problem);
        Assert.Null(status.Pause);
    }

    [Fact]
    public async Task Start_RunWritesNothing_KeepsTheLastGoodFileAndSaysSo()
    {
        WriteFile(Today.AddDays(-1), "yesterday");
        _agent.Writes = null;

        _service.Start(_panel);
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);

        Assert.False(File.Exists(TodayFile()));
        Assert.Equal("yesterday", PanelService.ReadText(_service.FindLatestFile(_panel)!));
        Assert.Equal("The run ended without writing the panel file.", _service.GetStatus(_panel).Problem);
    }

    [Fact]
    public async Task Start_ASecondRunWhileOneRuns_IsRefusedAndStartsNothing()
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent.Gate = release.Task;
        _agent.Writes = "done";

        _service.Start(_panel);
        await _agent.Started.Task.WaitAsync(Bound);
        InvalidOperationException refusal = Assert.Throws<InvalidOperationException>(() => _service.Start(_panel));
        Assert.Contains("already running", refusal.Message);
        Assert.True(_service.GetStatus(_panel).IsRunning);

        release.SetResult();
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);

        Assert.Equal(1, _agent.Calls);
        Assert.False(_service.GetStatus(_panel).IsRunning);
    }

    [Fact]
    public async Task Start_UsageLimit_ReportsThePauseKind()
    {
        _agent.Result = new RunResult { Outcome = RunOutcome.SessionLimit, ExitCode = 1, Message = "You hit your session limit." };

        _service.Start(_panel);
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);

        PanelStatus status = _service.GetStatus(_panel);
        Assert.Equal(RunOutcome.SessionLimit, status.Pause);
        Assert.Equal("You hit your session limit.", status.Problem);
    }

    [Fact]
    public async Task Start_CollectScriptFails_StartsNoAgentAndKeepsTheFile()
    {
        WriteFile(Today, "good");
        _collected = new ScriptResult(2, ScriptOutcome.EnvironmentFailure, string.Empty, "no network", null, null);

        _service.Start(_panel);
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);

        Assert.Equal(0, _agent.Calls);
        Assert.Equal("good", File.ReadAllText(TodayFile()));
        Assert.Contains("no network", _service.GetStatus(_panel).Problem);
    }

    [Fact]
    public async Task Start_AgentRequest_ReachesClaudeWithOnlyItsStagingFileAndTheDenyRules()
    {
        _agent.Writes = "text";
        ClientConfig config = _config with { DenyRules = ["Read(//x/secrets/**)"] };
        await using PanelService service = new(config, (_, _) => Task.FromResult(_collected), _agent, () => Today);

        service.Start(_panel);
        await service.WhenIdle(_panel.Name).WaitAsync(Bound);

        AgentRunRequest request = Assert.Single(_agent.Requests);
        string staging = (TodayFile() + PanelService.StagingSuffix).Replace('\\', '/');
        IReadOnlyList<string> arguments = ClaudeRunner.BuildArguments(request, "prompt.md");
        Assert.Contains($"--allowedTools=Edit({staging})", arguments);
        Assert.Contains("--disallowedTools=Read(//x/secrets/**)", arguments);
        Assert.Contains($"--add-dir={RunFolder()}", arguments);
        Assert.DoesNotContain("Read", request.AllowList);
        Assert.Equal("sonnet", request.Model);
        Assert.Equal("Write a short brief.", request.CommonPrompt.Trim());
        Assert.Contains("{\"items\":3}", File.ReadAllText(Path.Combine(request.JobFolder, PanelService.CollectedFileName)));
    }

    [Fact]
    public async Task Start_ReplacesAFile_KeepsOnlyTheLatestPreviousCopy()
    {
        WriteFile(Today, "first");
        _agent.Writes = "second";
        _service.Start(_panel);
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);
        Assert.Equal("first", File.ReadAllText(PreviousFile()));

        _agent.Writes = "third";
        _service.Start(_panel);
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);

        Assert.Equal("third", File.ReadAllText(TodayFile()));
        Assert.Equal("second", File.ReadAllText(PreviousFile()));
        Assert.Single(Directory.GetFiles(RunFolder(), PanelService.PreviousFileStem + "*"));
    }

    [Fact]
    public async Task Start_NoFileToReplace_KeepsNoPreviousCopy()
    {
        _agent.Writes = "first";

        _service.Start(_panel);
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);

        Assert.False(File.Exists(PreviousFile()));
    }

    [Fact]
    public async Task Start_RunFails_LeavesTheEarlierPreviousCopy()
    {
        WriteFile(Today, "good");
        Directory.CreateDirectory(RunFolder());
        File.WriteAllText(PreviousFile(), "older");
        _agent.Result = new RunResult { Outcome = RunOutcome.Failed, ExitCode = 1, Message = "The model stopped." };

        _service.Start(_panel);
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);

        Assert.Equal("older", File.ReadAllText(PreviousFile()));
    }

    [Fact]
    public async Task StartMissing_AFileAppearsDuringTheRun_ThatFileStaysAndTheRecordSaysSo()
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent.Gate = release.Task;
        _agent.Writes = "from the panel";

        _service.StartMissing();
        await _agent.Started.Task.WaitAsync(Bound);
        WriteFile(Today, "from the routine");
        release.SetResult();
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);

        Assert.Equal("from the routine", File.ReadAllText(TodayFile()));
        Assert.False(File.Exists(TodayFile() + PanelService.StagingSuffix));
        Assert.False(File.Exists(PreviousFile()));
        PanelStatus status = _service.GetStatus(_panel);
        Assert.Null(status.Problem);
        Assert.Equal(PanelRunResult.Succeeded, status.LastRun!.Result);
        Assert.False(status.LastRun.WroteFile);
        Assert.Contains("stays", status.LastRun.Reason);
    }

    [Fact]
    public async Task Start_FileAppearsDuringTheRun_RunAgainReplacesIt()
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent.Gate = release.Task;
        _agent.Writes = "from the panel";

        _service.Start(_panel);
        await _agent.Started.Task.WaitAsync(Bound);
        WriteFile(Today, "from the routine");
        release.SetResult();
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);

        Assert.Equal("from the panel", File.ReadAllText(TodayFile()));
        Assert.Equal("from the routine", File.ReadAllText(PreviousFile()));
        Assert.True(_service.GetStatus(_panel).LastRun!.WroteFile);
    }

    [Fact]
    public async Task Start_RunWritesTheFile_RecordHoldsTimeResultWriteAndDeniedCount()
    {
        _agent.Writes = "text";
        _agent.Result = new RunResult
        {
            Outcome = RunOutcome.Succeeded,
            ExitCode = 0,
            Message = "done",
            DurationMilliseconds = 1200,
            EstimatedCostUsd = 0.02m,
            DeniedCalls = [new DeniedCall("Read", "a"), new DeniedCall("Read", "b")],
        };
        DateTimeOffset before = DateTimeOffset.UtcNow;

        _service.Start(_panel);
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);

        using JsonDocument record = JsonDocument.Parse(File.ReadAllText(LastRunFile()));
        JsonElement root = record.RootElement;
        Assert.True(root.GetProperty("finishedAt").GetDateTimeOffset() >= before);
        Assert.Equal("Succeeded", root.GetProperty("result").GetString());
        Assert.True(root.GetProperty("wroteFile").GetBoolean());
        Assert.Equal(2, root.GetProperty("deniedCalls").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("reason").ValueKind);
        Assert.Equal(1200, root.GetProperty("durationMilliseconds").GetInt64());
        Assert.Equal(0.02m, root.GetProperty("estimatedCostUsd").GetDecimal());
    }

    [Fact]
    public async Task Start_CollectScriptFails_RecordNamesTheReasonAndNoWrite()
    {
        _collected = new ScriptResult(2, ScriptOutcome.EnvironmentFailure, string.Empty, "no section", null, null);

        _service.Start(_panel);
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);

        using JsonDocument record = JsonDocument.Parse(File.ReadAllText(LastRunFile()));
        Assert.Equal("Failed", record.RootElement.GetProperty("result").GetString());
        Assert.False(record.RootElement.GetProperty("wroteFile").GetBoolean());
        Assert.Contains("no section", record.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task NewService_AfterARestart_ShowsTheLastRunWithoutItsPause()
    {
        _agent.Result = new RunResult { Outcome = RunOutcome.SessionLimit, ExitCode = 1, Message = "You hit your session limit.", DeniedCalls = [new DeniedCall("Read", "a")] };
        _service.Start(_panel);
        await _service.WhenIdle(_panel.Name).WaitAsync(Bound);
        Assert.Equal(RunOutcome.SessionLimit, _service.GetStatus(_panel).Pause);

        await using PanelService restarted = new(_config, (_, _) => Task.FromResult(_collected), _agent, () => Today);

        PanelStatus status = restarted.GetStatus(_panel);
        Assert.Equal("You hit your session limit.", status.Problem);
        Assert.Equal(1, status.LastRun!.DeniedCalls);
        Assert.False(status.LastRun.WroteFile);
        Assert.Null(status.Pause);
    }

    [Fact]
    public async Task NewService_UnreadableRecord_ShowsNoLastRun()
    {
        Directory.CreateDirectory(RunFolder());
        File.WriteAllText(LastRunFile(), "{ not json");

        await using PanelService restarted = new(_config, (_, _) => Task.FromResult(_collected), _agent, () => Today);

        Assert.Null(restarted.GetStatus(_panel).LastRun);
    }

    [Fact]
    public async Task Dispose_AgentRuns_EndsTheRunKeepsTheFileAndRecordsTheStop()
    {
        WriteFile(Today, "good");
        _agent.Gate = new TaskCompletionSource().Task;
        _agent.WritesBeforeGate = "half a text";

        _service.Start(_panel);
        await _agent.Started.Task.WaitAsync(Bound);
        Assert.True(File.Exists(TodayFile() + PanelService.StagingSuffix));
        await _service.DisposeAsync().AsTask().WaitAsync(Bound);

        Assert.Equal("good", File.ReadAllText(TodayFile()));
        Assert.False(File.Exists(TodayFile() + PanelService.StagingSuffix));
        PanelStatus status = _service.GetStatus(_panel);
        Assert.False(status.IsRunning);
        Assert.Equal("The engine stopped during the run.", status.Problem);
        Assert.Contains("engine stopped", File.ReadAllText(LastRunFile()));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Dispose_CollectScriptRuns_KillsTheScriptAndItsChild()
    {
        string childPid = Path.Combine(_root, "child.pid");
        WriteHangingCollectScript(childPid);
        await using PanelService service = new(_config, new ClientScripts(_config).CollectPanelAsync, _agent, () => Today);

        service.Start(_panel);
        int child = await TestProcesses.WaitForPidAsync(childPid);
        await service.DisposeAsync().AsTask().WaitAsync(Bound);

        await TestProcesses.AssertEndsAsync(child);
        Assert.Equal(0, _agent.Calls);
        Assert.Equal("The engine stopped during the run.", service.GetStatus(_panel).Problem);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Start_CollectScriptHangsPastThePanelLimit_KillsItAndKeepsTheFile()
    {
        WriteFile(Today, "good");
        string childPid = Path.Combine(_root, "child.pid");
        WriteHangingCollectScript(childPid);
        PanelConfig panel = _panel with { TimeLimitMinutes = 0.05 };
        ClientConfig config = _config with { Panels = [panel] };
        await using PanelService service = new(config, new ClientScripts(config).CollectPanelAsync, _agent, () => Today);

        service.Start(panel);
        int child = await TestProcesses.WaitForPidAsync(childPid);
        await service.WhenIdle(panel.Name).WaitAsync(Bound);

        await TestProcesses.AssertEndsAsync(child);
        Assert.Equal(0, _agent.Calls);
        Assert.Equal("good", File.ReadAllText(TodayFile()));
        Assert.Contains("time limit of 0.05 minutes", service.GetStatus(panel).Problem);
    }

    [Fact]
    public async Task FindLatestFile_StagingFileAndForeignNames_AreIgnored()
    {
        WriteFile(Today.AddDays(-2), "old");
        WriteFile(Today.AddDays(-1), "newer");
        string folder = Path.GetDirectoryName(TodayFile())!;
        File.WriteAllText(Path.Combine(folder, "brief-2026-11-09.md.part"), "staging");
        File.WriteAllText(Path.Combine(folder, "brief-notes.md"), "notes");

        PanelFile? file = _service.FindLatestFile(_panel);

        Assert.Equal(Today.AddDays(-1), file!.Date);
        await Task.CompletedTask;
    }

    private void WriteHangingCollectScript(string childPid)
    {
        string script = Path.Combine(_config.ClientFolder, _panel.CollectScript);
        File.WriteAllText(script, $"$start = [Diagnostics.ProcessStartInfo]::new('{TestProcesses.StubPath}'); $start.UseShellExecute = $false; $start.ArgumentList.Add('--sleep'); $child = [Diagnostics.Process]::Start($start)\nSet-Content -LiteralPath '{childPid}' -Value $child.Id\nStart-Sleep -Seconds 40\n");
    }

    private string RunFolder()
    {
        return Path.Combine(_config.ClientFolder, PanelService.RunFolderName, _panel.Name);
    }

    private string PreviousFile()
    {
        return Path.Combine(RunFolder(), PanelService.PreviousFileStem + ".md");
    }

    private string LastRunFile()
    {
        return Path.Combine(RunFolder(), PanelService.LastRunFileName);
    }

    private string TodayFile()
    {
        return FileFor(Today);
    }

    private string FileFor(DateOnly day)
    {
        return Path.Combine(_config.ClientFolder, "out", $"brief-{day:yyyy-MM-dd}.md");
    }

    private void WriteFile(DateOnly day, string text)
    {
        Directory.CreateDirectory(Path.Combine(_config.ClientFolder, "out"));
        File.WriteAllText(FileFor(day), text);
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

    private sealed class FakeAgent : IAgentRunner
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public List<AgentRunRequest> Requests { get; } = [];

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The text the fake agent writes to the file its allow-list names. Null writes nothing.</summary>
        public string? Writes { get; set; }

        public RunResult Result { get; set; } = new() { Outcome = RunOutcome.Succeeded, ExitCode = 0, Message = "done", EstimatedCostUsd = 0.02m };

        public Task? Gate { get; set; }

        /// <summary>The text the fake agent writes before it waits at the gate, as a run that stops halfway does.</summary>
        public string? WritesBeforeGate { get; set; }

        public async Task<RunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            Requests.Add(request);
            string rule = request.AllowList.Single(candidate => candidate.StartsWith("Write(", StringComparison.Ordinal));
            string target = rule["Write(".Length..^1];
            if (WritesBeforeGate is not null)
            {
                await File.WriteAllTextAsync(target, WritesBeforeGate, cancellationToken);
            }

            Started.TrySetResult();
            if (Gate is not null)
            {
                await Gate.WaitAsync(cancellationToken);
            }

            if (Writes is not null)
            {
                await File.WriteAllTextAsync(target, Writes, cancellationToken);
            }

            return Result;
        }
    }
}
