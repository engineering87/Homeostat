namespace Homeostat.Tests;

/// <summary>The files of the repository the tests run from, for the tests that check them against the code.</summary>
internal static class Repository
{
    /// <summary>The repository root: the directory of <c>Homeostat.slnx</c>, above the test assembly.</summary>
    public static string Root { get; } = FindRoot();

    /// <summary>The build configuration of the test run (<c>Debug</c> or <c>Release</c>), to find other projects' outputs.</summary>
    public static string Configuration { get; } =
        AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ? "Debug" : "Release";

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Homeostat.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("The repository root (Homeostat.slnx) was not found above " + AppContext.BaseDirectory);
    }
}
