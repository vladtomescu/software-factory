using System.Text.Json;
using System.Text.RegularExpressions;

namespace Factory.Engine.Runs;

/// <summary>Turns the exit code, the JSON reply and stderr of one run into a <see cref="RunResult"/>.</summary>
/// <remarks>The reply field <c>subtype</c> is never read: a failed login also reports <c>success</c>. A usage limit has no documented signal and no real limit reply is recorded yet, so the patterns are the known limit texts plus the likely <c>terminal_reason</c> spellings and status 429, and they apply only to a run that already failed.</remarks>
public static partial class RunClassifier
{
    private const int UnauthorizedStatus = 401;
    private const int TooManyRequestsStatus = 429;

    public static RunResult Classify(int exitCode, string stdout, string stderr = "")
    {
        JsonElement root;
        try
        {
            using JsonDocument document = JsonDocument.Parse(stdout);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Unreadable(exitCode, stdout, stderr);
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return Unreadable(exitCode, stdout, stderr);
        }

        string message = ReadString(root, "result") ?? string.Empty;
        bool isError = root.TryGetProperty("is_error", out JsonElement flag) && flag.ValueKind == JsonValueKind.True;
        bool failed = exitCode != 0 || isError;

        return new RunResult
        {
            Outcome = failed ? ClassifyFailure(string.Join('\n', message, stderr, ReadString(root, "terminal_reason")), ReadStatus(root)) : RunOutcome.Succeeded,
            ExitCode = exitCode,
            Message = failed && message.Length == 0 ? stderr.Trim() : message,
            SessionId = ReadString(root, "session_id"),
            DurationMilliseconds = ReadLong(root, "duration_ms"),
            InputTokens = ReadUsage(root, "input_tokens"),
            OutputTokens = ReadUsage(root, "output_tokens"),
            CacheReadTokens = ReadUsage(root, "cache_read_input_tokens"),
            CacheCreationTokens = ReadUsage(root, "cache_creation_input_tokens"),
            EstimatedCostUsd = ReadDecimal(root, "total_cost_usd"),
            DeniedCalls = ReadDeniedCalls(root),
        };
    }

    private static RunOutcome ClassifyFailure(string signals, int? status)
    {
        if (status == UnauthorizedStatus || LoginFailureText().IsMatch(signals))
        {
            return RunOutcome.LoginFailure;
        }

        if (WeeklyLimitText().IsMatch(signals))
        {
            return RunOutcome.WeeklyLimit;
        }

        if (SessionLimitText().IsMatch(signals))
        {
            return RunOutcome.SessionLimit;
        }

        return status == TooManyRequestsStatus || UsageLimitText().IsMatch(signals) ? RunOutcome.UsageLimit : RunOutcome.Failed;
    }

    private static RunResult Unreadable(int exitCode, string stdout, string stderr)
    {
        string reason = exitCode != 0
            ? $"The run exited with code {exitCode} and no readable reply."
            : "The run exited with code 0 but its reply is not readable JSON.";

        return new RunResult
        {
            Outcome = ClassifyFailure(stdout + "\n" + stderr, null),
            ExitCode = exitCode,
            Message = string.Join(' ', new[] { reason, stdout.Trim(), stderr.Trim() }.Where(part => part.Length > 0)),
        };
    }

    private static string? ReadString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static long ReadLong(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Number)
        {
            return 0;
        }

        if (value.TryGetInt64(out long whole))
        {
            return whole;
        }

        return value.TryGetDouble(out double fractional) && Math.Abs(fractional) < long.MaxValue ? (long)fractional : 0;
    }

    private static decimal ReadDecimal(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal number) ? number : 0m;
    }

    private static long ReadUsage(JsonElement root, string name)
    {
        return root.TryGetProperty("usage", out JsonElement usage) && usage.ValueKind == JsonValueKind.Object ? ReadLong(usage, name) : 0;
    }

    private static int? ReadStatus(JsonElement root)
    {
        if (!root.TryGetProperty("api_error_status", out JsonElement status))
        {
            return null;
        }

        return status.ValueKind switch
        {
            JsonValueKind.Number when status.TryGetInt32(out int number) => number,
            JsonValueKind.String when int.TryParse(status.GetString(), out int number) => number,
            _ => null,
        };
    }

    private static List<DeniedCall> ReadDeniedCalls(JsonElement root)
    {
        List<DeniedCall> calls = [];
        if (!root.TryGetProperty("permission_denials", out JsonElement denials) || denials.ValueKind != JsonValueKind.Array)
        {
            return calls;
        }

        foreach (JsonElement denial in denials.EnumerateArray())
        {
            string tool = ReadString(denial, "tool_name") ?? string.Empty;
            string command = string.Empty;
            if (denial.TryGetProperty("tool_input", out JsonElement input))
            {
                command = input.ValueKind == JsonValueKind.Object ? ReadString(input, "command") ?? input.GetRawText() : input.GetRawText();
            }

            calls.Add(new DeniedCall(tool, command));
        }

        return calls;
    }

    [GeneratedRegex("OAuth session expired|Not logged in", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LoginFailureText();

    [GeneratedRegex("weekly[ _]limit", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WeeklyLimitText();

    [GeneratedRegex("session[ _]limit", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SessionLimitText();

    [GeneratedRegex(@"hit your (?:[\w-]+ )?limit|usage[ _]limit|rate[ _]limit|limit reached", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsageLimitText();
}
