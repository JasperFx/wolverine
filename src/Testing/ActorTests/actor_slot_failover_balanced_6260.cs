using System.Collections.Concurrent;
using System.Diagnostics;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests;

// GH-6260. A slot fails over in a real Balanced cluster on PostgreSQL slot queues: the leader spreads the actor
// topology's two slots over two nodes as ordinary global partitioning exclusive listeners, a stepped actor runs on one
// of them, and that node leaves in the middle of the run. The leader gives the slot to the surviving node, and the run
// finishes there. Every step is applied exactly once and in order, and the nodes never interleave. The steps the actor
// sends itself take the local shortcut on whichever node owns its slot; the run is started from the other node, so its
// first message travels through the slot's PostgreSQL queue
public abstract class actor_slot_failover_balanced_6260<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6260_balanced");

    private readonly List<IHost> _hosts = [];

    public async ValueTask InitializeAsync()
    {
        RelayActor.Reset();

        await Backend.DropSchemasAsync(Schema, $"{Schema}_queues");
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

                Backend.PersistMessages(opts, Schema, autoPurgeQueues: false);
                opts.AddSagaType<RelayActor>();

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "relays", 2)));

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

    private static ActorSlot[] slotsOn(IHost host) =>
        host.GetRuntime().ActorRuntime()!.AllSlots().Where(x => x.IsOwned).ToArray();

    [Fact]
    public async Task a_slot_fails_over_to_the_surviving_node_in_the_middle_of_a_stepped_run()
    {
        // GH-6938. Found when this ran on Redis slots: node one goes on running the actor's self-sent steps until the
        // run is over (all 60, in order, each applied once) while it stops, so the slot never moves in the middle of
        // the run. On the other slot transports it does. GH-6986
        Assert.SkipWhen(Backend is RedisActors,
            "GH-6986: on Redis slots the stopping node finishes the whole stepped run before its slot moves");

        var one = await startHostAsync("one");
        var two = await startHostAsync("two");

        // The leader spreads the two slots evenly over the two nodes
        await Poll.UntilAsync(() => slotsOn(one).Length == 1 && slotsOn(two).Length == 1, 60.Seconds());

        // An actor whose slot is on node one
        var actors = one.GetRuntime().ActorRuntime()!;
        var slotOnOne = slotsOn(one).Single().Index;
        var type = actors.TypeForAlias("relay")!;
        Guid id;
        do
        {
            id = Guid.NewGuid();
        } while (actors.SlotFor(type, $"actor://relay/{id}", null).Index != slotOnOne);

        // Sent from node two, so it reaches node one through the slot's PostgreSQL queue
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
        var report =
            $"ACTOR-FAILOVER steps-on-one={firstOnTwo} steps-on-two={applied.Length - firstOnTwo} gap={gap.TotalMilliseconds:F0}ms";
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

// The backends this specification runs on
public class actor_slot_failover_balanced_6260_on_postgresql : actor_slot_failover_balanced_6260<PostgresqlActors>;

public class actor_slot_failover_balanced_6260_on_sqlserver : actor_slot_failover_balanced_6260<SqlServerActors>;

public class actor_slot_failover_balanced_6260_on_rabbitmq : actor_slot_failover_balanced_6260<RabbitMqActors>;
