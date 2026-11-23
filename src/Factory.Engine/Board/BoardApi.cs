using System.Text.Json;
using Factory.Engine.Clients;
using Factory.Engine.Jobs;
using Factory.Engine.Orchestration;
using Factory.Engine.Runs;
using Microsoft.AspNetCore.Mvc;

namespace Factory.Engine.Board;

/// <summary>A job as the board's card shows it. <see cref="WaitsOnReader"/> is true while the job needs his action: an answer, a command result, a login, a merge or his decision at You. A job kept local waits on nobody. <see cref="MergeSentAt"/> is set while a merge he sent waits for the code host. <see cref="IsWrappingUp"/> is true while a merged job still owes its findings run or its cleanup. A job with <see cref="IsReleased"/> stays off the board's state, and only its own page shows it. <see cref="Project"/> and <see cref="Number"/> come from <see cref="ClientConfig.DescribeTicket"/>. The facts from <see cref="Risk"/> to <see cref="CostUsd"/> come from <see cref="JobFactsReader"/>. <see cref="Passes"/> come from <see cref="RoundSteps"/>: one per earlier Feedback, then the current pass.</summary>
public sealed record JobCard(
    string Id,
    string TicketId,
    string TicketUrl,
    string? Project,
    string Number,
    string Title,
    Station Station,
    ParkReason? ParkedFor,
    bool IsLoginFailure,
    string? Reason,
    int Round,
    bool IsRejected,
    bool IsDeliveryPending,
    string? ChangeUrl,
    string? ChangeNextStep,
    DateTimeOffset? MergeSentAt,
    bool TargetMoved,
    bool BranchMoved,
    string? Problem,
    string? Fault,
    IReadOnlyList<string> DeniedCommands,
    IReadOnlyList<string> AllowedProtectedPaths,
    int RunCount,
    bool IsWrappingUp,
    bool IsReleased,
    bool IsRunNext,
    bool IsKeptLocal,
    bool WaitsOnReader,
    IReadOnlyList<BlockerLink> OpenBlockers,
    string? Risk,
    string? Size,
    double? EstimatedHours,
    double ActualHours,
    decimal CostUsd,
    IReadOnlyList<JobPass> Passes);

/// <summary>A manual ticket that waits for Start.</summary>
public sealed record PendingTicket(string Id, string Url, string Title);

/// <summary>One file the board may show for a job. The page reads the text again when <see cref="Size"/> or <see cref="WrittenAt"/> changes.</summary>
public sealed record JobFile(string Name, long Size, DateTime WrittenAt);

/// <summary>A job as its own page shows it. <see cref="ProtectedChanges"/> lists the protected paths its diff changes that he did not allow yet. The engine reads them only for a job at You, so the list stays empty elsewhere.</summary>
public sealed record JobDetail(JobCard Job, IReadOnlyList<JobFile> Files, IReadOnlyList<JobActionView> Actions, IReadOnlyList<string> ProtectedChanges);

/// <summary>The board's whole state. <see cref="UnreadableJobs"/> names each job whose file the engine could not read, so the board shows it as a problem and still shows the other jobs. <see cref="CanMerge"/> is true when the client has a merge script, so the board offers Merge. <see cref="IsQueuePaused"/> is true while he paused the queue. <see cref="PausedRetryMinutes"/> is how often the engine tries a paused job again. <see cref="CostTodayUsd"/> sums the estimated cost of every job run that ended today, released jobs included. <see cref="IsRefreshing"/> is true while his Refresh runs its reads.</summary>
public sealed record BoardState(
    DisplayNames DisplayNames,
    int Rounds,
    IReadOnlyList<JobCard> Jobs,
    IReadOnlyList<PendingTicket> PendingTickets,
    IReadOnlyList<PanelSummary> Panels,
    IReadOnlyList<JobActionSummary> JobActions,
    string? LastPollError,
    string? LastLoopError,
    IReadOnlyList<UnreadableJob> UnreadableJobs,
    string BoardTitle,
    bool CanMerge,
    bool IsQueuePaused,
    double PausedRetryMinutes,
    decimal CostTodayUsd,
    bool IsRefreshing);

/// <summary>A panel in the board's state. <see cref="Pause"/> is set when a usage limit or an expired login stopped the last run, and the board shows the banner from it.</summary>
public sealed record PanelSummary(string Name, string Title, bool IsRunning, string? FileDate, string? Problem, RunOutcome? Pause);

/// <summary>One panel's own page: its status, the record of its last run and the text of its newest file. <see cref="Text"/> is null while no file exists.</summary>
public sealed record PanelView(string Name, string Title, bool IsRunning, string? FileDate, bool IsToday, string? Text, string? Problem, RunOutcome? Pause, PanelRunRecord? LastRun);

public sealed record JobActionSummary(string Name, string Label);

/// <summary>A job whose <c>job.json</c> the engine could not read, with the reason.</summary>
public sealed record UnreadableJob(string Id, string Problem);

/// <summary>What a client's job action script did. <see cref="Output"/> is its JSON, or null when it printed none.</summary>
public sealed record ActionOutcome(ScriptOutcome Outcome, JsonElement? Output, string Error);

public sealed record ErrorBody(string Error);

public sealed record StartRequest(string? Url);

public sealed record TextRequest(string? Text);

/// <summary>His feedback. Each entry of <see cref="Images"/> holds the content of one image as base64 text.</summary>
public sealed record FeedbackRequest(string? Text, IReadOnlyList<string?>? Images);

/// <summary>The board's HTTP routes. Every refusal of a job action, which derives from <see cref="InvalidOperationException"/>, answers 409 with its message. A route that needs the host works with no running loop, because it only moves job files and the loop picks the job up on its next tick.</summary>
public static class BoardApi
{
    private const string QuotePrefix = "> ";
    private static readonly string[] EvidenceFolderPrefixes = ["round-", "feedback-", "retry-"];
    private const int MaxEvidenceDepth = 4;

    /// <summary>The image files the job page shows as images. Every other file goes out as text.</summary>
    private static readonly Dictionary<string, string> ImageContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
    };

    /// <summary>Lets the most images the engine accepts reach its own checks, which answer with a clear message. Base64 text is four thirds the size of its content, and the rest is room for the text.</summary>
    private const long MaxFeedbackBodyBytes = (long)DeliveryService.MaxFeedbackImages * DeliveryService.MaxFeedbackImageBytes * 4 / 3 + 1024 * 1024;

    /// <summary>Maps the routes of the board. <see cref="FactoryHost"/> and <see cref="ClientConfig"/> come from the container.</summary>
    public static IEndpointRouteBuilder MapBoardApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        RouteGroupBuilder api = app.MapGroup("/api");
        api.AddEndpointFilter(async (context, next) =>
        {
            try
            {
                return await next(context);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new ErrorBody(ex.Message));
            }
        });

        api.MapGet("/state", GetState);
        api.MapGet("/jobs/{id}", GetJobAsync);
        api.MapGet("/jobs/{id}/files/{**name}", GetFile);
        api.MapGet("/jobs/{id}/diff", GetDiffAsync);
        api.MapGet("/panels/{name}", GetPanel);

        api.MapPost("/tickets/start", StartTicket);
        api.MapPost("/jobs/{id}/start", StartPendingTicket);
        api.MapPost("/jobs/{id}/post", (string id, FactoryHost factory) => Act(factory, id, job => factory.Delivery.Post(job.Id)));
        api.MapPost("/jobs/{id}/feedback", Feedback).WithMetadata(new RequestSizeLimitAttribute(MaxFeedbackBodyBytes));
        api.MapPost("/jobs/{id}/answer", (string id, TextRequest? body, FactoryHost factory) => string.IsNullOrWhiteSpace(body?.Text)
            ? Results.BadRequest(new ErrorBody("An answer needs text."))
            : Act(factory, id, job => factory.Stations.Answer(job.Id, body.Text)));
        api.MapPost("/jobs/{id}/run-next", (string id, FactoryHost factory) => Act(factory, id, job => factory.Queue.RunNext(job.Id)));
        api.MapPost("/jobs/{id}/keep-local", (string id, FactoryHost factory) => Act(factory, id, job => factory.Delivery.KeepLocal(job.Id)));
        api.MapPost("/jobs/{id}/allow-protected", (string id, FactoryHost factory, IHostApplicationLifetime lifetime) =>
            ActAsync(factory, id, job => factory.Delivery.AllowProtectedPathsAsync(job.Id, lifetime.ApplicationStopping)));
        api.MapPost("/jobs/{id}/back-to-review", (string id, FactoryHost factory) => Act(factory, id, job => factory.Delivery.BackToReview(job.Id)));
        api.MapPost("/jobs/{id}/try-again", (string id, FactoryHost factory) => Act(factory, id, job => factory.TryAgainNow(job.Id)));
        api.MapPost("/jobs/{id}/resync", (string id, FactoryHost factory) => Act(factory, id, job => factory.Delivery.Resync(job.Id)));
        api.MapPost("/jobs/{id}/reject", (string id, FactoryHost factory, IHostApplicationLifetime lifetime) =>
            ActAsync(factory, id, job => factory.Delivery.RejectAsync(job.Id, lifetime.ApplicationStopping)));
        api.MapPost("/jobs/{id}/retry", (string id, FactoryHost factory, IHostApplicationLifetime lifetime) =>
            ActAsync(factory, id, job => factory.Delivery.RetryAsync(job.Id, lifetime.ApplicationStopping)));
        api.MapPost("/jobs/{id}/merge", (string id, FactoryHost factory, ClientConfig config, IHostApplicationLifetime lifetime) =>
            ActAsync(factory, id, job => factory.Delivery.MergeAsync(job.Id, new ClientScripts(config).MergeAsync, lifetime.ApplicationStopping)));
        api.MapPost("/jobs/{id}/take-branch-head", (string id, FactoryHost factory, IHostApplicationLifetime lifetime) =>
            ActAsync(factory, id, job => factory.Delivery.TakeBranchHeadAsync(job.Id, lifetime.ApplicationStopping)));
        api.MapPost("/jobs/{id}/action/{name}", (string id, string name, FactoryHost factory, ClientConfig config, IHostApplicationLifetime lifetime) =>
            RunJobActionAsync(factory, config, id, name, start: true, lifetime.ApplicationStopping));
        api.MapPost("/jobs/{id}/action/{name}/stop", (string id, string name, FactoryHost factory, ClientConfig config, IHostApplicationLifetime lifetime) =>
            RunJobActionAsync(factory, config, id, name, start: false, lifetime.ApplicationStopping));

        api.MapPost("/queue/pause", (FactoryHost factory) => SetQueuePaused(factory, isPaused: true));
        api.MapPost("/queue/resume", (FactoryHost factory) => SetQueuePaused(factory, isPaused: false));
        api.MapPost("/refresh", Refresh);
        api.MapPost("/panels/{name}/run", RunPanel);
        api.MapPost("/stop", (IHostApplicationLifetime lifetime) =>
        {
            lifetime.StopApplication();

            return Results.Accepted(value: new { status = "stopping" });
        });

        return app;
    }

    private static BoardState GetState(FactoryHost factory, ClientConfig config, PanelService panels)
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        List<(JobRecord Job, JobFacts Facts)> all = [.. factory.Store.LoadAll().Select(job => (job, JobFactsReader.Read(factory.Store.GetJobFolder(job.Id), today)))];
        List<JobCard> jobs = [.. all.Where(entry => !entry.Job.IsReleased).Select(entry => Card(factory, entry.Job, entry.Facts))];
        List<PendingTicket> pending = [.. factory.Queue.PendingManual.Select(ticket => new PendingTicket(ticket.Id, ticket.Url, ticket.Title))];

        return new BoardState(
            config.DisplayNames,
            config.Rounds,
            jobs,
            pending,
            [.. config.Panels.Select(panel => Summarize(panel, panels))],
            [.. config.JobActions.Select(action => new JobActionSummary(action.Name, action.Label))],
            factory.Queue.LastPollError,
            factory.LastLoopError,
            [.. factory.Store.UnreadableJobs.Select(entry => new UnreadableJob(entry.Key, entry.Value))],
            config.BoardTitle,
            config.MergeScript is not null,
            factory.Queue.IsPaused,
            factory.PausedRetry.TotalMinutes,
            all.Sum(entry => entry.Facts.CostTodayUsd),
            factory.IsRefreshing);
    }

    /// <summary>Starts the reads and answers at once. <c>started</c> is false when a refresh already runs, and then nothing new starts.</summary>
    private static IResult Refresh(FactoryHost factory)
    {
        return Results.Accepted(value: new { started = factory.RequestRefresh() });
    }

    private static IResult SetQueuePaused(FactoryHost factory, bool isPaused)
    {
        factory.Queue.SetPaused(isPaused);

        return Results.Ok(new { isPaused });
    }

    private static async Task<IResult> GetJobAsync(string id, FactoryHost factory, IHostApplicationLifetime lifetime)
    {
        JobRecord? job = Find(factory, id);
        if (job is null)
        {
            return NoSuchJob(id);
        }

        IReadOnlyList<string> protectedChanges = await ReadProtectedChangesAtYouAsync(factory, job, lifetime.ApplicationStopping);

        return Results.Ok(new JobDetail(Card(factory, job), ListFiles(factory.Store.GetJobFolder(job.Id)), factory.Actions.ForJob(job), protectedChanges));
    }

    /// <summary>Only a job at You waits for his allowance. A diff git cannot read gives an empty list here, because the gate reports that failure itself.</summary>
    private static async Task<IReadOnlyList<string>> ReadProtectedChangesAtYouAsync(FactoryHost factory, JobRecord job, CancellationToken cancellationToken)
    {
        if (job is not { Station: Station.You, ParkedFor: null, IsRejected: false, WorktreeFolder: not null, TargetBranch: not null } || !Directory.Exists(job.WorktreeFolder))
        {
            return [];
        }

        ChangedPathsResult changes = await factory.Stations.ReadProtectedChangesAsync(job, cancellationToken);

        return changes.Error is null ? changes.Paths : [];
    }

    private static IResult GetFile(string id, string name, FactoryHost factory)
    {
        JobRecord? job = Find(factory, id);
        if (job is null)
        {
            return NoSuchJob(id);
        }

        string folder = factory.Store.GetJobFolder(job.Id);
        if (!TryResolveFile(folder, name, out string? path, out string? refusal))
        {
            return refusal is null ? Results.NotFound(new ErrorBody($"Job {id} has no file '{name}'.")) : Results.BadRequest(new ErrorBody(refusal));
        }

        using FileStream stream = JobStore.OpenForRead(path);
        if (ImageContentTypes.TryGetValue(Path.GetExtension(path), out string? imageType))
        {
            using MemoryStream bytes = new();
            stream.CopyTo(bytes);

            return Results.File(bytes.ToArray(), imageType);
        }

        using StreamReader reader = new(stream);

        return Results.Text(reader.ReadToEnd(), "text/plain; charset=utf-8");
    }

    /// <summary>A job has a diff only while it has a worktree. A job before its start or after its cleanup answers 409 with the reason.</summary>
    private static async Task<IResult> GetDiffAsync(string id, FactoryHost factory, IHostApplicationLifetime lifetime)
    {
        JobRecord? job = Find(factory, id);
        if (job is null)
        {
            return NoSuchJob(id);
        }

        if (job.WorktreeFolder is null || job.TargetBranch is null || !Directory.Exists(job.WorktreeFolder))
        {
            return Results.Conflict(new ErrorBody("The job has no worktree at this moment, so the board has no diff to show."));
        }

        JobDiff diff = await DiffReader.ReadAsync(job.WorktreeFolder, job.TargetBranch, lifetime.ApplicationStopping);

        return diff.Error is null ? Results.Ok(diff) : Results.Conflict(new ErrorBody($"The engine could not read the job's diff: {diff.Error}"));
    }

    private static async Task<IResult> StartTicket(StartRequest? body, FactoryHost factory, IHostApplicationLifetime lifetime)
    {
        if (string.IsNullOrWhiteSpace(body?.Url))
        {
            return Results.BadRequest(new ErrorBody("Start needs the ticket address."));
        }

        return await StartAsync(factory, body.Url.Trim(), lifetime.ApplicationStopping);
    }

    /// <summary>Start on a card of a manual ticket: the id is the ticket's, because the ticket has no job yet.</summary>
    private static async Task<IResult> StartPendingTicket(string id, FactoryHost factory, IHostApplicationLifetime lifetime)
    {
        QueuedTicket? ticket = factory.Queue.PendingManual.FirstOrDefault(pending => pending.Id == id);

        return ticket is null
            ? Results.NotFound(new ErrorBody($"No ticket '{id}' waits for Start."))
            : await StartAsync(factory, ticket.Url, lifetime.ApplicationStopping);
    }

    private static async Task<IResult> StartAsync(FactoryHost factory, string url, CancellationToken cancellationToken)
    {
        StartResult result = await factory.Queue.StartAsync(url, cancellationToken);

        return result.Outcome switch
        {
            StartOutcome.Started => Results.Ok(Card(factory, result.Job!)),
            StartOutcome.AlreadyHasJob => Results.Conflict(new ErrorBody($"That ticket already has job {result.Job!.Id}.")),
            _ => Results.BadRequest(new ErrorBody(result.Reason ?? "The ticket was refused.")),
        };
    }

    private static PanelSummary Summarize(PanelConfig panel, PanelService panels)
    {
        PanelStatus status = panels.GetStatus(panel);

        return new PanelSummary(panel.Name, panel.Title, status.IsRunning, panels.FindLatestFile(panel)?.Date.ToString("yyyy-MM-dd"), status.Problem, status.Pause);
    }

    private static IResult GetPanel(string name, ClientConfig config, PanelService panels)
    {
        PanelConfig? panel = config.Panels.FirstOrDefault(candidate => candidate.Name == name);
        if (panel is null)
        {
            return Results.NotFound(new ErrorBody($"No panel '{name}'."));
        }

        PanelStatus status = panels.GetStatus(panel);
        PanelFile? file = panels.FindLatestFile(panel);
        string? text = null;
        if (file is not null)
        {
            try
            {
                text = PanelService.ReadText(file);
            }
            catch (IOException)
            {
                // The run moves its file in at this moment, and the next poll reads it.
            }
        }

        return Results.Ok(new PanelView(panel.Name, panel.Title, status.IsRunning, file?.Date.ToString("yyyy-MM-dd"), file?.Date == panels.Today, text, status.Problem, status.Pause, status.LastRun));
    }

    private static IResult RunPanel(string name, ClientConfig config, PanelService panels)
    {
        PanelConfig? panel = config.Panels.FirstOrDefault(candidate => candidate.Name == name);
        if (panel is null)
        {
            return Results.NotFound(new ErrorBody($"No panel '{name}'."));
        }

        panels.Start(panel);

        return Results.Accepted(value: new { status = "running" });
    }

    private static IResult Feedback(string id, FeedbackRequest? body, FactoryHost factory)
    {
        IReadOnlyList<string?> encodedImages = body?.Images ?? [];
        if (string.IsNullOrWhiteSpace(body?.Text) && encodedImages.Count == 0)
        {
            return Results.BadRequest(new ErrorBody("Feedback needs text or an image."));
        }

        List<byte[]> images = [];
        foreach (string? encoded in encodedImages)
        {
            try
            {
                images.Add(Convert.FromBase64String(encoded ?? string.Empty));
            }
            catch (FormatException)
            {
                return Results.BadRequest(new ErrorBody($"Image {images.Count + 1} is not valid base64 text."));
            }
        }

        return Act(factory, id, job => factory.Delivery.Feedback(job.Id, body?.Text, images));
    }

    private static async Task<IResult> RunJobActionAsync(FactoryHost factory, ClientConfig config, string id, string name, bool start, CancellationToken cancellationToken)
    {
        JobRecord? job = Find(factory, id);
        if (job is null)
        {
            return NoSuchJob(id);
        }

        JobActionConfig? action = config.JobActions.FirstOrDefault(candidate => candidate.Name == name);
        if (action is null)
        {
            return Results.NotFound(new ErrorBody($"No job action '{name}'."));
        }

        ScriptResult result = start
            ? await factory.Actions.StartAsync(job.Id, action, cancellationToken)
            : await factory.Actions.StopAsync(job.Id, action, cancellationToken);

        return Results.Ok(new ActionOutcome(result.Outcome, result.Json, result.Stderr.Trim()));
    }

    private static IResult Act(FactoryHost factory, string id, Func<JobRecord, JobRecord> action)
    {
        JobRecord? job = Find(factory, id);

        return job is null ? NoSuchJob(id) : Results.Ok(Card(factory, action(job)));
    }

    private static async Task<IResult> ActAsync(FactoryHost factory, string id, Func<JobRecord, Task<JobRecord>> action)
    {
        JobRecord? job = Find(factory, id);

        return job is null ? NoSuchJob(id) : Results.Ok(Card(factory, await action(job)));
    }

    private static IResult NoSuchJob(string id)
    {
        return Results.NotFound(new ErrorBody($"No job '{id}'."));
    }

    /// <summary>Returns null for an unknown job and for an id that is no plain folder name.</summary>
    private static JobRecord? Find(FactoryHost factory, string id)
    {
        try
        {
            return factory.Store.Load(id);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static JobCard Card(FactoryHost factory, JobRecord job)
    {
        return Card(factory, job, JobFactsReader.Read(factory.Store.GetJobFolder(job.Id), DateOnly.FromDateTime(DateTime.Now)));
    }

    private static JobCard Card(FactoryHost factory, JobRecord job, JobFacts facts)
    {
        string folder = factory.Store.GetJobFolder(job.Id);
        TicketProject ticket = factory.Config.DescribeTicket(job.TicketId);

        return new JobCard(
            job.Id,
            job.TicketId,
            job.TicketUrl,
            ticket.Project,
            ticket.Number,
            ReadTitle(folder, job),
            job.Station,
            job.ParkedFor,
            job.IsLoginFailure,
            job.Reason,
            job.Round,
            job.IsRejected,
            job.IsDeliveryPending,
            job.ChangeUrl,
            job.ChangeNextStep,
            job.MergeSentAt,
            factory.Delivery.IsTargetMoved(job.Id),
            factory.Delivery.IsBranchMoved(job.Id),
            factory.Delivery.JobProblems.GetValueOrDefault(job.Id) ?? factory.Actions.Problems.GetValueOrDefault(job.Id) ?? factory.Releases.Problems.GetValueOrDefault(job.Id),
            factory.JobFaults.TryGetValue(job.Id, out JobFault? fault) ? fault.Message : null,
            job.DeniedCommands,
            job.AllowedProtectedPaths,
            facts.RunCount,
            job.Station == Station.Merged && !File.Exists(Path.Combine(folder, DeliveryService.CleanupFileName)),
            job.IsReleased,
            job.RunNextAt is not null,
            job.IsKeptLocal,
            WaitsOnReader(job),
            job.OpenBlockers,
            facts.Risk,
            facts.Size,
            facts.EstimatedHours,
            facts.ActualHours,
            facts.CostUsd,
            RoundSteps.Read(folder, job));
    }

    /// <summary>Tells whether the job needs his action now. The board counts these jobs in the page title.</summary>
    internal static bool WaitsOnReader(JobRecord job)
    {
        if (job.IsRejected || job.IsKeptLocal)
        {
            return false;
        }

        return job.ParkedFor is ParkReason.Question or ParkReason.Command
            || job.IsLoginFailure
            || DeliveryService.WaitsForMerge(job)
            || job is { ParkedFor: null, Station: Station.You };
    }

    /// <summary>The first quoted line of <c>ticket.md</c> reads <c>&lt;id&gt;: &lt;title&gt;</c>. The id alone stands in when the file is missing.</summary>
    private static string ReadTitle(string jobFolder, JobRecord job)
    {
        try
        {
            using FileStream stream = JobStore.OpenForRead(Path.Combine(jobFolder, JobStore.TicketFileName));
            using StreamReader reader = new(stream);
            string line = reader.ReadLine() ?? string.Empty;
            line = line.StartsWith(QuotePrefix, StringComparison.Ordinal) ? line[QuotePrefix.Length..] : line;
            string idPrefix = job.TicketId + ": ";
            line = line.StartsWith(idPrefix, StringComparison.Ordinal) ? line[idPrefix.Length..] : line;

            return string.IsNullOrWhiteSpace(line) ? job.TicketId : line.Trim();
        }
        catch (IOException)
        {
            return job.TicketId;
        }
    }

    /// <summary>The files of the job folder the board may show: its top-level files, and the files inside the round, feedback and retry folders. Other folders, such as a worktree, stay out, and so do feedback images, which the page would read as text, <c>job.json</c>, temp files, the agents' system prompts and the job action markers.</summary>
    private static List<JobFile> ListFiles(string jobFolder)
    {
        List<JobFile> files = [];
        CollectFiles(jobFolder, string.Empty, 0, files);

        return files;
    }

    private static void CollectFiles(string folder, string relative, int depth, List<JobFile> files)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (string file in Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal))
        {
            string fileName = Path.GetFileName(file);
            if (!IsHiddenFile(fileName))
            {
                FileInfo info = new(file);
                files.Add(new JobFile(relative + fileName, info.Length, info.LastWriteTimeUtc));
            }
        }

        if (depth >= MaxEvidenceDepth)
        {
            return;
        }

        foreach (string subfolder in Directory.EnumerateDirectories(folder).Order(StringComparer.Ordinal))
        {
            string folderName = Path.GetFileName(subfolder);
            if (folderName != DeliveryService.FeedbackImagesFolderName && EvidenceFolderPrefixes.Any(prefix => folderName.StartsWith(prefix, StringComparison.Ordinal)))
            {
                CollectFiles(subfolder, $"{relative}{folderName}/", depth + 1, files);
            }
        }
    }

    private static bool IsHiddenFile(string fileName)
    {
        return fileName == JobStore.JobFileName
            || JobActionService.IsMarkerFile(fileName)
            || fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || (fileName.StartsWith("system-prompt-", StringComparison.Ordinal) && fileName.EndsWith(".md", StringComparison.Ordinal));
    }

    /// <summary>Resolves a file name from the route. A name that leaves the job folder gives a refusal text. A name inside it that the board does not list gives no path and no refusal.</summary>
    private static bool TryResolveFile(string jobFolder, string routeName, out string path, out string? refusal)
    {
        path = string.Empty;
        refusal = null;

        // Kestrel keeps an encoded slash as it is, so the name is decoded here and checked once, in its final form.
        string name = Uri.UnescapeDataString(routeName);

        string[] segments = name.Split('/');
        if (name.Contains('\\') || name.Contains(':') || Path.IsPathRooted(name) || segments.Any(segment => segment is "" or "." or ".."))
        {
            refusal = "The file name must stay inside the job folder.";

            return false;
        }

        string folderFull = Path.GetFullPath(jobFolder);
        string full = Path.GetFullPath(Path.Combine(folderFull, name));
        if (!full.StartsWith(folderFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            refusal = "The file name must stay inside the job folder.";

            return false;
        }

        string relative = Path.GetRelativePath(folderFull, full).Replace('\\', '/');
        if (!ListFiles(folderFull).Any(file => string.Equals(file.Name, relative, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        path = full;

        return true;
    }
}
