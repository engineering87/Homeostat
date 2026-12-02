using System.Text.Json;
using System.Text.RegularExpressions;

namespace Homeostat.Tests;

/// <summary>
/// The command-line tool is a .NET tool: its package contains the libraries it runs with, whose licenses must go with
/// them. Its third-party notices must name exactly the libraries it ships, also after a dependency update.
/// </summary>
public partial class ThirdPartyNoticesTests
{
    [Fact]
    public void The_cli_tool_names_exactly_the_libraries_it_ships_in_its_third_party_notices()
    {
        var deps = Path.Combine(Repository.Root, "src", "Homeostat.Cli", "bin", Repository.Configuration, "net10.0", "Homeostat.Cli.deps.json");
        using var json = JsonDocument.Parse(File.ReadAllText(deps));
        var shipped = json.RootElement.GetProperty("libraries").EnumerateObject()
            .Where(library => library.Value.GetProperty("type").GetString() == "package")
            .Select(library => library.Name[..library.Name.IndexOf('/', StringComparison.Ordinal)])
            .ToHashSet(StringComparer.Ordinal);

        var notices = File.ReadAllText(Path.Combine(Repository.Root, "src", "Homeostat.Cli", "THIRD-PARTY-NOTICES.txt"));
        var listed = PackageLines().Matches(notices).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

        Assert.NotEmpty(shipped);
        Assert.True(shipped.SetEquals(listed),
            "src/Homeostat.Cli/THIRD-PARTY-NOTICES.txt must list the packages the tool ships. "
            + $"Missing: {string.Join(", ", shipped.Except(listed).Order(StringComparer.Ordinal))}. "
            + $"Not shipped: {string.Join(", ", listed.Except(shipped).Order(StringComparer.Ordinal))}.");
    }

    // A package of a "Packages:" list: indented by two spaces, alone on its line.
    [GeneratedRegex(@"^  ([A-Za-z0-9][A-Za-z0-9.]*)\r?$", RegexOptions.Multiline)]
    private static partial Regex PackageLines();
}
