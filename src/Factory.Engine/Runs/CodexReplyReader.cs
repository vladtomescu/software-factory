using System.Text.Json;
using System.Text.RegularExpressions;

namespace Factory.Engine.Runs;

/// <summary>Turns the exit code, the JSON lines and stderr of one <c>codex exec --json</c> run into a <see cref="RunResult"/>.</summary>
/// <remarks>
/// The session id comes from <c>thread.started</c>, the reply from the last completed <c>agent_message</c> item and the tokens from <c>turn.completed</c>. Codex counts cached and cache-write tokens inside <c>input_tokens</c>, so the reader subtracts them; the reply holds no cost, so <see cref="PricedRunner"/> adds one.
/// Only two signals count as denied calls. A patch the sandbox refuses shows only on stderr, as an <c>ERROR codex_core::tools::router</c> line that starts with <c>patch rejected</c>. A shell write the sandbox refuses shows as a failed <c>command_execution</c> item whose output holds <c>Access to the path '…' is denied</c>. Other failed items and router lines (a missing file, a failing script, an <c>exec_command failed</c> start error) are not refusals.
/// No usage limit reply is recorded. The limit patterns are the texts in the Codex 0.167.1 binary, and they apply only to a run that already failed.
/// </remarks>
public static partial class CodexReplyReader
{
    private const string RouterMarker = " ERROR codex_core::tools::router: error=";
    private const string RejectedPatch = "patch rejected";
    private const string FailedStatus = "failed";

    public static RunResult Read(int exitCode, string stdout, string stderr = "")
    {
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        string? sessionId = null;
        string? message = null;
        string? failure = null;
        List<string> errors = [];
        List<DeniedCall> deniedCalls = [];
        long input = 0, cached = 0, cacheWrite = 0, output = 0;
        bool readAnyEvent = false;

        foreach (string line in stdout.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TryParse(line, out JsonElement root))
            {
                continue;
            }

            readAnyEvent = true;
            switch (ReadString(root, "type"))
            {
                case "thread.started":
                    sessionId = ReadString(root, "thread_id") ?? sessionId;
                    break;
                case "item.completed" when root.TryGetProperty("item", out JsonElement item):
                    message = ReadItem(item, deniedCalls) ?? message;
                    break;
                case "turn.completed" when root.TryGetProperty("usage", out JsonElement usage):
                    input += ReadLong(usage, "input_tokens");
                    cached += ReadLong(usage, "cached_input_tokens");
                    cacheWrite += ReadLong(usage, "cache_write_input_tokens");
                    output += ReadLong(usage, "output_tokens");
                    break;
                case "turn.failed":
                    failure = root.TryGetProperty("error", out JsonElement error) ? ReadString(error, "message") ?? error.GetRawText() : "The turn failed.";
                    break;
                case "error":
                    errors.Add(ReadString(root, "message") ?? string.Empty);
                    break;
            }
        }

        deniedCalls.InsertRange(0, ReadRejectedPatches(stderr));
        bool failed = exitCode != 0 || failure is not null || !readAnyEvent;
        string signals = string.Join('\n', [failure ?? string.Empty, .. errors, stderr]);

        return new RunResult
        {
            Outcome = failed ? ClassifyFailure(signals) : RunOutcome.Succeeded,
            ExitCode = exitCode,
            Message = failed ? FailureMessage(exitCode, failure, errors, stderr, readAnyEvent) : message ?? string.Empty,
            SessionId = sessionId,
            InputTokens = Math.Max(0, input - cached - cacheWrite),
            CacheReadTokens = cached,
            CacheCreationTokens = cacheWrite,
            OutputTokens = output,
            DeniedCalls = deniedCalls,
        };
    }

    /// <summary>Returns the text of an <c>agent_message</c> item, or null. A failed shell item whose output holds the sandbox's access-denied text adds a denied call.</summary>
    private static string? ReadItem(JsonElement item, List<DeniedCall> deniedCalls)
    {
        switch (ReadString(item, "type"))
        {
            case "agent_message":
                return ReadString(item, "text");
            case "command_execution" when ReadString(item, "status") == FailedStatus && AccessDeniedText().IsMatch(ReadString(item, "aggregated_output") ?? string.Empty):
                deniedCalls.Add(new DeniedCall("shell", ReadString(item, "command") ?? item.GetRawText()));
                break;
        }

        return null;
    }

    /// <summary>Reads each router line on stderr that reports a patch the sandbox refused.</summary>
    private static List<DeniedCall> ReadRejectedPatches(string stderr)
    {
        List<DeniedCall> patches = [];
        foreach (string line in stderr.ReplaceLineEndings("\n").Split('\n'))
        {
            int marker = line.IndexOf(RouterMarker, StringComparison.Ordinal);
            string error = marker < 0 ? string.Empty : line[(marker + RouterMarker.Length)..].Trim();
            if (error.StartsWith(RejectedPatch, StringComparison.Ordinal))
            {
                patches.Add(new DeniedCall("patch", error));
            }
        }

        return patches;
    }

    private static RunOutcome ClassifyFailure(string signals)
    {
        if (LoginFailureText().IsMatch(signals))
        {
            return RunOutcome.LoginFailure;
        }

        return UsageLimitText().IsMatch(signals) ? RunOutcome.UsageLimit : RunOutcome.Failed;
    }

    private static string FailureMessage(int exitCode, string? failure, List<string> errors, string stderr, bool readAnyEvent)
    {
        if (failure is not null)
        {
            return failure;
        }

        string? lastError = errors.LastOrDefault(error => error.Length > 0);
        if (lastError is not null)
        {
            return lastError;
        }

        string reason = readAnyEvent
            ? $"The run exited with code {exitCode}."
            : $"The run exited with code {exitCode} and no readable reply.";

        return string.Join(' ', new[] { reason, stderr.Trim() }.Where(part => part.Length > 0));
    }

    private static bool TryParse(string line, out JsonElement root)
    {
        root = default;
        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            root = document.RootElement.Clone();

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ReadString(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static long ReadLong(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : 0;
    }

    [GeneratedRegex(@"Access to the path '[^']*' is denied", RegexOptions.CultureInvariant)]
    private static partial Regex AccessDeniedText();

    [GeneratedRegex(@"\b401 Unauthorized\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LoginFailureText();

    [GeneratedRegex(@"hit your usage limit|out of credits|hit your spend cap|Quota exceeded|usage_limit_reached|429 Too Many Requests", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsageLimitText();
}
