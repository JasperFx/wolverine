using Shouldly;
using Xunit;

namespace Wolverine.Pulsar.Tests;

/// <summary>
/// GH-7065. LocalGate runs this project on several lanes, each on a Pulsar broker of its own, and hands each lane's
/// workers its broker through WOLVERINE_PULSAR / WOLVERINE_PULSAR_HTTP, which <see cref="PulsarContainerFixture"/>
/// reads. A test that names the compose broker again still passes in CI and on one lane, because a broker answers
/// there, and then quietly shares it with every other lane. This catches it at the source.
/// </summary>
public class pulsar_lane_brokers_are_used_everywhere
{
    // The files that may name the compose broker: the fixture that defines the fallback, this one, the ones that only
    // build options and assert on the address, and the documentation samples, which no test runs
    private static readonly string[] Allowed =
    [
        "PulsarContainerFixture.cs",
        "pulsar_lane_brokers_are_used_everywhere.cs",
        "PulsarNamedBrokerTests.cs",
        "DocumentationSamples.cs"
    ];

    [Fact]
    public void no_test_names_the_compose_broker()
    {
        var offences = new List<string>();

        foreach (var file in sourceFiles())
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                // A comment or a doc sample's prose connects to nothing
                if (lines[i].TrimStart().StartsWith("//")) continue;

                if (lines[i].Contains("\"pulsar://localhost:6650\"") || lines[i].Contains("\"http://localhost:8080\""))
                {
                    offences.Add($"{Path.GetRelativePath(projectDirectory(), file)}:{i + 1}: {lines[i].Trim()}");
                }
            }
        }

        offences.ShouldBeEmpty(
            "These reach the compose broker even when the gate gave this lane a broker of its own; use " +
            "PulsarContainerFixture.ServiceUrl / HttpServiceUrl (GH-7065):" + Environment.NewLine +
            string.Join(Environment.NewLine, offences));
    }

    private static string projectDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Wolverine.Pulsar.Tests.csproj")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ??
               throw new DirectoryNotFoundException(
                   $"Wolverine.Pulsar.Tests.csproj is not above {AppContext.BaseDirectory}; this test reads the project's sources.");
    }

    private static IEnumerable<string> sourceFiles()
    {
        var separator = Path.DirectorySeparatorChar;

        return Directory.EnumerateFiles(projectDirectory(), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{separator}bin{separator}") && !file.Contains($"{separator}obj{separator}"))
            .Where(file => !Allowed.Contains(Path.GetFileName(file)));
    }
}
