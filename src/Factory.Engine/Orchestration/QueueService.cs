using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Factory.Engine.Clients;
using Factory.Engine.Jobs;

namespace Factory.Engine.Orchestration;

/// <summary>How a ticket starts: by itself, or when the user presses Start.</summary>
public enum TicketStartMode
{
    Auto,
    Manual,
}

/// <summary>One ticket as the client's tickets script reports it. <see cref="OpenBlockers"/> is empty when the script names none, as an older script does.</summary>
public sealed record QueuedTicket(string Id, string Url, string Title, string Text, TicketStartMode StartMode, bool BlockersDone, IReadOnlyList<BlockerLink> OpenBlockers);

/// <summary>What happened to a start request for one ticket address.</summary>
public enum StartOutcome
{
    /// <summary>The ticket got a new job.</summary>
    Started,

    /// <summary>The ticket already has a job, so it gets no second one.</summary>
    AlreadyHasJob,

    /// <summary>The client's tickets script refused the address, or the call failed.</summary>
    Refused,
}

public sealed record StartResult(StartOutcome Outcome, JobRecord? Job, string? Reason);

/// <summary>Polls the client's tickets, turns them into jobs at the Queue station, parks jobs that wait on blockers and releases them, and tells the station runner which jobs may start. It does not run any station: the station runner takes the jobs from <see cref="GetStartable"/> and moves them with <see cref="JobMove.Start"/>.</summary>
public sealed class QueueService
{
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMinutes(2);

    private const int MaxPlainIdLength = 80;
    private const int IdHashLength = 8;
    private const string BlockerReason = "Waiting for blockers to finish.";

    private readonly Func<string?, CancellationToken, Task<ScriptResult>> _tickets;
    private readonly JobStore _store;
    private readonly JobStateMachine _machine;
    private readonly int _concurrency;
    private readonly TimeSpan _pollInterval;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private IReadOnlyList<QueuedTicket> _pendingManual = [];
    private string? _lastPollError;

    /// <param name="tickets">Calls the client's tickets script: no address lists tickets, an address returns that one ticket or is refused. Pass <c>ClientScripts.TicketsAsync</c>.</param>
    /// <param name="concurrency">How many jobs may sit at Spec, Build, Verify or Review at once. A parked job holds no slot, so a question to him never stops the queue.</param>
    /// <param name="pollInterval">The wait between two polls. Defaults to <see cref="DefaultPollInterval"/>.</param>
    /// <param name="delay">Waits between polls. Tests pass one that returns at once.</param>
    public QueueService(
        Func<string?, CancellationToken, Task<ScriptResult>> tickets,
        JobStore store,
        JobStateMachine machine,
        int concurrency,
        TimeSpan? pollInterval = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentNullException.ThrowIfNull(tickets);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentOutOfRangeException.ThrowIfLessThan(concurrency, 1);
        _tickets = tickets;
        _store = store;
        _machine = machine;
        _concurrency = concurrency;
        _pollInterval = pollInterval ?? DefaultPollInterval;
        _delay = delay ?? Task.Delay;
    }

    /// <summary>The tickets from the last successful poll that wait for Start: start mode manual and no job yet.</summary>
    public IReadOnlyList<QueuedTicket> PendingManual => Volatile.Read(ref _pendingManual);

    /// <summary>The problem of the last poll, or null when it worked. The board shows it.</summary>
    public string? LastPollError => Volatile.Read(ref _lastPollError);

    /// <summary>Polls until cancelled. A poll that throws is recorded in <see cref="LastPollError"/> and tried again at the next interval.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await PollNowAsync(cancellationToken);
                await _delay(_pollInterval, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>One poll as the timer runs it, and as his Refresh runs it: a poll that throws goes to <see cref="LastPollError"/> and the next poll tries again. Cancelling still throws.</summary>
    public async Task PollNowAsync(CancellationToken cancellationToken)
    {
        try
        {
            await PollAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Volatile.Write(ref _lastPollError, ex.Message);
        }
    }

    /// <summary>Asks the tickets script for every ticket once. Returns false, and keeps every job as it is, when the script fails.</summary>
    public async Task<bool> PollAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ScriptResult result = await _tickets(null, cancellationToken);
            if (!TryParseTickets(result, out List<QueuedTicket> tickets, out string? error))
            {
                Volatile.Write(ref _lastPollError, error);

                return false;
            }

            List<JobRecord> jobs = [.. _store.LoadAll()];
            List<QueuedTicket> pending = [];
            foreach (QueuedTicket ticket in tickets)
            {
                JobRecord? job = jobs.FirstOrDefault(existing => existing.TicketId == ticket.Id);
                if (job is not null)
                {
                    RefreshTicket(job, ticket);
                    SyncBlockers(job, ticket);
                }
                else if (ticket.StartMode == TicketStartMode.Auto)
                {
                    jobs.Add(CreateJob(ticket));
                }
                else
                {
                    pending.Add(ticket);
                }
            }

            Volatile.Write(ref _pendingManual, pending);
            Volatile.Write(ref _lastPollError, null);

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Runs one ticket now, whatever its start mode, if the tickets script accepts the address. A ticket with open blockers still parks.</summary>
    public async Task<StartResult> StartAsync(string ticketUrl, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ticketUrl);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            ScriptResult result = await _tickets(ticketUrl, cancellationToken);
            if (result.Outcome != ScriptOutcome.Success)
            {
                string reason = string.IsNullOrWhiteSpace(result.Stderr) ? $"The tickets script refused the address (exit code {result.ExitCode})." : result.Stderr.Trim();

                return new StartResult(StartOutcome.Refused, null, reason);
            }

            if (!TryParseTickets(result, out List<QueuedTicket> tickets, out string? error) || tickets.Count != 1)
            {
                return new StartResult(StartOutcome.Refused, null, error ?? "The tickets script did not return exactly one entry.");
            }

            QueuedTicket ticket = tickets[0];
            JobRecord? existing = _store.LoadAll().FirstOrDefault(job => job.TicketId == ticket.Id);
            if (existing is not null)
            {
                return new StartResult(StartOutcome.AlreadyHasJob, existing, null);
            }

            JobRecord created = CreateJob(ticket);
            Volatile.Write(ref _pendingManual, PendingManual.Where(pending => pending.Id != ticket.Id).ToList());

            return new StartResult(StartOutcome.Started, created, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Marks a queued job to take the next free slot, ahead of the jobs he did not mark.</summary>
    /// <exception cref="IllegalJobMoveException">The job does not wait at Queue, or it is parked or rejected.</exception>
    public JobRecord RunNext(string jobId)
    {
        JobRecord job = _store.Load(jobId) ?? throw new InvalidOperationException($"No job '{jobId}'.");

        return Move(job, new JobMove.RunNext(DateTimeOffset.UtcNow));
    }

    /// <summary>Tells whether he paused the queue. The pause survives a restart.</summary>
    public bool IsPaused => _store.IsQueuePaused;

    /// <summary>Pauses or resumes the queue. Paused, no queued job starts by itself, and a job underway runs on.</summary>
    public void SetPaused(bool isPaused)
    {
        _store.SetQueuePaused(isPaused);
    }

    /// <summary>Returns the jobs that may start now: they sit at Queue with no park and no rejection, and a slot is free. Jobs he marked Run next come first, the latest mark first. A paused queue returns only the jobs he marked. The station runner moves each with <see cref="JobMove.Start"/>, which takes its slot.</summary>
    public IReadOnlyList<JobRecord> GetStartable()
    {
        IReadOnlyList<JobRecord> jobs = _store.LoadAll();
        bool isPaused = IsPaused;
        int running = jobs.Count(job => !job.IsRejected && job.ParkedFor is null && job.Station is Station.Spec or Station.Build or Station.Verify or Station.Review);
        int free = _concurrency - running;
        if (free <= 0)
        {
            return [];
        }

        return jobs
            .Where(job => job is { Station: Station.Queue, ParkedFor: null, IsRejected: false } && (!isPaused || job.RunNextAt is not null))
            .OrderBy(job => job.RunNextAt is null)
            .ThenByDescending(job => job.RunNextAt)
            .Take(free)
            .ToList();
    }

    private JobRecord CreateJob(QueuedTicket ticket)
    {
        string id = MakeJobId(ticket.Id);
        JobRecord job = new() { Id = id, TicketId = ticket.Id, TicketUrl = ticket.Url };
        _store.SaveTicket(id, TicketText(ticket));
        _store.Save(job);

        return ticket.BlockersDone ? job : Move(job, ParkForBlockers(ticket));
    }

    private static string TicketText(QueuedTicket ticket)
    {
        return $"{ticket.Id}: {ticket.Title.ReplaceLineEndings(" ")}\n\n{ticket.Text}";
    }

    /// <summary>Writes the ticket text again while the job waits at Queue, so the prepare script reads the ticket as it is now, such as after he removed a "Blocked by" line. Past Queue the text stays as the spec writer read it.</summary>
    private void RefreshTicket(JobRecord job, QueuedTicket ticket)
    {
        if (job.IsRejected || job.Station != Station.Queue)
        {
            return;
        }

        string text = TicketText(ticket);
        if (_store.LoadTicket(job.Id) != text.ReplaceLineEndings("\n"))
        {
            _store.SaveTicket(job.Id, text);
        }
    }

    private void SyncBlockers(JobRecord job, QueuedTicket ticket)
    {
        if (job.IsRejected || job.Station != Station.Queue)
        {
            return;
        }

        if (job.ParkedFor == ParkReason.Blocker && ticket.BlockersDone)
        {
            Move(job, new JobMove.BlockersDone());
        }
        else if (job.ParkedFor is null && !ticket.BlockersDone)
        {
            Move(job, ParkForBlockers(ticket));
        }
        else if (job.ParkedFor == ParkReason.Blocker && !job.OpenBlockers.SequenceEqual(ticket.OpenBlockers))
        {
            // One of several blockers finished: the job parks again at once, so its reason names only the open ones.
            _store.Save(_machine.Apply(_machine.Apply(job, new JobMove.BlockersDone()), ParkForBlockers(ticket)));
        }
    }

    /// <summary>The reason names each open blocker. A script that names none gives the general reason.</summary>
    private static JobMove.Park ParkForBlockers(QueuedTicket ticket)
    {
        string reason = ticket.OpenBlockers.Count == 0 ? BlockerReason : $"Waits for {string.Join(", ", ticket.OpenBlockers.Select(blocker => blocker.Ref))}.";

        return new JobMove.Park(ParkReason.Blocker, reason, OpenBlockers: ticket.OpenBlockers);
    }

    private JobRecord Move(JobRecord job, JobMove move)
    {
        JobRecord moved = _machine.Apply(job, move);
        _store.Save(moved);

        return moved;
    }

    /// <summary>Turns a ticket id into a folder name. An id that needs changes gets a hash of the original, so two different ids never share a folder.</summary>
    private static string MakeJobId(string ticketId)
    {
        char[] plain = [.. ticketId.Select(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' ? character : '-')];
        string sanitized = new string(plain).Trim('.');
        if (sanitized == ticketId && sanitized.Length is > 0 and <= MaxPlainIdLength)
        {
            return sanitized;
        }

        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ticketId)))[..IdHashLength];
        string head = sanitized.Length > MaxPlainIdLength ? sanitized[..MaxPlainIdLength] : sanitized;

        return head.Length == 0 ? hash : $"{head}-{hash}";
    }

    private static bool TryParseTickets(ScriptResult result, out List<QueuedTicket> tickets, out string? error)
    {
        tickets = [];
        if (result.Outcome != ScriptOutcome.Success)
        {
            error = $"The tickets script failed with exit code {result.ExitCode}: {result.Stderr.Trim()}";

            return false;
        }

        if (result.Json is not JsonElement root)
        {
            error = result.JsonError is null ? "The tickets script printed nothing." : $"The tickets script printed invalid JSON: {result.JsonError}";

            return false;
        }

        if (root.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
        {
            error = "The tickets script printed neither one entry nor a list.";

            return false;
        }

        IEnumerable<JsonElement> items = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray() : [root];
        foreach (JsonElement item in items)
        {
            QueuedTicket? ticket = ParseTicket(item);
            if (ticket is not null && tickets.All(known => known.Id != ticket.Id))
            {
                tickets.Add(ticket);
            }
        }

        error = null;

        return true;
    }

    /// <summary>Returns null for an entry without an id or an address. An unknown start mode counts as manual, so a typo never starts work by itself. A missing blocker flag counts as not done. A blocker entry without a reference is skipped, and an empty address counts as none.</summary>
    private static QueuedTicket? ParseTicket(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? id = GetString(item, "id");
        string? url = GetString(item, "url");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        TicketStartMode mode = string.Equals(GetString(item, "startMode"), "auto", StringComparison.OrdinalIgnoreCase) ? TicketStartMode.Auto : TicketStartMode.Manual;
        bool blockersDone = GetProperty(item, "blockersDone") is { ValueKind: JsonValueKind.True };

        return new QueuedTicket(id, url, GetString(item, "title") ?? id, GetString(item, "text") ?? string.Empty, mode, blockersDone, ParseBlockers(item));
    }

    private static List<BlockerLink> ParseBlockers(JsonElement item)
    {
        if (GetProperty(item, "openBlockers") is not { ValueKind: JsonValueKind.Array } blockers)
        {
            return [];
        }

        return
        [
            .. blockers.EnumerateArray()
                .Where(blocker => blocker.ValueKind == JsonValueKind.Object && !string.IsNullOrWhiteSpace(GetString(blocker, "ref")))
                .Select(blocker => new BlockerLink(GetString(blocker, "ref")!, GetString(blocker, "url") is { Length: > 0 } address ? address : null)),
        ];
    }

    private static string? GetString(JsonElement item, string name)
    {
        return GetProperty(item, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    }

    private static JsonElement? GetProperty(JsonElement item, string name)
    {
        foreach (JsonProperty property in item.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return null;
    }
}
