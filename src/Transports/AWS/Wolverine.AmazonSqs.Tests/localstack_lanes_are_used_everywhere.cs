using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.AmazonSqs.Internal;
using Xunit;

namespace Wolverine.AmazonSqs.Tests;

/// <summary>
/// GH-7065. LocalGate runs this project on several lanes, each on a LocalStack of its own, and every address in the
/// project has to follow the lane (LocalStackLane.cs). A test that names the compose LocalStack again still passes in
/// CI and on one lane, because the compose LocalStack is there, and then quietly shares it with every other lane: the
/// failures it causes show up somewhere else, at random. These catch it at the source.
/// </summary>
public class localstack_lanes_are_used_everywhere
{
    // The files that may name the compose LocalStack: the one that defines the fallback, this one, and the ones that
    // only build a bare transport or a stubbed host and assert on the address, never connecting
    private static readonly string[] Allowed =
    [
        "LocalStackLane.cs",
        "localstack_lanes_are_used_everywhere.cs",
        "broker_connection_summary_3269.cs",
        "AmazonSqsTransportTests.cs",
        "named_connection_5126.cs"
    ];

    [Fact]
    public void no_test_names_the_compose_localstack()
    {
        var offences = new List<string>();

        foreach (var file in sourceFiles())
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];

                // A comment connects to nothing, and a queue URL a substitute client hands back is never dialled
                if (line.TrimStart().StartsWith("//") || line.Contains("/000000000000/")) continue;

                if (line.Contains("localhost:4566") || line.Contains("127.0.0.1:4566"))
                {
                    offences.Add($"{Path.GetRelativePath(projectDirectory(), file)}:{i + 1}: {line.Trim()}");
                }
            }
        }

        offences.ShouldBeEmpty(
            "These reach the compose LocalStack even when the gate gave this lane one of its own; use " +
            "LocalStackLane.Url (GH-7065):" + Environment.NewLine + string.Join(Environment.NewLine, offences));
    }

    [Fact]
    public void a_bare_UseAmazonSqsTransportLocally_host_reaches_the_lanes_localstack()
    {
        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts => opts.UseAmazonSqsTransportLocally())
            .Build();

        transportOf(host).Config.ServiceURL.TrimEnd('/').ShouldBe(LocalStackLane.Url);
    }

    [Fact]
    public void a_service_url_somewhere_else_is_left_alone()
    {
        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts => opts.UseAmazonSqsTransportLocally(1))
            .Build();

        transportOf(host).Config.ServiceURL.TrimEnd('/').ShouldBe("http://localhost:1");
    }

    // Resolving the options applies the extensions registered in the container, as starting the host would,
    // without connecting to anything
    private static AmazonSqsTransport transportOf(IHost host)
        => host.Services.GetRequiredService<WolverineOptions>().Transports.GetOrCreate<AmazonSqsTransport>();

    private static string projectDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Wolverine.AmazonSqs.Tests.csproj")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ??
               throw new DirectoryNotFoundException(
                   $"Wolverine.AmazonSqs.Tests.csproj is not above {AppContext.BaseDirectory}; this test reads the project's sources.");
    }

    private static IEnumerable<string> sourceFiles()
    {
        var separator = Path.DirectorySeparatorChar;

        return Directory.EnumerateFiles(projectDirectory(), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{separator}bin{separator}") && !file.Contains($"{separator}obj{separator}"))
            .Where(file => !Allowed.Contains(Path.GetFileName(file)));
    }
}
