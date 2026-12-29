using Shouldly;
using Xunit;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-7065. LocalGate runs this project on several lanes, each on a Kafka broker of its own, and every address in the
/// project has to follow the lane (<see cref="KafkaContainerFixture"/>). A test that names the compose broker again
/// still passes in CI and on one lane, because the compose broker is there, and then quietly shares that broker with
/// every other lane: the failures it causes show up somewhere else, at random. This catches it at the source.
/// </summary>
public class kafka_lane_brokers_are_used_everywhere
{
    // The files that may name the compose broker: the one that defines the fallback, this one, and the ones that only
    // build options or a bare transport and assert on the address, never connecting
    private static readonly string[] Allowed =
    [
        "KafkaContainerFixture.cs",
        "kafka_lane_brokers_are_used_everywhere.cs",
        "KafkaTransportTests.cs",
        "kafka_replay_envelope_and_group.cs",
        "kafka_max_poll_interval_6101.cs"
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

                if (lines[i].Contains("\"localhost:9092\"") || lines[i].Contains("\"127.0.0.1:9092\""))
                {
                    offences.Add($"{Path.GetRelativePath(projectDirectory(), file)}:{i + 1}: {lines[i].Trim()}");
                }
            }
        }

        offences.ShouldBeEmpty(
            "These reach the compose broker even when the gate gave this lane a broker of its own; use " +
            "KafkaContainerFixture.ConnectionString (GH-7065):" + Environment.NewLine +
            string.Join(Environment.NewLine, offences));
    }

    [Fact]
    public void the_fixture_follows_the_lane()
    {
        var lane = Environment.GetEnvironmentVariable(KafkaContainerFixture.LaneVariable);

        KafkaContainerFixture.ConnectionString.ShouldBe(string.IsNullOrWhiteSpace(lane)
            ? KafkaContainerFixture.ComposeConnectionString
            : lane.Trim());
    }

    private static string projectDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Wolverine.Kafka.Tests.csproj")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ??
               throw new DirectoryNotFoundException(
                   $"Wolverine.Kafka.Tests.csproj is not above {AppContext.BaseDirectory}; this test reads the project's sources.");
    }

    private static IEnumerable<string> sourceFiles()
    {
        var separator = Path.DirectorySeparatorChar;

        return Directory.EnumerateFiles(projectDirectory(), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{separator}bin{separator}") && !file.Contains($"{separator}obj{separator}"))
            .Where(file => !Allowed.Contains(Path.GetFileName(file)));
    }
}
