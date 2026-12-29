using System.Diagnostics;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using RabbitMQ.Client;
using Shouldly;
using Weasel.Postgresql;
using Wolverine.ComplianceTests;
using Wolverine.Postgresql;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.RabbitMQ.Tests.Bugs;

/// <summary>
/// GH-6927. A Balanced node used to write its node row, with the Rabbit MQ control queue it advertises, before its
/// transports started, so for a few milliseconds (or as long as its broker connection took) the leader could see the
/// node while its control queue did not exist yet. A StartAgent sent in that window went to the default exchange with
/// nowhere to route, and Rabbit MQ dropped it without a word. The leader then waited out the reply window, kept
/// waiting on presence polls the now-listening node answered with "not running", and only placed the agent again
/// after <c>AgentProgressStallTimeout</c>: five minutes with the agent running nowhere.
///
/// <para>
/// The window is held open on purpose here: the joining node's broker connections take three seconds each, as a
/// slow or distant broker would, so its row is visible to the leader long before its control queue could exist.
/// </para>
/// </summary>
public class Bug_6927_start_agent_sent_before_the_control_queue_exists : IAsyncLifetime
{
    private const string SchemaName = "gh6927";

    // Far below the five-minute stall timeout, and below the 60 second reply window as well: a lost command must
    // not be what the cluster is waiting on at all
    private static readonly TimeSpan SettleBound = 40.Seconds();

    private readonly List<IHost> _hosts = new();
    private readonly ITestOutputHelper _output;

    public Bug_6927_start_agent_sent_before_the_control_queue_exists(ITestOutputHelper output)
    {
        _output = output;
    }

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(SchemaName);
        await conn.CloseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _hosts.Reverse();
        foreach (var host in _hosts)
        {
            try
            {
                await host.StopAsync();
            }
            catch (Exception e)
            {
                _output.WriteLine($"Stopping a node: {e.GetType().Name}: {e.Message}");
            }

            host.Dispose();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_node_whose_control_queue_comes_up_late_still_gets_its_agents_promptly(bool autoProvision)
    {
        var first = await startNodeAsync(autoProvision, connectDelay: TimeSpan.Zero);
        await waitForAsync(() => first.GetRuntime().IsLeader() && agentsOn(first).Length == 12, 30.Seconds(),
            () => $"node 1 runs {agentsOn(first).Length} of 12 agents");

        // The joining node's row, and the control queue it names, are visible well before that queue could exist
        var clock = Stopwatch.StartNew();
        var second = await startNodeAsync(autoProvision, connectDelay: 3.Seconds());
        _output.WriteLine($"Node 2 started in {clock.Elapsed.TotalSeconds:N1}s");

        var settled = await waitForAsync(
            () => everyAgentRunsOnce(first, second) && agentsOn(second).Length == 6, SettleBound,
            () => $"node 1 runs {agentsOn(first).Length}, node 2 runs {agentsOn(second).Length}, " +
                  $"{LeadershipSteps.AllFakeAgents.Count(x => !agentsOn(first).Contains(x) && !agentsOn(second).Contains(x))} running nowhere");

        _output.WriteLine($"Agents settled {(settled ? "after" : "NOT within")} {clock.Elapsed.TotalSeconds:N1}s of node 2 starting");

        settled.ShouldBeTrue(
            $"Within {SettleBound.TotalSeconds}s of a node joining, every agent should run exactly once and the new node should run its six; " +
            $"node 1 runs [{agentsOn(first).Select(x => x.Host).Join(", ")}], node 2 runs [{agentsOn(second).Select(x => x.Host).Join(", ")}]");
    }

    private static Uri[] agentsOn(IHost host)
    {
        return host.RunningAgents().Where(x => x.Scheme == "fake").ToArray();
    }

    private static bool everyAgentRunsOnce(params IHost[] hosts)
    {
        var running = hosts.SelectMany(agentsOn).ToArray();
        return LeadershipSteps.AllFakeAgents.All(uri => running.Count(x => x == uri) == 1);
    }

    private async Task<bool> waitForAsync(Func<bool> condition, TimeSpan timeout, Func<string> describe)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < timeout)
        {
            if (condition()) return true;
            await Task.Delay(250.Milliseconds());
        }

        _output.WriteLine($"Gave up waiting after {timeout.TotalSeconds}s: {describe()}");
        return condition();
    }

    private async Task<IHost> startNodeAsync(bool autoProvision, TimeSpan connectDelay)
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();

                opts.Durability.CheckAssignmentPeriod = 1.Seconds();
                opts.Durability.HealthCheckPollingTime = 1.Seconds();

                opts.Services.AddSingleton<IAgentFamily, FakeAgentFamily>();

                var rabbit = opts.UseRabbitMq(factory =>
                {
                    factory.HostName = "localhost";
                    factory.Port = RabbitTesting.LanePort;

                    // Holds each of this node's broker connections back, the way a slow broker or a long network
                    // round trip does
                    if (connectDelay > TimeSpan.Zero)
                    {
                        factory.EndpointResolverFactory = endpoints => new SlowEndpointResolver(endpoints.ToArray(), connectDelay);
                    }
                }).EnableWolverineControlQueues().DisableDeadLetterQueueing();

                if (autoProvision)
                {
                    rabbit.AutoProvision();
                }

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);
            }).StartAsync();

        _hosts.Add(host);
        return host;
    }

    private sealed class SlowEndpointResolver : IEndpointResolver
    {
        private readonly AmqpTcpEndpoint[] _endpoints;
        private readonly TimeSpan _delay;

        public SlowEndpointResolver(AmqpTcpEndpoint[] endpoints, TimeSpan delay)
        {
            _endpoints = endpoints;
            _delay = delay;
        }

        public IEnumerable<AmqpTcpEndpoint> All()
        {
            Thread.Sleep(_delay);
            return _endpoints;
        }
    }
}
