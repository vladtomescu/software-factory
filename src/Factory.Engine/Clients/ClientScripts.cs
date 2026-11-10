using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Factory.Engine.Processes;

namespace Factory.Engine.Clients;

/// <summary>How the engine reads a script's exit code.</summary>
public enum ScriptOutcome
{
    /// <summary>Exit code 0.</summary>
    Success,

    /// <summary>Exit code 1: the work failed, for example a failed check or a merge conflict.</summary>
    Failure,

    /// <summary>Exit code 2, or any other code: the environment failed, so the job is not at fault.</summary>
    EnvironmentFailure,
}

/// <summary>What <c>deliver.ps1</c> is asked to do.</summary>
public enum DeliverStep
{
    Sync,
    Publish,

    /// <summary>Fetches the commits that came into the job branch from outside the factory into the worktree.</summary>
    Take,
}

/// <summary>The result of one script call. <see cref="Json"/> is the parsed stdout, or null when stdout is empty, not JSON or not UTF-8; <see cref="JsonError"/> then names the problem. <see cref="WasKilled"/> is true when the time limit ended the script, so no cleanup inside the script ran.</summary>
public sealed record ScriptResult(int ExitCode, ScriptOutcome Outcome, string Stdout, string Stderr, JsonElement? Json, string? JsonError, bool WasKilled = false);

/// <summary>Calls the client scripts with <c>pwsh -NoProfile -File</c>. Scripts print JSON on stdout and errors on stderr, and each sets <c>[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)</c> first, because pwsh otherwise writes redirected output in the console code page. A script that does not start, or that passes its time limit, returns <see cref="ScriptOutcome.EnvironmentFailure"/>.</summary>
public sealed class ClientScripts
{
    private const int NoExitCode = -1;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly ClientConfig _config;
    private readonly string _pwsh;

    private TimeSpan ScriptLimit => TimeSpan.FromMinutes(_config.ScriptTimeLimitMinutes);

    public ClientScripts(ClientConfig config, string pwshPath = "pwsh")
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(pwshPath);
        _config = config;
        _pwsh = pwshPath;
    }

    /// <summary>Lists tickets, or returns the one ticket at <paramref name="url"/>.</summary>
    public Task<ScriptResult> TicketsAsync(string? url, CancellationToken cancellationToken = default)
    {
        List<string> arguments = [];
        if (url is not null)
        {
            arguments.AddRange(["-Url", url]);
        }

        return RunScriptAsync("tickets.ps1", arguments, cancellationToken);
    }

    public Task<ScriptResult> PrepareAsync(string jobFolder, CancellationToken cancellationToken = default)
    {
        return RunScriptAsync("prepare.ps1", ["-JobFolder", jobFolder], cancellationToken);
    }

    public Task<ScriptResult> ChecksAsync(string jobFolder, CancellationToken cancellationToken = default)
    {
        return RunScriptAsync("checks.ps1", ["-JobFolder", jobFolder], cancellationToken);
    }

    public Task<ScriptResult> DeliverAsync(string jobFolder, DeliverStep step, CancellationToken cancellationToken = default)
    {
        return RunScriptAsync("deliver.ps1", ["-JobFolder", jobFolder, "-Step", step.ToString()], cancellationToken);
    }

    public Task<ScriptResult> ChangeStateAsync(string jobFolder, CancellationToken cancellationToken = default)
    {
        return RunScriptAsync("change-state.ps1", ["-JobFolder", jobFolder], cancellationToken);
    }

    public Task<ScriptResult> CleanupAsync(string jobFolder, CancellationToken cancellationToken = default)
    {
        return RunScriptAsync("cleanup.ps1", ["-JobFolder", jobFolder], cancellationToken);
    }

    /// <summary>Runs a panel's collect script. It takes no job folder, and it has the panel's time limit.</summary>
    public Task<ScriptResult> CollectPanelAsync(PanelConfig panel, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(panel);

        return RunAsync(_config.ResolveScript(panel.CollectScript), [], killOnClose: true, TimeSpan.FromMinutes(panel.TimeLimitMinutes), cancellationToken);
    }

    /// <summary>Runs the start or stop script of a job action for one job. A server the start script leaves behind keeps running after the script exits.</summary>
    public Task<ScriptResult> RunJobActionAsync(JobActionConfig action, bool start, string jobFolder, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        return RunAsync(_config.ResolveScript(start ? action.StartScript : action.StopScript), ["-JobFolder", jobFolder], killOnClose: false, ScriptLimit, cancellationToken);
    }

    /// <summary>Runs the client's merge script for one job, on his Merge click.</summary>
    /// <exception cref="InvalidOperationException">The client config names no merge script.</exception>
    public Task<ScriptResult> MergeAsync(string jobFolder, CancellationToken cancellationToken = default)
    {
        string script = _config.MergeScript ?? throw new InvalidOperationException("The client config names no merge script, so the board cannot merge. Run the command in the State box yourself.");

        return RunAsync(_config.ResolveScript(script), ["-JobFolder", jobFolder], killOnClose: true, ScriptLimit, cancellationToken);
    }

    /// <summary>Runs the client's release script for one merged job. It only reads, and the engine calls it on a slow interval.</summary>
    /// <exception cref="InvalidOperationException">The client config names no release script.</exception>
    public Task<ScriptResult> ReleaseStateAsync(string jobFolder, CancellationToken cancellationToken = default)
    {
        string script = _config.ReleaseScript ?? throw new InvalidOperationException("The client config names no release script.");

        return RunAsync(_config.ResolveScript(script), ["-JobFolder", jobFolder], killOnClose: true, ScriptLimit, cancellationToken);
    }

    private Task<ScriptResult> RunScriptAsync(string scriptName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        return RunAsync(Path.Combine(_config.ScriptsFolder, scriptName), arguments, killOnClose: true, ScriptLimit, cancellationToken);
    }

    /// <summary>Runs one script inside its own job object. Cancellation kills the script and all its descendants, then throws. The time limit kills them too, and the job is not at fault.</summary>
    private async Task<ScriptResult> RunAsync(string scriptPath, IReadOnlyList<string> arguments, bool killOnClose, TimeSpan timeLimit, CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = new(_pwsh) { WorkingDirectory = _config.ClientFolder };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(scriptPath);
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeLimit);

        ChildProcessResult child = await ChildProcess.RunAsync(startInfo, killOnClose, limit.Token);
        if (child.StartFailure is not null)
        {
            return new ScriptResult(NoExitCode, ScriptOutcome.EnvironmentFailure, string.Empty, child.StartFailure, null, null);
        }

        if (child.WasKilled)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string message = $"The script {Path.GetFileName(scriptPath)} passed its time limit of {timeLimit.TotalMinutes:0.##} minutes and was ended with its child processes.";

            return new ScriptResult(NoExitCode, ScriptOutcome.EnvironmentFailure, string.Empty, message, null, null, WasKilled: true);
        }

        return BuildResult(child);
    }

    private static ScriptResult BuildResult(ChildProcessResult child)
    {
        ScriptOutcome outcome = child.ExitCode switch
        {
            0 => ScriptOutcome.Success,
            1 => ScriptOutcome.Failure,
            _ => ScriptOutcome.EnvironmentFailure,
        };

        string stderr = Encoding.UTF8.GetString(child.Stderr);
        string stdout;
        try
        {
            stdout = StrictUtf8.GetString(child.Stdout);
        }
        catch (DecoderFallbackException ex)
        {
            string problem = $"The script's stdout is not valid UTF-8 at byte {ex.Index}. A client script must set [Console]::OutputEncoding to UTF-8 without a byte order mark first.";

            return new ScriptResult(child.ExitCode, outcome, Encoding.UTF8.GetString(child.Stdout), stderr, null, problem);
        }

        JsonElement? json = null;
        string? jsonError = null;
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(stdout);
                json = document.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                jsonError = ex.Message;
            }
        }

        return new ScriptResult(child.ExitCode, outcome, stdout, stderr, json, jsonError);
    }
}
