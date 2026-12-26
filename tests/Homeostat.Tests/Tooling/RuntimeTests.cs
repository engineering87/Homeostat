namespace Homeostat.Tests;

/// <summary>
/// The .NET version the tests run on. Skipped unless HOMEOSTAT_TEST_RUNTIME is set to a major version: the CI
/// "dotnet-11" job sets it, so that it fails if its tests did not run on .NET 11.
/// </summary>
public class RuntimeTests
{
    [Fact]
    public void The_tests_run_on_the_version_of_dotnet_they_are_meant_for()
    {
        var expected = Environment.GetEnvironmentVariable("HOMEOSTAT_TEST_RUNTIME");
        Assert.SkipWhen(string.IsNullOrEmpty(expected), "HOMEOSTAT_TEST_RUNTIME is not set.");

        Assert.Equal(expected, Environment.Version.Major.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
