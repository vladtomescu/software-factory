using System.Text.RegularExpressions;
using Factory.Engine.Processes;

namespace Factory.Engine.Runs;

/// <summary>Builds the text every runner sends: the task prompt, and the role prompt with the runner's tool note parts in place.</summary>
/// <remarks>The common role prompts name no tool of any runner. Where a prompt needs one, it holds <c>{tools:&lt;part&gt;}</c>, and the runner's tool note <c>agents/tools-&lt;runner&gt;.md</c> gives that part under a <c>## &lt;part&gt;</c> heading. Each part is one line, so a part never changes the line endings of the prompt it goes into.</remarks>
public static partial class RolePrompt
{
    private const string PartHeading = "## ";
    private const string ProjectRulesHeading = "## Project rules";
    private const char ByteOrderMark = '\uFEFF';

    private static readonly string[] ProjectRulesFiles = ["AGENTS.md", "CLAUDE.md"];

    /// <summary>Returns the tool note file of a runner, in the <c>agents</c> folder next to the program.</summary>
    public static string DefaultToolNoteFile(string runnerName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runnerName);

        return Path.Combine(AppContext.BaseDirectory, "agents", $"tools-{runnerName}.md");
    }

    /// <summary>Returns the prompt of the run: where the job folder and the worktree are, and the run's task note.</summary>
    public static string BuildTaskPrompt(AgentRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        string prompt = $"Do the work your role prompt describes. Job folder: {request.JobFolder}. Worktree: {request.WorktreeFolder}.";

        return request.TaskNote is null ? prompt : prompt + " " + request.TaskNote;
    }

    /// <summary>Returns the role prompt of the run: the common prompt with the tool note parts in place, then the client's text. The tool note is read only when the common prompt names a part.</summary>
    /// <exception cref="IOException">The tool note cannot be read.</exception>
    /// <exception cref="InvalidOperationException">The common prompt names a part the tool note does not give.</exception>
    public static string Compose(AgentRunRequest request, string toolNoteFile)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(toolNoteFile);
        string common = PartMarker().IsMatch(request.CommonPrompt)
            ? ApplyToolNote(request.CommonPrompt, File.ReadAllText(toolNoteFile), toolNoteFile)
            : request.CommonPrompt;

        return string.IsNullOrWhiteSpace(request.ClientAddition)
            ? common
            : common.TrimEnd() + "\n\n" + request.ClientAddition.Trim();
    }

    /// <summary>Returns the prompt with the text of <c>AGENTS.md</c> at the repo root under a <c>## Project rules</c> heading, or of <c>CLAUDE.md</c> when <c>AGENTS.md</c> holds no text. With a target branch it reads both files where the job's branch left the target, so the job's own edits never count. Without one it reads the worktree as it stands.</summary>
    /// <returns>The prompt, unchanged when there is no rules text or no worktree folder. On a git failure the error says why, and the run must not start.</returns>
    /// <exception cref="IOException">A rules file in the worktree cannot be read.</exception>
    public static async Task<(string Prompt, string? Error)> AppendProjectRulesAsync(string prompt, string worktreeFolder, string? targetBranch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreeFolder);
        if (!Directory.Exists(worktreeFolder))
        {
            return (prompt, null);
        }

        (string? fileName, string rules, string? error) = targetBranch is null
            ? ReadWorktreeRules(worktreeFolder)
            : await ReadTargetRulesAsync(worktreeFolder, targetBranch, cancellationToken);
        if (error is not null)
        {
            return (prompt, $"Could not read the project rules from the target branch {targetBranch}: {error}");
        }

        if (fileName is null)
        {
            return (prompt, null);
        }

        string source = targetBranch is null ? $"the worktree's {fileName}" : $"{fileName} from the target branch";

        return ($"{prompt.TrimEnd()}\n\n{ProjectRulesHeading}\n\nThe rest of this prompt is {source}. Follow its rules.\n\n{rules.Trim()}", null);
    }

    /// <summary>Returns the first rules file in the worktree that holds text, or no file name when none does.</summary>
    private static (string? FileName, string Rules, string? Error) ReadWorktreeRules(string worktreeFolder)
    {
        foreach (string fileName in ProjectRulesFiles)
        {
            string path = Path.Combine(worktreeFolder, fileName);
            string rules = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
            if (!string.IsNullOrWhiteSpace(rules))
            {
                return (fileName, rules, null);
            }
        }

        return (null, string.Empty, null);
    }

    /// <summary>Returns the first rules file that holds text at the merge base of the target and <c>HEAD</c>, or no file name when none does.</summary>
    private static async Task<(string? FileName, string Rules, string? Error)> ReadTargetRulesAsync(string worktreeFolder, string targetBranch, CancellationToken cancellationToken)
    {
        (string mergeBase, string? baseError) = await Git.ReadMergeBaseAsync(worktreeFolder, targetBranch, cancellationToken);
        if (baseError is not null)
        {
            return (null, string.Empty, baseError);
        }

        foreach (string fileName in ProjectRulesFiles)
        {
            (string rules, string? error) = await ReadCommitFileAsync(worktreeFolder, mergeBase, fileName, cancellationToken);
            if (error is not null)
            {
                return (null, string.Empty, error);
            }

            if (!string.IsNullOrWhiteSpace(rules))
            {
                return (fileName, rules, null);
            }
        }

        return (null, string.Empty, null);
    }

    /// <summary>Returns the text of a file at the repo root of a commit. A commit without that file gives empty text and no error.</summary>
    private static async Task<(string Text, string? Error)> ReadCommitFileAsync(string worktreeFolder, string commit, string fileName, CancellationToken cancellationToken)
    {
        (string entry, string? listError) = await Git.RunAsync(worktreeFolder, ["ls-tree", "-z", commit, fileName], cancellationToken);
        if (listError is not null)
        {
            return (string.Empty, listError);
        }

        // An entry reads "<mode> <type> <object>\t<name>". No entry, or a folder of that name, means no file.
        if (entry.Split('\t')[0].Split(' ') is not [_, "blob", string blob])
        {
            return (string.Empty, null);
        }

        (string text, string? readError) = await Git.RunAsync(worktreeFolder, ["cat-file", "blob", blob], cancellationToken);

        // File.ReadAllText drops a byte order mark, and git output keeps it.
        return (text.TrimStart(ByteOrderMark), readError);
    }

    /// <summary>Replaces each <c>{tools:&lt;part&gt;}</c> in a prompt with that part of the tool note.</summary>
    /// <param name="prompt">The common role prompt.</param>
    /// <param name="toolNote">The text of the runner's tool note.</param>
    /// <param name="toolNoteName">The tool note's name for an error message.</param>
    /// <exception cref="InvalidOperationException">The prompt names a part the tool note does not give, or a part has more than one line.</exception>
    public static string ApplyToolNote(string prompt, string toolNote, string toolNoteName)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(toolNote);
        IReadOnlyDictionary<string, string> parts = ReadParts(toolNote, toolNoteName);

        return PartMarker().Replace(prompt, marker => parts.TryGetValue(marker.Groups[1].Value, out string? part)
            ? part
            : throw new InvalidOperationException($"The role prompt names the tool note part '{marker.Groups[1].Value}', which {toolNoteName} does not give."));
    }

    private static Dictionary<string, string> ReadParts(string toolNote, string toolNoteName)
    {
        Dictionary<string, List<string>> lines = new(StringComparer.Ordinal);
        List<string>? current = null;
        foreach (string line in toolNote.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith(PartHeading, StringComparison.Ordinal))
            {
                current = [];
                lines[line[PartHeading.Length..].Trim()] = current;
            }
            else if (current is not null && !string.IsNullOrWhiteSpace(line))
            {
                current.Add(line.Trim());
            }
        }

        Dictionary<string, string> parts = new(StringComparer.Ordinal);
        foreach ((string name, List<string> partLines) in lines)
        {
            if (partLines.Count != 1)
            {
                throw new InvalidOperationException($"The tool note part '{name}' in {toolNoteName} must be one line.");
            }

            parts[name] = partLines[0];
        }

        return parts;
    }

    [GeneratedRegex(@"\{tools:([a-z0-9-]+)\}")]
    private static partial Regex PartMarker();
}
