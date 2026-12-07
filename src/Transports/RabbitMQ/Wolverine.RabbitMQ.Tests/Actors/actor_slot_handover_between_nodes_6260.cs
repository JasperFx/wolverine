using System.Collections.Concurrent;
using System.Diagnostics;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Xunit;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.RDBMS;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace Wolverine.RabbitMQ.Tests.Actors;

// GH-6260. A deterministic slot handover between two nodes on Rabbit MQ. Both nodes run the slot's actors:// agent, so
// both have a consumer on the slot queue, and Rabbit MQ's single active consumer delivers to the first one only. A
// stepped actor runs on the first node; the first node then gives the slot up in the middle of the run, the broker
// promotes the second node's consumer, and the second node finishes the run. Every step is applied exactly once and in
// order, and the two nodes never interleave
public class actor_slot_handover_between_nodes_6260 : IAsyncLifetime
{
    private const string Schema = "actors_6260_nodes";

    private IHost _one = null!;
    private IHost _two = null!;

    public async ValueTask InitializeAsync()
    {
        RelayActor.Reset();

        _one = await buildHostAsync("one");
        await _one.ResetResourceState();

        _two = await buildHostAsync("two");
    }

    private static Task<IHost> buildHostAsync(string name)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<RelayActor>();

                opts.Services.AddSingleton(new RelayNode(name));

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema);
                opts.AddSagaType<RelayActor>();

                opts.UseRabbitMq().AutoProvision();

                opts.UseActors(actors => actors.UseShardedRabbitQueues("actors-6260-nodes", 1));
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _two.StopAsync();
        _two.Dispose();

        await _one.StopAsync();
        _one.Dispose();
    }

    [Fact]
    public async Task a_slot_moves_between_nodes_in_the_middle_of_a_stepped_run()
    {
        var slot = _one.GetRuntime().Actors!.AllSlots().Single();

        // Both nodes run the slot agent, so both have a consumer on the slot queue
        _one.GetRuntime().Agents.AllRunningAgentUris().ShouldContain(slot.AgentUri);
        _two.GetRuntime().Agents.AllRunningAgentUris().ShouldContain(slot.AgentUri);

        var id = Guid.NewGuid();
        await _one.MessageBus().SendAsync(new StartRelay(id, 60));

        await Poll.UntilAsync(() => RelayActor.Applied.Count(x => x.Id == id) >= 15, 30.Seconds());

        // Until now single active consumer kept every step on the first node
        RelayActor.Applied.Where(x => x.Id == id).ShouldAllBe(x => x.Node == "one");

        // The first node gives the slot up: its consumer is cancelled after the drain, and the broker promotes the
        // second node's consumer
        await _one.GetRuntime().Agents.StopLocallyAsync(slot.AgentUri);

        await Poll.UntilAsync(() => RelayActor.Finished.ContainsKey(id), 60.Seconds());

        var applied = RelayActor.Applied.Where(x => x.Id == id).ToArray();

        // Every step exactly once and in order
        applied.Select(x => x.Step).ShouldBe(Enumerable.Range(0, 60).ToArray());

        // The first node ran the start of the run, the second node the rest, and they never interleaved
        var nodes = applied.Select(x => x.Node).ToArray();
        nodes.First().ShouldBe("one");
        nodes.Last().ShouldBe("two");
        var firstOnTwo = Array.IndexOf(nodes, "two");
        nodes.Skip(firstOnTwo).ShouldAllBe(x => x == "two");

        var gap = Stopwatch.GetElapsedTime(applied[firstOnTwo - 1].Timestamp, applied[firstOnTwo].Timestamp);
        var report = $"ACTOR-HANDOVER steps-on-one={firstOnTwo} steps-on-two={applied.Length - firstOnTwo} gap={gap.TotalMilliseconds:F0}ms";
        Console.WriteLine(report);
        TestContext.Current.TestOutputHelper?.WriteLine(report);
    }
}

public record RelayNode(string Name);

public record StartRelay(Guid Id, int Steps);

public record RelayStep(Guid Id);

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("relay")]
public class RelayActor : Actor
{
    public static readonly ConcurrentQueue<(Guid Id, int Step, string Node, long Timestamp)> Applied = new();
    public static readonly ConcurrentDictionary<Guid, bool> Finished = new();

    public static void Reset()
    {
        Applied.Clear();
        Finished.Clear();
    }

    public Guid Id { get; set; }
    public int Cursor { get; set; }
    public int Steps { get; set; }

    public static (RelayActor, RelayStep) Start(StartRelay command) =>
        (new RelayActor { Id = command.Id, Steps = command.Steps }, new RelayStep(command.Id));

    public async Task<RelayStep?> Handle(RelayStep step, RelayNode node)
    {
        // Long enough that the slot moves in the middle of the run
        await Task.Delay(20);

        Applied.Enqueue((Id, Cursor, node.Name, Stopwatch.GetTimestamp()));
        Cursor++;

        if (Cursor < Steps) return new RelayStep(Id);

        Finished[Id] = true;
        MarkCompleted();
        return null;
    }
}
