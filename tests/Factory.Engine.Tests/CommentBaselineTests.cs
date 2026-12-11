using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Factory.Engine.Tests;

/// <summary>Bans new code comments. The file <c>comment-baseline.json</c> in the repo root gives the comment count of each file that still holds comments, and a file it does not name must hold none.</summary>
/// <remarks>The count works line by line. It skips XML doc lines and PowerShell here-strings, drops each string that ends on its line, and counts every line that then holds a comment marker. JSDoc blocks and <c>#Requires</c> lines hold none.</remarks>
public sealed partial class CommentBaselineTests
{
    private const string BaselineFileName = "comment-baseline.json";
    private const string PowerShellExtension = ".ps1";
    private const string CSharpExtension = ".cs";

    private static readonly string[] CodeFolders = ["src", "tests", "clients", "scripts"];
    private static readonly string[] CodeExtensions = [CSharpExtension, PowerShellExtension, ".js", ".html"];
    private static readonly string[] OutputFolders = ["bin", "obj", "jobs", "panel-runs", "TestResults"];

    [Fact]
    public void Repo_EveryCodeFile_HoldsTheCommentCountOfTheBaseline()
    {
        string root = TestRepo.FindRoot();
        Dictionary<string, int> baseline = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(Path.Combine(root, BaselineFileName))) ?? [];
        Dictionary<string, List<int>> commentLines = [];
        foreach (string file in CodeFolders.SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root, folder), "*", SearchOption.AllDirectories)))
        {
            string path = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (CodeExtensions.Contains(Path.GetExtension(path)) && !path.Split('/').Intersect(OutputFolders).Any())
            {
                commentLines[path] = FindCommentLines(Path.GetExtension(path), File.ReadAllText(file));
            }
        }

        List<string> problems = [];
        foreach (string path in commentLines.Keys.Union(baseline.Keys).Order(StringComparer.Ordinal))
        {
            List<int> lines = commentLines.GetValueOrDefault(path) ?? [];
            int allowed = baseline.GetValueOrDefault(path);
            if (lines.Count > allowed)
            {
                problems.Add($"{path} holds comments on lines {string.Join(", ", lines)}, and the baseline allows {allowed}. This file gained a comment. Say it in the code, or record the decision in an ADR in docs/adr.");
            }
            else if (lines.Count < allowed)
            {
                problems.Add($"{path} holds {lines.Count} comments, and the baseline allows {allowed}. Lower the baseline for this file to {lines.Count} in {BaselineFileName}.");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Theory]
    [InlineData(".cs", "int count = 1; // why", 1)]
    [InlineData(".cs", "/* why */ int count = 1;", 1)]
    [InlineData(".cs", "/// <summary>Doc text with // inside.</summary>", 0)]
    [InlineData(".cs", "string rule = \"Read(//x/secrets/**)\";", 0)]
    [InlineData(".cs", "string address = $\"https://{host}/a\";", 0)]
    [InlineData(".js", "const count = 1;\n// why\n// more", 2)]
    [InlineData(".js", "/** JSDoc text. */", 0)]
    [InlineData(".js", "const scheme = /^https?:\\/\\//;", 0)]
    [InlineData(".js", "const key = `${job.id}/${job.round}`;", 0)]
    [InlineData(".html", "<!-- why -->", 1)]
    [InlineData(".html", ".part { border: 0; } /* why */", 1)]
    [InlineData(".ps1", "#Requires -Version 7", 0)]
    [InlineData(".ps1", "$count = 1 # why", 1)]
    [InlineData(".ps1", "<# why #>", 1)]
    [InlineData(".ps1", "$text = '# no comment'", 0)]
    [InlineData(".ps1", "$text = @'\n# A heading\n'@\n# why", 1)]
    public void FindCommentLines_CodeText_CountsOnlyTheCommentLines(string extension, string text, int expected)
    {
        Assert.Equal(expected, FindCommentLines(extension, text).Count);
    }

    private static List<int> FindCommentLines(string extension, string text)
    {
        bool isPowerShell = extension == PowerShellExtension;
        Regex oneLineString = isPowerShell ? PowerShellString() : CStyleString();
        Regex commentMarker = isPowerShell ? PowerShellComment() : CStyleComment();
        List<int> commentLines = [];
        bool isInHereString = false;
        string[] lines = text.Split('\n');
        for (int index = 0; index < lines.Length; index++)
        {
            string line = lines[index].Trim();
            if (isInHereString)
            {
                isInHereString = !line.StartsWith("'@", StringComparison.Ordinal) && !line.StartsWith("\"@", StringComparison.Ordinal);
                continue;
            }

            if (extension == CSharpExtension && line.StartsWith("///", StringComparison.Ordinal))
            {
                continue;
            }

            if (commentMarker.IsMatch(oneLineString.Replace(line, " ")))
            {
                commentLines.Add(index + 1);
            }

            isInHereString = isPowerShell && (line.EndsWith("@'", StringComparison.Ordinal) || line.EndsWith("@\"", StringComparison.Ordinal));
        }

        return commentLines;
    }

    [GeneratedRegex("""'(?:\\.|[^'\\])*'|"(?:\\.|[^"\\])*"|`[^`]*`""")]
    private static partial Regex CStyleString();

    [GeneratedRegex("""(?<![\w:/\\])//|(?<![\w/])/\*(?!\*)|<!--""")]
    private static partial Regex CStyleComment();

    [GeneratedRegex("""(?:'[^']*'|"(?:`.|[^"`])*")""")]
    private static partial Regex PowerShellString();

    [GeneratedRegex("""(?<!\S)#(?!Requires\b)|<#""", RegexOptions.IgnoreCase)]
    private static partial Regex PowerShellComment();
}
