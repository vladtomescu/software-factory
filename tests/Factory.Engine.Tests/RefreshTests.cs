using System.Globalization;
using System.Net;
using System.Text.Json;
using Factory.Engine.Jobs;
using Factory.Engine.Orchestration;
using Xunit;

namespace Factory.Engine.Tests;

/// <summary>His Refresh on a whole in-memory engine. The client's three read scripts log each call, so a test counts the reads. Each timer would wait minutes, so any read after the engine's first pass comes from the Refresh.</summary>
[Trait("Category", "Slow")]
public sealed class RefreshTests : IDisposable
{
    private const string MergedJobId = "merged-1";
    private const string DeliverJobId = "deliver-1";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private readonly BoardWebFactory _factory = new();
    private readonly HttpClient _client;
    private readonly string _jobsFolder;

    public RefreshTests()
    {
        _jobsFolder = Path.Combine(_factory.ClientFolder, FactoryHost.JobsFolderName);
        WriteScript("scripts", "tickets.ps1", """
            param([string]$Url)
            [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
            Add-Content -LiteralPath (Join-Path $PSScriptRoot '..\pids-tickets.log') -Value $PID
            Add-Content -LiteralPath (Join-Path $PSScriptRoot '..\calls-tickets.log') -Value 'read'
            if (Test-Path -LiteralPath (Join-Path $PSScriptRoot '..\slow.txt')) { Start-Sleep -Seconds 3 }
            if (Test-Path -LiteralPath (Join-Path $PSScriptRoot '..\fail.txt')) { [Console]::Error.WriteLine('tickets read failed'); exit 1 }
            '[]'
            """);
        WriteScript("scripts", "change-state.ps1", """
            param([Parameter(Mandatory)][string]$JobFolder)
            [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
            Add-Content -LiteralPath (Join-Path $PSScriptRoot '..\pids-change.log') -Value $PID
            Add-Content -LiteralPath (Join-Path $PSScriptRoot '..\calls-change.log') -Value (Split-Path $JobFolder -Leaf)
            @{ state = 'open' } | ConvertTo-Json -Compress
            """);
        WriteScript("actions", "release-state.ps1", """
            param([Parameter(Mandatory)][string]$JobFolder)
            [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
            Add-Content -LiteralPath (Join-Path $PSScriptRoot '..\pids-release.log') -Value $PID
            Add-Content -LiteralPath (Join-Path $PSScriptRoot '..\calls-release.log') -Value (Split-Path $JobFolder -Leaf)
            if (Test-Path -LiteralPath (Join-Path $JobFolder 'release-fail.txt')) { [Console]::Error.WriteLine('release read failed'); exit 2 }
            @{ released = $false } | ConvertTo-Json -Compress
            """);

        // The jobs exist before the engine starts, so its first pass reads them and every later read comes from a Refresh.
        JobStore store = new(_jobsFolder);
        store.SaveTicket(MergedJobId, $"{MergedJobId}: Merged");
        store.Save(new JobRecord { Id = MergedJobId, TicketId = MergedJobId, TicketUrl = "https://tracker.test/m", Station = Station.Merged, ChangeUrl = "https://code.test/change/1" });
        File.WriteAllText(Path.Combine(store.GetJobFolder(MergedJobId), DeliveryService.CleanupFileName), "done");
        store.SaveTicket(DeliverJobId, $"{DeliverJobId}: Deliver");
        store.Save(new JobRecord { Id = DeliverJobId, TicketId = DeliverJobId, TicketUrl = "https://tracker.test/d", Station = Station.Deliver, ChangeUrl = "https://code.test/change/2" });

        _client = _factory.CreateClient();
        _client.Timeout = Bound;
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task Refresh_Requested_AnswersAcceptedAtOnceAndReadsTicketsChangesAndReleasesOnce()
    {
        await WaitForFirstPassAsync();
        int tickets = CountCalls("tickets");
        int changes = CountCalls("change");
        int releases = CountCalls("release");

        HttpResponseMessage response = await _client.PostAsync("/api/refresh", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True((await ReadJsonAsync(response)).GetProperty("started").GetBoolean());
        Assert.True((await GetStateAsync()).GetProperty("isRefreshing").GetBoolean(), "The state did not show the refresh as running.");
        await WaitForRefreshEndAsync();
        Assert.Equal(1, CountCalls("tickets") - tickets);
        Assert.Equal(1, CountCalls("change") - changes);
        Assert.Equal(1, CountCalls("release") - releases);
        Assert.False((await GetStateAsync()).GetProperty("isRefreshing").GetBoolean());
    }

    [Fact]
    public async Task Refresh_RequestedAgainWhileItRuns_StartsNothingNew()
    {
        await WaitForFirstPassAsync();
        int tickets = CountCalls("tickets");
        File.WriteAllText(Path.Combine(_factory.ClientFolder, "slow.txt"), "slow");

        JsonElement first = await ReadJsonAsync(await _client.PostAsync("/api/refresh", null));
        HttpResponseMessage secondResponse = await _client.PostAsync("/api/refresh", null);
        JsonElement second = await ReadJsonAsync(secondResponse);

        Assert.True(first.GetProperty("started").GetBoolean());
        Assert.Equal(HttpStatusCode.Accepted, secondResponse.StatusCode);
        Assert.False(second.GetProperty("started").GetBoolean());
        await WaitForRefreshEndAsync();
        Assert.Equal(1, CountCalls("tickets") - tickets);

        File.Delete(Path.Combine(_factory.ClientFolder, "slow.txt"));
        Assert.True((await ReadJsonAsync(await _client.PostAsync("/api/refresh", null))).GetProperty("started").GetBoolean(), "A refresh after the first ended did not start.");
        await WaitForRefreshEndAsync();
    }

    [Fact]
    public async Task Refresh_ReadsFail_ShowTheTicketErrorAndStillEnd()
    {
        await WaitForFirstPassAsync();
        File.WriteAllText(Path.Combine(_factory.ClientFolder, "fail.txt"), "fail");
        File.WriteAllText(Path.Combine(_jobsFolder, MergedJobId, "release-fail.txt"), "fail");

        await _client.PostAsync("/api/refresh", null);
        await WaitForRefreshEndAsync();

        JsonElement state = await GetStateAsync();
        Assert.Contains("tickets read failed", state.GetProperty("lastPollError").GetString());
        Assert.Contains("release read failed", _factory.Host.Releases.Problems[MergedJobId]);
    }

    private void WriteScript(string folder, string name, string body)
    {
        File.WriteAllText(Path.Combine(_factory.ClientFolder, folder, name), "#Requires -Version 7\n" + body);
    }

    private int CountCalls(string name)
    {
        return ReadLog($"calls-{name}.log").Length;
    }

    /// <summary>True once the process of every read of the script has ended.</summary>
    private bool ReadsEnded(string name)
    {
        return ReadLog($"pids-{name}.log").All(id => !TestProcesses.IsAlive(int.Parse(id, CultureInfo.InvariantCulture)));
    }

    private string[] ReadLog(string fileName)
    {
        string path = Path.Combine(_factory.ClientFolder, fileName);
        if (!File.Exists(path))
        {
            return [];
        }

        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using StreamReader reader = new(stream);

        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private async Task WaitForFirstPassAsync()
    {
        Assert.True(await WaitUntilAsync(() => CountCalls("tickets") >= 1 && CountCalls("change") >= 1 && CountCalls("release") >= 1), "The engine's first pass never read all three.");

        // The first pass's own reads may still run, so they end before a test takes its baseline.
        Assert.True(await WaitUntilAsync(() => ReadsEnded("tickets") && ReadsEnded("change") && ReadsEnded("release")), "The engine's first pass never ended its reads.");
        Assert.False((await GetStateAsync()).GetProperty("isRefreshing").GetBoolean());
    }

    private async Task WaitForRefreshEndAsync()
    {
        Assert.True(await WaitUntilAsync(() => !GetStateAsync().GetAwaiter().GetResult().GetProperty("isRefreshing").GetBoolean()), "The refresh never ended.");
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        DateTime end = DateTime.UtcNow + Bound;
        while (DateTime.UtcNow < end)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(100);
        }

        return false;
    }

    private async Task<JsonElement> GetStateAsync()
    {
        return await ReadJsonAsync(await _client.GetAsync("/api/state"));
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }
}
