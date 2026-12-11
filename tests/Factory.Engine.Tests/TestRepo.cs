namespace Factory.Engine.Tests;

/// <summary>Finds folders of the repo that the tests read.</summary>
internal static class TestRepo
{
    /// <summary>Returns the text-file client folder of the repo, found by walking up from the test output to the solution file.</summary>
    public static string FindClientFolder()
    {
        return Path.Combine(FindRoot(), "clients", "textfile");
    }

    /// <summary>Returns the repo root, found by walking up from the test output to the solution file.</summary>
    public static string FindRoot()
    {
        DirectoryInfo? folder = new(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "SoftwareFactory.slnx")))
        {
            folder = folder.Parent;
        }

        return folder?.FullName ?? throw new InvalidOperationException("Repo root not found.");
    }
}
