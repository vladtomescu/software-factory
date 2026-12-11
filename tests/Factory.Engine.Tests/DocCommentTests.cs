using Xunit;

namespace Factory.Engine.Tests;

public sealed class DocCommentTests
{
    private static readonly char[] SentenceEnds = ['.', ':', '!', '?', '>'];

    [Fact]
    public void DocComments_InSourceAndTests_SplitNoSentenceAcrossLines()
    {
        string root = TestRepo.FindRoot();
        List<string> splits = [];
        foreach (string file in new[] { "src", "tests" }.SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories)).Where(IsSourceFile))
        {
            string[] lines = File.ReadAllLines(file);
            splits.AddRange(Enumerable.Range(0, lines.Length - 1).Where(index => IsSplitSentence(lines[index], lines[index + 1])).Select(index => $"{Path.GetRelativePath(root, file)}:{index + 1}"));
        }

        Assert.True(splits.Count == 0, $"A doc comment splits a sentence across lines. Put each tag's text on one line. {string.Join(", ", splits)}");
    }

    [Theory]
    [InlineData("/// <summary>Reads the reply and", "/// returns the result.</summary>", true)]
    [InlineData("/// <remarks>", "/// The reader takes the last event.", false)]
    [InlineData("/// The reader takes the last event.", "/// A refused call is a step.", false)]
    [InlineData("/// <summary>Reads the reply.</summary>", "/// <param name=\"reply\">The reply.</param>", false)]
    [InlineData("/// <summary>Reads the reply.</summary>", "public static void Read()", false)]
    public void IsSplitSentence_TwoLines_FindsOnlyATextLineThatGoesOn(string line, string next, bool expected)
    {
        Assert.Equal(expected, IsSplitSentence(line, next));
    }

    private static bool IsSourceFile(string file)
    {
        string[] parts = file.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        return !parts.Contains("bin") && !parts.Contains("obj");
    }

    private static bool IsSplitSentence(string line, string next)
    {
        string text = line.Trim();
        string nextText = next.Trim();
        if (!text.StartsWith("///", StringComparison.Ordinal) || !nextText.StartsWith("///", StringComparison.Ordinal))
        {
            return false;
        }

        string words = text[3..].Trim();

        return words.Length > 0 && !SentenceEnds.Contains(words[^1]) && !nextText[3..].TrimStart().StartsWith('<');
    }
}
