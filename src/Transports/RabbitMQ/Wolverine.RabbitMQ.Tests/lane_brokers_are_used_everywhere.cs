using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using Shouldly;
using Wolverine.RabbitMQ.Internal;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

/// <summary>
/// GH-7076. LocalGate runs this project on several lanes, each on a broker of its own, and every address in the
/// project has to follow the lane (RabbitTesting.Lanes.cs). A test that names the compose broker's port again
/// still passes in CI and on one lane, because the compose broker is there, and then quietly shares that broker
/// with every other lane: the failures it causes show up somewhere else, at random. These catch it at the source.
/// </summary>
public class lane_brokers_are_used_everywhere
{
    // The only files that may name the compose ports: the one that defines the fallback, and this one
    private static readonly string[] Allowed = ["RabbitTesting.Lanes.cs", "lane_brokers_are_used_everywhere.cs"];

    private static readonly (Regex Pattern, string Use)[] Rules =
    [
        (new Regex(@"localhost:1?5672\b"), "RabbitTesting.LanePort / RabbitTesting.LaneManagementPort"),
        (new Regex(@"\b15672\b"), "RabbitTesting.LaneManagementPort (or RabbitManagementProbe)"),
        (new Regex(@"(""localhost""|host=localhost).*\b5672\b|\b5672\b.*(""localhost""|host=localhost)"),
            "RabbitTesting.LanePort")
    ];

    // A Wolverine host's own broker configuration may name localhost:5672: RabbitLaneExtension moves it to the lane
    // (the tests below prove it), and several of these lines are published as documentation samples
    private static readonly Regex HostConfiguration =
        new(@"\b(UseRabbitMq|AddNamedRabbitMqBroker|AddTenant|AddClusterNode)\(");

    // A raw client connection never goes through a Wolverine host, so nothing moves it to the lane
    private static readonly Regex RawFactory =
        new(@"new\s+ConnectionFactory\s*(\(\s*\))?\s*\{(?<body>[^}]*)\}", RegexOptions.Singleline);

    [Fact]
    public void no_test_names_the_compose_brokers_ports()
    {
        var offences = new List<string>();

        foreach (var file in sourceFiles())
        {
            var relative = Path.GetRelativePath(projectDirectory(), file);
            var text = File.ReadAllText(file);

            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (var (pattern, use) in Rules)
                {
                    // Management ports are never host configuration, so only the AMQP rule exempts it
                    var exempt = use == "RabbitTesting.LanePort" && HostConfiguration.IsMatch(lines[i]);
                    if (!exempt && pattern.IsMatch(lines[i]))
                    {
                        offences.Add($"{relative}:{i + 1}: {lines[i].Trim()}  -> use {use}");
                    }
                }
            }

            foreach (Match match in RawFactory.Matches(text))
            {
                var body = match.Groups["body"].Value;
                if (body.Contains("\"localhost\"") && !body.Contains("RabbitTesting.LanePort"))
                {
                    var line = text[..match.Index].Count(c => c == '\n') + 1;
                    offences.Add(
                        $"{relative}:{line}: a ConnectionFactory on localhost with no port  -> add Port = RabbitTesting.LanePort");
                }
            }
        }

        offences.ShouldBeEmpty(
            "These reach the compose broker even when the gate gave this lane a broker of its own (GH-7076):" +
            Environment.NewLine + string.Join(Environment.NewLine, offences));
    }

    [Fact]
    public void a_bare_UseRabbitMq_host_connects_to_the_lanes_broker()
    {
        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts => opts.UseRabbitMq())
            .Build();

        var transport = transportOf(host);

        effectivePort(transport.ConnectionFactory).ShouldBe(RabbitTesting.LanePort);
    }

    [Fact]
    public void localhost_factories_cluster_nodes_tenants_and_named_brokers_follow_the_lane()
    {
        var other = new BrokerName("lane-guard");

        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq(f => f.HostName = "localhost")
                    .AddClusterNode("localhost")
                    .AddTenant("lane-guard-tenant", f => f.HostName = "localhost");

                opts.AddNamedRabbitMqBroker(other, f => f.HostName = "localhost");
            })
            .Build();

        var transport = transportOf(host);
        effectivePort(transport.ConnectionFactory).ShouldBe(RabbitTesting.LanePort);
        effectivePort(transport.AmqpTcpEndpoints.Single().Port).ShouldBe(RabbitTesting.LanePort);
        effectivePort(transport.Tenants["lane-guard-tenant"].Transport.ConnectionFactory)
            .ShouldBe(RabbitTesting.LanePort);

        var named = host.Services.GetRequiredService<WolverineOptions>().Transports.GetOrCreate<RabbitMqTransport>(other);
        effectivePort(named.ConnectionFactory).ShouldBe(RabbitTesting.LanePort);
    }

    [Fact]
    public void a_connection_string_on_the_compose_port_follows_the_lane()
    {
        // As the documentation samples write it
        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts => opts.UseRabbitMq("host=localhost;port=5672"))
            .Build();

        transportOf(host).ConnectionFactory!.Port.ShouldBe(RabbitTesting.LanePort);
    }

    [Fact]
    public void a_broker_somewhere_else_is_left_alone()
    {
        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts => opts.UseRabbitMq(f =>
            {
                f.HostName = "rabbit.elsewhere";
                f.Port = 5999;
            }))
            .Build();

        var factory = transportOf(host).ConnectionFactory!;
        factory.HostName.ShouldBe("rabbit.elsewhere");
        factory.Port.ShouldBe(5999);
    }

    // Resolving the options applies the extensions registered in the container, as starting the host would,
    // without connecting to anything
    private static RabbitMqTransport transportOf(IHost host)
        => host.Services.GetRequiredService<WolverineOptions>().Transports.GetOrCreate<RabbitMqTransport>();

    // Unset (a bare UseRabbitMq() before it connects) and -1 both mean the client's default port
    private static int effectivePort(ConnectionFactory? factory)
        => effectivePort(factory?.Port ?? AmqpTcpEndpoint.UseDefaultPort);

    private static int effectivePort(int port) => port == AmqpTcpEndpoint.UseDefaultPort ? RabbitTesting.ComposePort : port;

    private static string projectDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Wolverine.RabbitMQ.Tests.csproj")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ??
               throw new DirectoryNotFoundException(
                   $"Wolverine.RabbitMQ.Tests.csproj is not above {AppContext.BaseDirectory}; this test reads the project's sources.");
    }

    private static IEnumerable<string> sourceFiles()
    {
        var root = projectDirectory();
        var separator = Path.DirectorySeparatorChar;

        return Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{separator}bin{separator}") && !file.Contains($"{separator}obj{separator}"))
            .Where(file => !Allowed.Contains(Path.GetFileName(file)));
    }
}
