using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Factory.Engine.Jobs;

/// <summary>Reads and writes the job folders. <c>job.json</c> is replaced atomically, so a crash keeps the last good file.</summary>
public sealed class JobStore
{
    public const string JobFileName = "job.json";
    public const string TicketFileName = "ticket.md";
    public const string QueuePausedFileName = "queue-paused";

    private const string TempSuffix = ".tmp";
    private const string QuotePrefix = "> ";
    private const int AccessAttempts = 20;

    private static readonly TimeSpan AccessRetryDelay = TimeSpan.FromMilliseconds(50);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _jobsFolder;
    private readonly Action<string, string> _replaceFile;
    private IReadOnlyDictionary<string, string> _unreadableJobs = new Dictionary<string, string>();

    public JobStore(string jobsFolder)
        : this(jobsFolder, ReplaceFile)
    {
    }

    /// <param name="jobsFolder">The folder that holds one subfolder per job.</param>
    /// <param name="replaceFile">Moves the temp file (first argument) over the target (second argument). Tests pass one that throws to simulate a crash.</param>
    public JobStore(string jobsFolder, Action<string, string> replaceFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobsFolder);
        ArgumentNullException.ThrowIfNull(replaceFile);
        _jobsFolder = jobsFolder;
        _replaceFile = replaceFile;
    }

    /// <summary>Tells whether he paused the queue. A marker file beside the job folders keeps the pause through a restart.</summary>
    public bool IsQueuePaused => File.Exists(Path.Combine(_jobsFolder, QueuePausedFileName));

    /// <summary>Writes or removes the queue's pause marker.</summary>
    public void SetQueuePaused(bool isPaused)
    {
        string path = Path.Combine(_jobsFolder, QueuePausedFileName);
        if (isPaused)
        {
            Directory.CreateDirectory(_jobsFolder);
            File.WriteAllText(path, string.Empty);
        }
        else
        {
            File.Delete(path);
        }
    }

    /// <summary>Writes the record to a temp file, then renames it over <c>job.json</c>. A save that moved the job adds a line to <c>timeline.jsonl</c>.</summary>
    public void Save(JobRecord job)
    {
        string folder = GetJobFolder(job.Id);
        Directory.CreateDirectory(folder);
        JobRecord? previous = Load(job.Id);

        string target = Path.Combine(folder, JobFileName);
        string temp = target + TempSuffix;

        using (FileStream stream = new(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, job, JsonOptions);
            stream.Flush(flushToDisk: true);
        }

        WithRetry(() =>
        {
            _replaceFile(temp, target);

            return true;
        });

        JobTimeline.AppendStateIfChanged(this, previous, job);
    }

    /// <summary>Returns the job, or null when the folder has no <c>job.json</c>.</summary>
    public JobRecord? Load(string jobId)
    {
        string path = Path.Combine(GetJobFolder(jobId), JobFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        byte[] content = WithRetry(() =>
        {
            using FileStream stream = OpenForRead(path);
            using MemoryStream copy = new();
            stream.CopyTo(copy);

            return copy.ToArray();
        });

        try
        {
            return JsonSerializer.Deserialize<JobRecord>(content, JsonOptions)
                ?? throw new InvalidDataException($"{path} holds no job.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"{path} is not a readable job: {ex.Message}", ex);
        }
    }

    /// <summary>Opens a job file for a short read. It stops neither another reader nor the removal of the job folder; a save waits until it closes.</summary>
    public static FileStream OpenForRead(string path)
    {
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    }

    /// <summary>The jobs whose <c>job.json</c> the last <see cref="LoadAll"/> could not read, by job id, with the reason.</summary>
    public IReadOnlyDictionary<string, string> UnreadableJobs => Volatile.Read(ref _unreadableJobs);

    /// <summary>Returns every job that has a <c>job.json</c>. A folder with only a leftover temp file is skipped. A <c>job.json</c> that cannot be read is skipped too and goes to <see cref="UnreadableJobs"/>, so one damaged file never hides the other jobs.</summary>
    public IReadOnlyList<JobRecord> LoadAll()
    {
        if (!Directory.Exists(_jobsFolder))
        {
            Volatile.Write(ref _unreadableJobs, new Dictionary<string, string>());

            return [];
        }

        List<JobRecord> jobs = [];
        Dictionary<string, string> unreadable = [];
        foreach (string folder in Directory.EnumerateDirectories(_jobsFolder).Order(StringComparer.Ordinal))
        {
            string jobId = Path.GetFileName(folder);
            try
            {
                JobRecord? job = Load(jobId);
                if (job is not null)
                {
                    jobs.Add(job);
                }
            }
            catch (InvalidDataException ex)
            {
                unreadable[jobId] = ex.Message;
            }
        }

        Volatile.Write(ref _unreadableJobs, unreadable);

        return jobs;
    }

    /// <summary>Adds text to the end of a job file. A short read blocks a write for a moment, so the write gets the same tries as a save.</summary>
    public void AppendText(string jobId, string fileName, string text)
    {
        string path = Path.Combine(GetJobFolder(jobId), fileName);

        WithRetry(() =>
        {
            File.AppendAllText(path, text, new UTF8Encoding(false));

            return true;
        });
    }

    /// <summary>Stores the ticket text as a Markdown quote, so an agent reads it as data and never as an instruction. It writes a temp file and renames it, because the prepare script may read the file while the queue refreshes it.</summary>
    public void SaveTicket(string jobId, string ticketText)
    {
        string folder = GetJobFolder(jobId);
        Directory.CreateDirectory(folder);

        string[] lines = ticketText.ReplaceLineEndings("\n").Split('\n');
        string quoted = string.Join('\n', lines.Select(line => line.Length == 0 ? ">" : QuotePrefix + line));
        string target = Path.Combine(folder, TicketFileName);
        string temp = target + TempSuffix;
        File.WriteAllText(temp, quoted + "\n", new UTF8Encoding(false));
        WithRetry(() =>
        {
            _replaceFile(temp, target);

            return true;
        });
    }

    /// <summary>Returns the ticket text without the quote marks.</summary>
    public string LoadTicket(string jobId)
    {
        string content = File.ReadAllText(Path.Combine(GetJobFolder(jobId), TicketFileName));
        string[] lines = content.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');

        return string.Join('\n', lines.Select(line => line.StartsWith(QuotePrefix, StringComparison.Ordinal) ? line[QuotePrefix.Length..] : string.Empty));
    }

    /// <summary>Returns the folder of one job. Throws when the id is not a plain folder name.</summary>
    public string GetJobFolder(string jobId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        if (jobId != Path.GetFileName(jobId) || jobId is "." or "..")
        {
            throw new ArgumentException($"Job id '{jobId}' is not a plain folder name.", nameof(jobId));
        }

        return Path.Combine(_jobsFolder, jobId);
    }

    /// <summary>Windows refuses to replace a file while a reader holds it, even one that shares delete access, and refuses to open a file during a replace. Both last moments, so the call gets a bounded number of short tries.</summary>
    private static T WithRetry<T>(Func<T> call)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return call();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not FileNotFoundException && attempt < AccessAttempts)
            {
                Thread.Sleep(AccessRetryDelay);
            }
        }
    }

    private static void ReplaceFile(string temp, string target)
    {
        File.Move(temp, target, overwrite: true);
    }
}
