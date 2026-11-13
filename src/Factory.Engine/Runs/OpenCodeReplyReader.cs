using System.Text.Json;
using System.Text.RegularExpressions;

namespace Factory.Engine.Runs;

/// <summary>Turns the exit code, the JSON lines and stderr of one <c>opencode run --format json</c> into a <see cref="RunResult"/>.</summary>
/// <remarks>Every line carries <c>sessionID</c>. The reply is the last <c>text</c> part. Each <c>step_finish</c> holds <c>cost</c> and <c>tokens</c>, which the reader sums over all steps. A refused call is a <c>tool_use</c> with <c>part.state.status</c> "error" and an <c>error</c> that starts "Permission denied". A failed run ends with an <c>error</c> event and exit code 1. No usage limit reply is recorded yet, so a limit maps only from status 429 or a known limit text.</remarks>
public static partial class OpenCodeReplyReader
{
    private const int UnauthorizedStatus = 401;
    private const int ForbiddenStatus = 403;
    private const int TooManyRequestsStatus = 429;
    private const string PermissionDeniedPrefix = "Permission denied";

    public static RunResult Read(int exitCode, string stdout, string stderr = "")
    {
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        Reply reply = new();
        foreach (string line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (TryParse(line, out JsonElement root))
            {
                reply.Add(root);
            }
        }

        if (reply.EventCount == 0)
        {
            return Unreadable(exitCode, stdout, stderr);
        }

        bool failed = exitCode != 0 || reply.Errors.Count > 0;
        string errorText = string.Join('\n', reply.Errors.Select(error => error.Text));

        return new RunResult
        {
            Outcome = failed ? ClassifyFailure(reply.Errors, stderr) : RunOutcome.Succeeded,
            ExitCode = exitCode,
            Message = failed && reply.LastText is null ? string.Join('\n', new[] { errorText, stderr.Trim() }.Where(part => part.Length > 0)) : reply.LastText ?? string.Empty,
            SessionId = reply.SessionId,
            DurationMilliseconds = reply.FirstTimestamp is long first && reply.LastTimestamp is long last ? last - first : 0,
            InputTokens = reply.InputTokens,
            OutputTokens = reply.OutputTokens,
            CacheReadTokens = reply.CacheReadTokens,
            CacheCreationTokens = reply.CacheWriteTokens,
            EstimatedCostUsd = reply.Cost,
            DeniedCalls = reply.DeniedCalls,
        };
    }

    private static RunOutcome ClassifyFailure(IReadOnlyList<ReplyError> errors, string stderr)
    {
        string signals = string.Join('\n', errors.Select(error => error.Type + " " + error.Text).Append(stderr));
        if (errors.Any(error => error.Status is UnauthorizedStatus or ForbiddenStatus) || LoginFailureText().IsMatch(signals))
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

        return errors.Any(error => error.Status == TooManyRequestsStatus) || UsageLimitText().IsMatch(signals) ? RunOutcome.UsageLimit : RunOutcome.Failed;
    }

    private static RunResult Unreadable(int exitCode, string stdout, string stderr)
    {
        string reason = exitCode != 0
            ? $"The run exited with code {exitCode} and no readable reply."
            : "The run exited with code 0 but its reply holds no readable JSON line.";

        return new RunResult
        {
            Outcome = exitCode == 0 ? RunOutcome.Failed : ClassifyFailure([], stdout + "\n" + stderr),
            ExitCode = exitCode,
            Message = string.Join(' ', new[] { reason, stdout.Trim(), stderr.Trim() }.Where(part => part.Length > 0)),
        };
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

    private static JsonElement ReadObject(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Object ? value : default;
    }

    private static long ReadLong(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Number)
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
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal number) ? number : 0m;
    }

    private static int? ReadStatus(JsonElement error)
    {
        foreach (string name in new[] { "statusCode", "status" })
        {
            if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty(name, out JsonElement status))
            {
                if (status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out int number))
                {
                    return number;
                }

                if (status.ValueKind == JsonValueKind.String && int.TryParse(status.GetString(), out int parsed))
                {
                    return parsed;
                }
            }
        }

        JsonElement data = ReadObject(error, "data");

        return data.ValueKind == JsonValueKind.Object ? ReadStatus(data) : null;
    }

    [GeneratedRegex(@"provider\.no-route|auth(entication)?[ _.-]?error|unauthori[sz]ed|invalid api key|not logged in|missing credentials", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LoginFailureText();

    [GeneratedRegex(@"weekly (usage )?limit", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WeeklyLimitText();

    [GeneratedRegex(@"session (usage )?limit", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SessionLimitText();

    [GeneratedRegex(@"rate[ _-]?limit|usage limit|quota|too many requests", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsageLimitText();

    private sealed record ReplyError(string Type, string Text, int? Status);

    /// <summary>What the reader collects over the JSON lines of one run.</summary>
    private sealed class Reply
    {
        public int EventCount { get; private set; }

        public string? SessionId { get; private set; }

        public string? LastText { get; private set; }

        public long? FirstTimestamp { get; private set; }

        public long? LastTimestamp { get; private set; }

        public long InputTokens { get; private set; }

        public long OutputTokens { get; private set; }

        public long CacheReadTokens { get; private set; }

        public long CacheWriteTokens { get; private set; }

        public decimal Cost { get; private set; }

        public List<ReplyError> Errors { get; } = [];

        public List<DeniedCall> DeniedCalls { get; } = [];

        public void Add(JsonElement root)
        {
            EventCount++;
            SessionId ??= ReadString(root, "sessionID");
            long timestamp = ReadLong(root, "timestamp");
            if (timestamp > 0)
            {
                FirstTimestamp ??= timestamp;
                LastTimestamp = timestamp;
            }

            JsonElement part = ReadObject(root, "part");
            switch (ReadString(root, "type"))
            {
                case "text":
                    LastText = ReadString(part, "text") ?? LastText;
                    break;
                case "step_finish":
                    AddStep(part);
                    break;
                case "tool_use":
                    AddToolUse(part);
                    break;
                case "error":
                    AddError(root);
                    break;
            }
        }

        private void AddStep(JsonElement part)
        {
            Cost += ReadDecimal(part, "cost");
            JsonElement tokens = ReadObject(part, "tokens");
            InputTokens += ReadLong(tokens, "input");
            OutputTokens += ReadLong(tokens, "output") + ReadLong(tokens, "reasoning");
            JsonElement cache = ReadObject(tokens, "cache");
            CacheReadTokens += ReadLong(cache, "read");
            CacheWriteTokens += ReadLong(cache, "write");
        }

        private void AddToolUse(JsonElement part)
        {
            JsonElement state = ReadObject(part, "state");
            string? error = ReadString(state, "error");
            if (ReadString(state, "status") != "error" || error is null || !error.StartsWith(PermissionDeniedPrefix, StringComparison.Ordinal))
            {
                return;
            }

            string command = string.Empty;
            if (state.TryGetProperty("input", out JsonElement input))
            {
                command = ReadString(input, "command") ?? input.GetRawText();
            }

            DeniedCalls.Add(new DeniedCall(ReadString(part, "tool") ?? string.Empty, command));
        }

        private void AddError(JsonElement root)
        {
            if (!root.TryGetProperty("error", out JsonElement error))
            {
                Errors.Add(new ReplyError(string.Empty, "The run reported an error with no detail.", null));

                return;
            }

            if (error.ValueKind == JsonValueKind.String)
            {
                Errors.Add(new ReplyError(string.Empty, error.GetString() ?? string.Empty, null));

                return;
            }

            JsonElement data = ReadObject(error, "data");
            string type = ReadString(error, "type") ?? ReadString(error, "name") ?? string.Empty;
            string text = ReadString(error, "message") ?? ReadString(data, "message") ?? error.GetRawText();
            Errors.Add(new ReplyError(type, text, ReadStatus(error)));
        }
    }
}
