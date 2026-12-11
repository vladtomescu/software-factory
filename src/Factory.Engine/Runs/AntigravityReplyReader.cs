using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Factory.Engine.Runs;

/// <summary>Turns the exit code, the JSON lines and stderr of one <c>agy --output-format stream-json</c> run into a <see cref="RunResult"/>.</summary>
/// <remarks>Each line is <c>{"event":"init|step_update|result","&lt;event&gt;":{...}}</c>. The reader takes the last <c>result</c> event: <c>response</c>, <c>conversation_id</c>, <c>duration_seconds</c>, <c>usage</c>, <c>error</c> and <c>denied_actions</c>. A refused call is a <c>step_update</c> with <c>step_type</c> "tool", <c>state</c> "ERROR" and a <c>tool_info.error.message</c> that starts "permission check failed". A call that no rule covers ends the run at once. The run has status SUCCESS, exit code 0, an empty <c>response</c> and an entry in <c>denied_actions</c>. Its stderr holds an "auto-denied" notice. The reader reports such a run as failed, even when <c>denied_actions</c> is absent. A deny rule only refuses the call. The run goes on, <c>denied_actions</c> stays absent and stderr holds no notice. A failed start has status ERROR and an <c>AGY_ERROR</c> line on stderr. A usage limit text can carry a reset time, such as "Resets in 126h8m9s". A reset above 5 hours means a weekly limit, because a session window lasts 5 hours. A reset of 5 hours or less can be either limit, so it stays a usage limit. A usage limit text without a reset time stays a usage limit too.</remarks>
public static partial class AntigravityReplyReader
{
    private const string PermissionDeniedPrefix = "permission check failed";
    private const string AutoDeniedNotice = "auto-denied";
    private const string SuccessStatus = "SUCCESS";
    private static readonly TimeSpan SessionWindow = TimeSpan.FromHours(5);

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

        if (reply.Result is not JsonElement result)
        {
            return Failed(reply, exitCode, "The run ended with no result event.", stderr);
        }

        string status = ReadString(result, "status") ?? string.Empty;
        string response = ReadString(result, "response") ?? string.Empty;
        string error = ReadString(result, "error") ?? string.Empty;
        if (exitCode != 0 || status != SuccessStatus)
        {
            string message = new[] { error, response, stderr.Trim() }.FirstOrDefault(part => part.Length > 0) ?? $"The run ended with status {status} and exit code {exitCode}.";

            return Build(reply, result, exitCode, ClassifyFailure(error + "\n" + stderr), message);
        }

        if (reply.DeniedActions.Count > 0 || stderr.Contains(AutoDeniedNotice, StringComparison.Ordinal))
        {
            return Build(reply, result, exitCode, RunOutcome.Failed, DescribeOutsideRules(reply));
        }

        return Build(reply, result, exitCode, RunOutcome.Succeeded, response);
    }

    private static RunResult Build(Reply reply, JsonElement result, int exitCode, RunOutcome outcome, string message)
    {
        JsonElement usage = ReadObject(result, "usage");

        return new RunResult
        {
            Outcome = outcome,
            ExitCode = exitCode,
            Message = message,
            SessionId = ReadString(result, "conversation_id") ?? reply.SessionId,
            DurationMilliseconds = (long)Math.Round(ReadDouble(result, "duration_seconds") * 1000),
            InputTokens = ReadLong(usage, "input_tokens"),
            OutputTokens = ReadLong(usage, "output_tokens"),
            CacheReadTokens = ReadLong(usage, "cache_read_tokens"),
            DeniedCalls = reply.DeniedCalls,
        };
    }

    private static RunResult Failed(Reply reply, int exitCode, string reason, string stderr)
    {
        return new RunResult
        {
            Outcome = ClassifyFailure(stderr),
            ExitCode = exitCode,
            Message = string.Join(' ', new[] { reason, stderr.Trim() }.Where(part => part.Length > 0)),
            SessionId = reply.SessionId,
            DeniedCalls = reply.DeniedCalls,
        };
    }

    private static string DescribeOutsideRules(Reply reply)
    {
        IEnumerable<string> names = reply.DeniedCalls.Count > 0
            ? reply.DeniedCalls.Select(call => $"{call.ToolName} {call.Command}")
            : reply.DeniedActions;
        string calls = string.Join(", ", names);

        return calls.Length > 0 ? $"The run ended at a call outside its rules: {calls}." : "The run ended at a call outside its rules.";
    }

    internal static RunOutcome ClassifyFailure(string signals)
    {
        if (LoginFailureText().IsMatch(signals))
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

        if (!UsageLimitText().IsMatch(signals))
        {
            return RunOutcome.Failed;
        }

        return ReadResetDelay(signals) switch
        {
            null => RunOutcome.UsageLimit,
            TimeSpan delay when delay > SessionWindow => RunOutcome.WeeklyLimit,
            _ => RunOutcome.UsageLimit,
        };
    }

    private static TimeSpan? ReadResetDelay(string signals)
    {
        foreach (Match match in ResetText().Matches(signals))
        {
            if (!match.Groups["h"].Success && !match.Groups["m"].Success && !match.Groups["s"].Success)
            {
                continue;
            }

            return new TimeSpan(ReadPart(match, "h"), ReadPart(match, "m"), ReadPart(match, "s"));
        }

        return null;
    }

    private static int ReadPart(Match match, string name)
    {
        return match.Groups[name].Success ? int.Parse(match.Groups[name].Value, CultureInfo.InvariantCulture) : 0;
    }

    private static RunResult Unreadable(int exitCode, string stdout, string stderr)
    {
        string reason = exitCode != 0
            ? $"The run exited with code {exitCode} and no readable reply."
            : "The run exited with code 0 but its reply holds no readable JSON line.";

        return new RunResult
        {
            Outcome = exitCode == 0 ? RunOutcome.Failed : ClassifyFailure(stdout + "\n" + stderr),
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
        return (long)ReadDouble(element, name);
    }

    private static double ReadDouble(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Number)
        {
            return 0;
        }

        return value.TryGetDouble(out double number) && double.IsFinite(number) ? number : 0;
    }

    [GeneratedRegex(@"please sign in|authentication required|authentication failed", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LoginFailureText();

    [GeneratedRegex(@"weekly (usage )?(limit|quota)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WeeklyLimitText();

    [GeneratedRegex(@"(session|5[ -]?hour) (usage )?(limit|quota)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SessionLimitText();

    [GeneratedRegex(@"rate[ _-]?limit|usage limit|quota|too many requests", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsageLimitText();

    [GeneratedRegex(@"Resets in (?:(?<h>[0-9]{1,6})h)?(?:(?<m>[0-9]{1,6})m)?(?:(?<s>[0-9]{1,6})s)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ResetText();

    /// <summary>What the reader collects over the JSON lines of one run.</summary>
    private sealed class Reply
    {
        public int EventCount { get; private set; }

        public string? SessionId { get; private set; }

        public JsonElement? Result { get; private set; }

        public List<string> DeniedActions { get; } = [];

        public List<DeniedCall> DeniedCalls { get; } = [];

        public void Add(JsonElement root)
        {
            EventCount++;
            SessionId ??= ReadString(root, "conversation_id");
            string? name = ReadString(root, "event");
            if (name is null)
            {
                return;
            }

            JsonElement body = ReadObject(root, name);
            switch (name)
            {
                case "step_update":
                    AddStep(body);
                    break;
                case "result":
                    AddResult(body);
                    break;
            }
        }

        private void AddResult(JsonElement body)
        {
            Result = body;
            DeniedActions.Clear();
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("denied_actions", out JsonElement actions) || actions.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (JsonElement action in actions.EnumerateArray())
            {
                string kind = ReadString(action, "action") ?? string.Empty;
                string display = ReadString(action, "display_name") ?? string.Empty;
                DeniedActions.Add(display.Length > 0 ? $"{kind} ({display})" : kind);
            }
        }

        private void AddStep(JsonElement step)
        {
            SessionId ??= ReadString(step, "conversation_id");
            JsonElement info = ReadObject(step, "tool_info");
            string? message = ReadString(ReadObject(info, "error"), "message");
            if (ReadString(step, "state") != "ERROR" || ReadString(step, "step_type") != "tool" || message is null || !message.StartsWith(PermissionDeniedPrefix, StringComparison.Ordinal))
            {
                return;
            }

            DeniedCalls.Add(new DeniedCall(ReadString(step, "tool_name") ?? ReadString(info, "name") ?? string.Empty, DescribeCall(ReadObject(info, "parameters"))));
        }

        private static string DescribeCall(JsonElement parameters)
        {
            if (ReadString(parameters, "CommandLine") is string commandLine)
            {
                return commandLine;
            }

            if (ReadString(parameters, "Path") is string path)
            {
                return path;
            }

            if (ReadString(parameters, "ServerName") is string server && ReadString(parameters, "ToolName") is string tool)
            {
                return $"{server}/{tool}";
            }

            return parameters.ValueKind == JsonValueKind.Object ? parameters.GetRawText() : string.Empty;
        }
    }
}
