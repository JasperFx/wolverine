using System.Diagnostics;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace Wolverine.RabbitMQ.Tests.Actors;

// GH-6260. A slot fails over in a real Balanced cluster: the leader spreads the two slots over two nodes, a stepped
// actor runs on one of them, and that node leaves in the middle of the run. The leader reassigns the slot to the
// surviving node, whose consumer takes over the slot queue, and the run finishes there. Every step is applied exactly
// once and in order
public class actor_slot_failover_balanced_6260 : IAsyncLifetime
{
    private const string Schema = "actors_6260_balanced";

    private readonly List<IHost> _hosts = [];

    public async ValueTask InitializeAsync()
    {
        RelayActor.Reset();

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await conn.DropSchemaAsync(Schema);
        await conn.CloseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _hosts.Reverse();
        foreach (var host in _hosts.ToArray())
        {
            await shutdownAsync(host);
        }
    }

    private async Task<IHost> startHostAsync(string name)
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "ActorSlotFailover";
                opts.Durability.Mode = DurabilityMode.Balanced;
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();
                opts.Durability.StaleNodeTimeout = 3.Seconds();

                opts.Discovery.DisableConventionalDiscovery().IncludeType<RelayActor>();
                opts.Services.AddSingleton(new RelayNode(name));

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema);
                opts.AddSagaType<RelayActor>();

                opts.UseRabbitMq().EnableWolverineControlQueues().AutoProvision();

                opts.UseActors(actors => actors.UseShardedRabbitQueues("actors-6260-balanced", 2));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        _hosts.Add(host);
        return host;
    }

    private async Task shutdownAsync(IHost host)
    {
        host.GetRuntime().Agents.DisableHealthChecks();
        await host.StopAsync();
        host.Dispose();
        _hosts.Remove(host);
    }

    private static Uri[] slotsOn(IHost host) => host.GetRuntime().Agents.AllRunningAgentUris()
        .Where(x => x.Scheme == "actors").ToArray();

    [Fact]
    public async Task a_slot_fails_over_to_the_surviving_node_in_the_middle_of_a_stepped_run()
    {
        var one = await startHostAsync("one");
        var two = await startHostAsync("two");

        // The leader spreads the two slots evenly over the two nodes
        await Poll.UntilAsync(() => slotsOn(one).Length == 1 && slotsOn(two).Length == 1, 60.Seconds());

        // An actor whose slot is on node one
        var actors = one.GetRuntime().Actors!;
        var slotOnOne = slotsOn(one).Single();
        var type = actors.TypeForAlias("relay")!;
        Guid id;
        do
        {
            id = Guid.NewGuid();
        } while (actors.SlotFor(type, $"actor://relay/{id}", null).AgentUri != slotOnOne);

        await two.MessageBus().SendAsync(new StartRelay(id, 60));
        await Poll.UntilAsync(() => RelayActor.Applied.Count(x => x.Id == id) >= 15, 30.Seconds());
        RelayActor.Applied.Where(x => x.Id == id).ShouldAllBe(x => x.Node == "one");

        // Node one leaves in the middle of the run
        await shutdownAsync(one);

        await Poll.UntilAsync(() => RelayActor.Finished.ContainsKey(id), 90.Seconds());

        var applied = RelayActor.Applied.Where(x => x.Id == id).ToArray();
        applied.Select(x => x.Step).ShouldBe(Enumerable.Range(0, 60).ToArray());

        var nodes = applied.Select(x => x.Node).ToArray();
        var firstOnTwo = Array.IndexOf(nodes, "two");
        firstOnTwo.ShouldBeGreaterThan(0);
        nodes.Skip(firstOnTwo).ShouldAllBe(x => x == "two");

        // Node two now owns both slots
        slotsOn(two).Length.ShouldBe(2);

        var gap = Stopwatch.GetElapsedTime(applied[firstOnTwo - 1].Timestamp, applied[firstOnTwo].Timestamp);
        var report = $"ACTOR-FAILOVER steps-on-one={firstOnTwo} steps-on-two={applied.Length - firstOnTwo} gap={gap.TotalMilliseconds:F0}ms";
        Console.WriteLine(report);
        TestContext.Current.TestOutputHelper?.WriteLine(report);
    }
}
