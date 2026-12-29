using Shouldly;
using Xunit;

namespace Wolverine.Nats.Tests;

/// <summary>
/// GH-7065. LocalGate runs this project on several lanes, each on a NATS server of its own, handed to the lane's
/// workers as NATS_URL, which <see cref="NatsTestHelpers.ResolveUrl"/> reads. A test that names the compose server
/// again still passes in CI and on one lane, because the compose server is there, and then quietly shares it with
/// every other lane: the failures it causes show up somewhere else, at random. This catches it at the source.
/// </summary>
public class nats_lane_brokers_are_used_everywhere
{
    // The files that may name the compose server: the helper that defines the fallback, this one, the ones that only
    // build options (or stubbed hosts) and assert on the address, and the documentation samples, which no test runs
    private static readonly string[] Allowed =
    [
        "NatsTestHelpers.cs",
        "nats_lane_brokers_are_used_everywhere.cs",
        "BasicTests.cs",
        "NatsDeliverPolicyTests.cs",
        "NatsNamedBrokerTests.cs",
        "nats_system_reply_subject_6796.cs",
        "named_connection_5126.cs",
        "DocumentationSamples.cs"
    ];

    [Fact]
    public void no_test_names_the_compose_server()
    {
        var offences = new List<string>();

        foreach (var file in sourceFiles())
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                // A comment or a doc sample's prose connects to nothing
                if (lines[i].TrimStart().StartsWith("//")) continue;

                if (lines[i].Contains("localhost:4222\"") || lines[i].Contains("127.0.0.1:4222\""))
                {
                    offences.Add($"{Path.GetRelativePath(projectDirectory(), file)}:{i + 1}: {lines[i].Trim()}");
                }
            }
        }

        offences.ShouldBeEmpty(
            "These reach the compose server even when the gate gave this lane a server of its own; use " +
            "NatsTestHelpers.ResolveUrl() (GH-7065):" + Environment.NewLine + string.Join(Environment.NewLine, offences));
    }

    private static string projectDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Wolverine.Nats.Tests.csproj")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ??
               throw new DirectoryNotFoundException(
                   $"Wolverine.Nats.Tests.csproj is not above {AppContext.BaseDirectory}; this test reads the project's sources.");
    }

    private static IEnumerable<string> sourceFiles()
    {
        var separator = Path.DirectorySeparatorChar;

        return Directory.EnumerateFiles(projectDirectory(), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{separator}bin{separator}") && !file.Contains($"{separator}obj{separator}"))
            .Where(file => !Allowed.Contains(Path.GetFileName(file)));
    }
}
