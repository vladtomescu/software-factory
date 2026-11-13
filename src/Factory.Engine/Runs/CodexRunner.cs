using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Factory.Engine.Processes;

namespace Factory.Engine.Runs;

/// <summary>The only class that starts Codex CLI (<c>codex exec</c>), so a change in how Codex is started touches one place.</summary>
/// <remarks>
/// Codex has no command allow-list, so a Codex run is limited on writes only (the Commander's decision of 2026-11-13): its <c>workspace-write</c> sandbox keeps writes inside the worktree (<c>-C</c>), the job folder and the folders of the role's other Write and Edit rules (<c>--add-dir</c>). <c>Bash(prefix)</c> allow rules are not enforced, and every command runs.
/// A deny rule Codex cannot enforce, a role MCP file (Codex exec did not show <c>-c mcp_servers</c> servers to the model) and a role settings file refuse the start. Command deny rules would need execpolicy rules in the user's own <c>~/.codex/rules</c>, which the factory does not write, so they refuse the start too.
/// The paths go to Codex with subst drives resolved, because the sandbox refuses every call under a subst root. pwsh 7's folder goes first on the child's PATH, because the Store alias of pwsh fails in the sandbox. The child gets no <c>CODEX*</c> or <c>OPENAI*</c> variable and no provider key (<see cref="RunRules.IsRemovedVariable"/>), so it uses the stored login, and its stdin is closed.
/// </remarks>
public sealed class CodexRunner : IAgentRunner
{
    /// <summary>The runner's name in <c>client.json</c> and in its tool note file name.</summary>
    public const string RunnerName = "codex";

    /// <summary>Below the Windows limit of 32767 characters, with room for the quoting.</summary>
    private const int MaxCommandLineLength = 30_000;

    private const string CodexScript = "node_modules/@openai/codex/bin/codex.js";
    private const string StoreAppsFolder = "WindowsApps";
    private const string SubstPrefix = @"\??\";

    private static readonly string[] RemovedVariablePrefixes = ["CODEX", "OPENAI"];

    private readonly string _codexPath;
    private readonly string _toolNoteFile;

    /// <param name="codexPath">The codex executable, its npm <c>codex.cmd</c> or its <c>codex.js</c>. A bare name is looked up on PATH.</param>
    /// <param name="toolNoteFile">The Codex tool note. Null takes <c>agents/tools-codex.md</c> next to the program.</param>
    public CodexRunner(string codexPath = "codex", string? toolNoteFile = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(codexPath);
        _codexPath = codexPath;
        _toolNoteFile = toolNoteFile ?? RolePrompt.DefaultToolNoteFile(RunnerName);
    }

    public async Task<RunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        AgentRunRequest real = ToRealPaths(request);
        string roleText;
        try
        {
            roleText = RolePrompt.Compose(real, _toolNoteFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StartFailed($"Could not read the Codex tool note {_toolNoteFile}: {ex.Message}");
        }

        IReadOnlyList<string> arguments = BuildArguments(real, roleText);
        (string fileName, string[] launchArguments) = ResolveLaunch(_codexPath, Environment.GetEnvironmentVariable("PATH"));
        int length = fileName.Length + launchArguments.Concat(arguments).Sum(argument => argument.Length + 3);
        if (length > MaxCommandLineLength)
        {
            return StartFailed($"The Codex command line would be {length} characters, above the limit of {MaxCommandLineLength}. Shorten the role prompt or the client's addition.");
        }

        ProcessStartInfo startInfo = new(fileName) { WorkingDirectory = real.ClientRoot };
        foreach (string argument in launchArguments.Concat(arguments))
        {
            startInfo.ArgumentList.Add(argument);
        }

        PrepareEnvironment(startInfo.Environment);

        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(request.TimeLimit);

        ChildProcessResult child = await ChildProcess.RunAsync(startInfo, killOnClose: true, limit.Token);
        if (child.StartFailure is not null)
        {
            return StartFailed(child.StartFailure);
        }

        if (child.WasKilled)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return TimedOut(request.TimeLimit);
        }

        return CodexReplyReader.Read(child.ExitCode, Encoding.UTF8.GetString(child.Stdout), Encoding.UTF8.GetString(child.Stderr));
    }

    /// <summary>Builds the <c>codex exec</c> arguments for a request whose paths are already real. Throws <see cref="ArgumentException"/> for a rule, an MCP file or a settings file Codex cannot honour.</summary>
    /// <param name="request">The run, with real paths (see <see cref="ToRealPaths"/>).</param>
    /// <param name="roleText">The role prompt, which goes in as the developer instructions.</param>
    public static IReadOnlyList<string> BuildArguments(AgentRunRequest request, string roleText)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Model);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorktreeFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.JobFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleText);
        if (request.McpConfigFile is not null)
        {
            throw new ArgumentException($"The role's MCP server file {request.McpConfigFile} is refused. Codex exec did not show servers given on its command line to the model, so the run would miss them.", nameof(request));
        }

        if (request.SettingsFile is not null)
        {
            throw new ArgumentException($"The role's settings file {request.SettingsFile} is refused. Codex cannot apply a Claude settings file.", nameof(request));
        }

        IReadOnlyList<string> rules = RunRules.ResolveAllowList(request);
        RunRules.CheckDenyRules(request, FindDenyProblem);

        List<string> arguments =
        [
            "exec",
            "--json",
            "--skip-git-repo-check",
            "--ignore-user-config",
            "--ephemeral",
            "-m",
            request.Model,
            "-c",
            "approval_policy=\"never\"",
            "--sandbox",
            "workspace-write",
            "-c",
            "windows.sandbox=\"unelevated\"",
            "-c",
            "developer_instructions=" + ToTomlString(roleText),
            "-C",
            request.WorktreeFolder,
            "--add-dir",
            request.JobFolder,
        ];
        foreach (string folder in FindExtraWritableFolders(request, rules))
        {
            arguments.Add("--add-dir");
            arguments.Add(folder);
        }

        arguments.Add(RolePrompt.BuildTaskPrompt(request));

        return arguments;
    }

    /// <summary>Returns why Codex cannot enforce a deny rule, or null. Codex loads no MCP server of the user or the role, so only a deny rule on another server's tool holds.</summary>
    public static string? FindDenyProblem(string rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        string trimmed = rule.Trim();
        if (trimmed.StartsWith("mcp__codex_apps", StringComparison.OrdinalIgnoreCase))
        {
            return "Codex always loads its built-in codex_apps tools and has no way to deny one.";
        }

        if (trimmed.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        bool isCommandRule = trimmed.StartsWith("Bash", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("PowerShell", StringComparison.OrdinalIgnoreCase);

        return isCommandRule
            ? "Codex enforces a command deny rule only as an execpolicy rule in the user's own ~/.codex/rules folder, which the factory does not write to."
            : "Codex's sandbox limits writes to whole folders and cannot deny a tool or a path.";
    }

    /// <summary>Returns the folders of the Write and Edit rules that lie outside the worktree and the job folder: the part of the path before its first wildcard, or the parent folder of a plain file path.</summary>
    public static IReadOnlyList<string> FindExtraWritableFolders(AgentRunRequest request, IReadOnlyList<string> resolvedRules)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(resolvedRules);
        List<string> folders = [];
        foreach (string rule in resolvedRules)
        {
            string? path = ReadWritePath(rule);
            if (path is null)
            {
                continue;
            }

            string[] segments = path.Split('/');
            int wildcard = Array.FindIndex(segments, segment => segment.Contains('*') || segment.Contains('?'));
            string folder = wildcard >= 0 ? string.Join('/', segments[..wildcard]) : string.Join('/', segments[..^1]);
            string full = ToRealPath(Path.GetFullPath(Path.IsPathRooted(folder) ? folder : Path.Combine(request.ClientRoot, folder)));
            if (!IsInside(full, request.WorktreeFolder) && !IsInside(full, request.JobFolder) && !folders.Contains(full, StringComparer.OrdinalIgnoreCase))
            {
                folders.Add(full);
            }
        }

        return folders;
    }

    /// <summary>Returns the request with its client root, worktree and job folder on real drives.</summary>
    public static AgentRunRequest ToRealPaths(AgentRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return request with
        {
            ClientRoot = ToRealPath(request.ClientRoot),
            WorktreeFolder = ToRealPath(request.WorktreeFolder),
            JobFolder = ToRealPath(request.JobFolder),
        };
    }

    /// <summary>Returns a path with a subst drive replaced by the folder it points to. Any other path stays as it is.</summary>
    /// <param name="path">The path.</param>
    /// <param name="driveTarget">Returns the device target of a drive such as <c>W:</c>. Null asks Windows.</param>
    public static string ToRealPath(string path, Func<string, string?>? driveTarget = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length < 2 || path[1] != ':' || !char.IsAsciiLetter(path[0]))
        {
            return path;
        }

        string? target = (driveTarget ?? QueryDriveTarget)(path[..2]);
        if (target is null || !target.StartsWith(SubstPrefix, StringComparison.Ordinal))
        {
            return path;
        }

        return ToRealPath(target[SubstPrefix.Length..].TrimEnd('\\') + path[2..], driveTarget);
    }

    /// <summary>Returns a TOML basic string, so the role text survives Codex's <c>-c key=value</c> parsing.</summary>
    public static string ToTomlString(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        StringBuilder toml = new("\"");
        foreach (char character in text)
        {
            toml.Append(character switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                < ' ' or '\u007f' => "\\u" + ((int)character).ToString("X4", CultureInfo.InvariantCulture),
                _ => character.ToString(),
            });
        }

        return toml.Append('"').ToString();
    }

    /// <summary>Returns the program and the first arguments that start Codex. An npm <c>codex.cmd</c> goes through node and <c>codex.js</c>, because cmd.exe would break arguments that hold line breaks or quotes.</summary>
    public static (string FileName, string[] Arguments) ResolveLaunch(string codexPath, string? pathVariable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(codexPath);
        string resolved = codexPath;
        if (!codexPath.Contains('/') && !codexPath.Contains('\\') && !Path.HasExtension(codexPath))
        {
            resolved = FindOnPath(codexPath + ".exe", pathVariable) ?? FindOnPath(codexPath + ".cmd", pathVariable) ?? codexPath;
        }

        if (resolved.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            resolved = Path.Combine(Path.GetDirectoryName(resolved) ?? string.Empty, CodexScript);
        }

        return resolved.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ? ("node", [resolved]) : (resolved, []);
    }

    /// <summary>Returns the folder of pwsh 7: the first PATH folder with a pwsh.exe outside the Store apps, else the default install folder when it holds one.</summary>
    public static string? FindPowerShellFolder(string? pathVariable)
    {
        string? onPath = (pathVariable ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(folder => !folder.Contains(StoreAppsFolder, StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(folder, "pwsh.exe")));
        if (onPath is not null)
        {
            return onPath;
        }

        string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7");

        return File.Exists(Path.Combine(installed, "pwsh.exe")) ? installed : null;
    }

    /// <summary>Removes the <c>CODEX*</c> and <c>OPENAI*</c> variables and every variable <see cref="RunRules.IsRemovedVariable"/> names, and puts pwsh 7's folder first on PATH.</summary>
    public static void PrepareEnvironment(IDictionary<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        List<string> removed = environment.Keys
            .Where(name => RunRules.IsRemovedVariable(name) || RemovedVariablePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        foreach (string name in removed)
        {
            environment.Remove(name);
        }

        string pathName = environment.Keys.FirstOrDefault(name => name.Equals("PATH", StringComparison.OrdinalIgnoreCase)) ?? "PATH";
        environment.TryGetValue(pathName, out string? path);
        string? powerShellFolder = FindPowerShellFolder(path);
        if (powerShellFolder is not null)
        {
            environment[pathName] = string.IsNullOrEmpty(path) ? powerShellFolder : powerShellFolder + Path.PathSeparator + path;
        }
    }

    private static string? ReadWritePath(string rule)
    {
        int open = rule.IndexOf('(');
        if (open < 0 || !rule.EndsWith(')'))
        {
            return null;
        }

        string tool = rule[..open].Trim();
        bool isWrite = tool.Equals("Write", StringComparison.OrdinalIgnoreCase) || tool.Equals("Edit", StringComparison.OrdinalIgnoreCase);

        return isWrite ? rule[(open + 1)..^1].Trim().Replace('\\', '/') : null;
    }

    private static bool IsInside(string path, string folder)
    {
        string normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string normalizedFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

        return normalizedPath.Equals(normalizedFolder, StringComparison.OrdinalIgnoreCase)
            || normalizedPath.StartsWith(normalizedFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string? FindOnPath(string fileName, string? pathVariable)
    {
        return (pathVariable ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(folder => Path.Combine(folder, fileName))
            .FirstOrDefault(File.Exists);
    }

    private static string? QueryDriveTarget(string drive)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        char[] buffer = new char[1024];
        uint length = QueryDosDevice(drive, buffer, (uint)buffer.Length);

        return length == 0 ? null : new string(buffer, 0, (int)length).Split('\0')[0];
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint QueryDosDevice(string lpDeviceName, [Out] char[] lpTargetPath, uint ucchMax);

    private static RunResult StartFailed(string message)
    {
        return new RunResult { Outcome = RunOutcome.Failed, ExitCode = -1, Message = message };
    }

    private static RunResult TimedOut(TimeSpan limit)
    {
        return new RunResult
        {
            Outcome = RunOutcome.Failed,
            ExitCode = -1,
            Message = $"The run passed its time limit of {limit.TotalMinutes:0.##} minutes and was ended with its child processes.",
        };
    }
}
