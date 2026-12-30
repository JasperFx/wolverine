using System.Collections.Concurrent;
using ActorTests.Backends;
using Bobcat;
using Bobcat.Engine;
using Bobcat.Xunit;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests.Specs;

// GH-6946. An actor's slot is worked out from its identity and the topology's layout, so every node has to agree on
// the layout: the slot count, the version of the hashing, and how each actor type on it is placed. The first node to
// start records it, and every later node checks itself against it before any of its slots start. Each specification
// starts nodes of its own; the application of ActorSpecHost is not involved
[BobcatFeature("Nodes agree on an actor topology's layout")]
[Collection<SharedHost<ActorSpecHost>>]
public abstract class nodes_agree_on_a_topology_layout(ActorSpecHost app)
    : ActorSpec(app), IAsyncLifetime
{
    private const string Schema = "actor_specs_layout";
    private const string TopologyName = "layout";

    private static readonly PostgresqlActors Backend = new();

    private readonly List<IHost> _nodes = [];
    private readonly CapturedLog _log = new();
    private Exception? _failure;

    public async ValueTask InitializeAsync() => await Backend.DropSchemasAsync(Schema, Schema + "_queues");

    public async ValueTask DisposeAsync()
    {
        foreach (var node in _nodes.AsEnumerable().Reverse())
        {
            await node.StopAsync();
            node.Dispose();
        }
    }

    [BobcatRule("The first node to start with a layout records it")]
    public class the_first_node(ActorSpecHost app) : nodes_agree_on_a_topology_layout(app)
    {
        [BobcatSpec]
        public async Task the_first_node_records_the_layout_of_the_topology()
        {
            await WhenANodeStarts(8);

            ThenStarted();
            await ThenRecorded(8, "device=identity;sensor=identity");
        }
    }

    [BobcatRule("A node that agrees with the recorded layout starts as usual")]
    public class a_node_that_agrees(ActorSpecHost app) : nodes_agree_on_a_topology_layout(app)
    {
        [BobcatSpec]
        public async Task a_single_node_restarting_with_the_same_layout_is_unaffected()
        {
            await GivenANodeStartedAndStopped(8);

            await WhenANodeStarts(8);

            ThenStarted();
            ThenNothingWasLogged();
            await ThenRecorded(8, "device=identity;sensor=identity");
        }

        [BobcatSpec]
        public async Task a_second_node_with_the_same_layout_joins()
        {
            await GivenARunningNode(8);

            await WhenANodeStarts(8);

            ThenStarted();
            ThenNothingWasLogged();
        }
    }

    [BobcatRule("A node that adds an actor type agrees with the recorded layout, and the type is added to it")]
    public class a_node_that_adds_a_type(ActorSpecHost app) : nodes_agree_on_a_topology_layout(app)
    {
        [BobcatSpec]
        public async Task a_node_that_adds_an_actor_type_joins()
        {
            await GivenARunningNodeWithoutSensors(8);

            await WhenANodeStarts(8);

            ThenStarted();
            ThenNothingWasLogged();
            await ThenRecorded(8, "device=identity;sensor=identity");
        }
    }

    [BobcatRule("A node that disagrees with the recorded layout while another node is alive starts, and logs an error")]
    public class a_node_that_disagrees(ActorSpecHost app) : nodes_agree_on_a_topology_layout(app)
    {
        [BobcatSpec]
        public async Task a_node_with_a_different_slot_count_starts_and_logs_an_error()
        {
            await GivenARunningNode(8);

            await WhenANodeStarts(12);

            ThenStarted();
            ThenAnErrorSays("'layout'", "12 slots where 8 are recorded");
            await ThenRecorded(8, "device=identity;sensor=identity");
        }
    }

    [BobcatRule("With RefuseLayoutMismatch, a node that disagrees with the recorded layout while another node is alive does not start")]
    public class refusing_a_mismatch(ActorSpecHost app) : nodes_agree_on_a_topology_layout(app)
    {
        [BobcatSpec]
        public async Task a_node_with_a_different_slot_count_refuses()
        {
            await GivenARunningNode(8);

            await WhenANodeStartsRefusingMismatches(12);

            ThenRefused("'layout'", "12 slots where 8 are recorded");
            await ThenRecorded(8, "device=identity;sensor=identity");
        }

        [BobcatSpec]
        public async Task a_node_that_moves_a_type_onto_slots_of_its_own_refuses()
        {
            await GivenARunningNode(8);

            await WhenANodeWithSensorsOnSlotsOfTheirOwnStarts();

            ThenRefused("'layout'", "actor type 'sensor' placed on topology 'sensors'");
        }

        [BobcatSpec]
        public async Task a_node_that_places_a_type_by_a_key_when_the_others_do_not_refuses()
        {
            await GivenARunningNode(8);

            await WhenANodePlacingSensorsByAKeyStarts();

            ThenRefused("'layout'", "actor type 'sensor' placed by key:site where placement by identity is recorded");
        }
    }

    [BobcatRule("A node that disagrees with the recorded layout while no other node is alive records its own, and logs a warning")]
    public class with_no_other_node_alive(ActorSpecHost app) : nodes_agree_on_a_topology_layout(app)
    {
        [BobcatSpec]
        public async Task a_node_with_a_new_layout_records_it_when_every_other_node_is_stopped()
        {
            await GivenANodeStartedAndStopped(8);

            await WhenANodeStarts(12);

            ThenStarted();
            ThenAWarningSays("'layout'", "12 slots where 8 are recorded");
            await ThenRecorded(12, "device=identity;sensor=identity");
        }
    }

    [BobcatRule("LATER (9.4): the layout is changed deliberately, with every other node stopped")]
    public class changing_the_layout(ActorSpecHost app) : nodes_agree_on_a_topology_layout(app)
    {
        [BobcatSpec(Pending = true)]
        public void the_change_of_layout_is_refused_while_another_node_is_alive()
        {
            // Given two running nodes whose actors live on a topology of 8 slots, recorded as 8 slots

            // When the deliberate change of that topology to 12 slots is asked for

            // Then the change is refused, because another node is alive
            // And the recorded layout is still 8 slots
        }
    }

    [BobcatRule("LATER (9.4): a deliberate change of layout loses no actor and no reminder")]
    public class actors_after_the_change(ActorSpecHost app) : nodes_agree_on_a_topology_layout(app)
    {
        [BobcatSpec(Pending = true)]
        public void every_actor_and_reminder_is_found_by_its_new_slot_after_the_change()
        {
            // Given every node is stopped
            // And 100 devices are registered on a topology recorded as 8 slots, each with a reminder due in 15 minutes

            // When the topology is deliberately changed to 12 slots, a node starts, and 15 minutes pass

            // Then each device is held in memory in the slot its identity gives among 12
            // And each device handles its reminder once
        }
    }

    [BobcatRule("LATER (9.4): a deliberate change of layout loses no message waiting in the old slots")]
    public class messages_after_the_change(ActorSpecHost app) : nodes_agree_on_a_topology_layout(app)
    {
        [BobcatSpec(Pending = true)]
        public void messages_waiting_in_the_old_slots_are_not_lost()
        {
            // Given every node is stopped
            // And 50 numbered readings for devices are still waiting, unhandled, in the slots of a topology recorded as 8 slots

            // When the topology is deliberately changed to 12 slots, and a node starts

            // Then every one of the 50 readings is handled exactly once, by the device it was sent to
        }
    }

    // ---- steps -----------------------------------------------------------------------------

    private async Task<IHost> startAsync(int slots, bool withSensors = true, bool refuse = false,
        bool sensorsOnSlotsOfTheirOwn = false, bool sensorsByKey = false)
    {
        var host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.AddProvider(_log))
            .UseWolverine(opts =>
            {
                // Balanced: a Solo node is the only node there is, so it never finds another alive
                opts.Durability.Mode = DurabilityMode.Balanced;
                opts.Discovery.DisableConventionalDiscovery();
                Backend.PersistMessages(opts, Schema, autoPurgeQueues: false);

                var types = withSensors ? new[] { typeof(Device), typeof(Sensor) } : [typeof(Device)];
                foreach (var type in types)
                {
                    opts.Discovery.IncludeType(type);
                    opts.AddSagaType(type);
                }

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, TopologyName, slots));
                    actors.ReminderPollingTime = 1.Hours();
                    actors.RefuseLayoutMismatch = refuse;

                    if (sensorsByKey)
                    {
                        actors.ForActor<Sensor>(x => x.PlaceBy("site", id => id[..2]));
                    }

                    if (sensorsOnSlotsOfTheirOwn)
                    {
                        actors.ForActor<Sensor>(x => x.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("sensors", 4)));
                    }
                });
            }).StartAsync();

        _nodes.Add(host);
        return host;
    }

    [Given("a node runs with {slots} slots on the topology")]
    public Task GivenARunningNode(int slots) => startAsync(slots);

    [Given("a node runs with {slots} slots on the topology, and devices but no sensors")]
    public Task GivenARunningNodeWithoutSensors(int slots) => startAsync(slots, withSensors: false);

    [Given("a node started with {slots} slots on the topology, and has stopped")]
    public async Task GivenANodeStartedAndStopped(int slots)
    {
        var host = await startAsync(slots);
        await host.StopAsync();
        host.Dispose();
        _nodes.Remove(host);
        _log.Clear();
    }

    [When("a node starts with {slots} slots on the topology")]
    public async Task WhenANodeStarts(int slots)
    {
        _log.Clear();
        try
        {
            await startAsync(slots);
        }
        catch (Exception e)
        {
            _failure = e;
        }
    }

    [When("a node that refuses a layout it disagrees with starts with {slots} slots on the topology")]
    public async Task WhenANodeStartsRefusingMismatches(int slots)
    {
        _log.Clear();
        try
        {
            await startAsync(slots, refuse: true);
        }
        catch (Exception e)
        {
            _failure = e;
        }
    }

    [When("a node that refuses a layout it disagrees with starts with the sensors on 4 slots of their own")]
    public async Task WhenANodeWithSensorsOnSlotsOfTheirOwnStarts()
    {
        _log.Clear();
        try
        {
            await startAsync(8, refuse: true, sensorsOnSlotsOfTheirOwn: true);
        }
        catch (Exception e)
        {
            _failure = e;
        }
    }

    [When("a node that refuses a layout it disagrees with starts with the sensors placed by the key 'site'")]
    public async Task WhenANodePlacingSensorsByAKeyStarts()
    {
        _log.Clear();
        try
        {
            await startAsync(8, refuse: true, sensorsByKey: true);
        }
        catch (Exception e)
        {
            _failure = e;
        }
    }

    [Then("the node has started")]
    public void ThenStarted() => SpecAssert.Fact(_failure == null, $"the node started{(_failure == null ? "" : $", but: {_failure.Message}")}");

    [Then("the node did not start, and its failure names {topology} and says {difference}")]
    public void ThenRefused(string topology, string difference)
    {
        var failure = _failure is InvalidActorException ? _failure : _failure?.InnerException ?? _failure;
        SpecAssert.Fact(failure is InvalidActorException, "the node did not start, refused for its layout");
        SpecAssert.Fact(failure?.Message.Contains(topology) == true, $"the failure names {topology}");
        SpecAssert.Fact(failure?.Message.Contains(difference) == true, $"the failure says {difference}");
    }

    [Then("an error is logged that names {topology} and says {difference}")]
    public void ThenAnErrorSays(string topology, string difference) =>
        SpecAssert.Fact(_log.Has(LogLevel.Error, topology, difference), $"an error names {topology} and says {difference}");

    [Then("a warning is logged that names {topology} and says {difference}")]
    public void ThenAWarningSays(string topology, string difference) =>
        SpecAssert.Fact(_log.Has(LogLevel.Warning, topology, difference), $"a warning names {topology} and says {difference}");

    [Then("nothing is logged about the layout")]
    public void ThenNothingWasLogged() =>
        SpecAssert.Fact(!_log.Has(LogLevel.Warning, "layout of actor topology") && !_log.Has(LogLevel.Error, "layout of actor topology"),
            "no warning or error about the layout");

    [Then("the recorded layout is {slots} slots, with the placement {placement}")]
    public async Task ThenRecorded(int slots, string placement)
    {
        var running = _nodes.FirstOrDefault();
        SpecAssert.Fact(running != null, "a node is running to read the record through");
        if (running == null) return;

        var store = (IActorLayoutStore)running.GetRuntime().Storage.Actors;
        var recorded = await store.LoadLayoutAsync(TopologyName, CancellationToken.None);
        SpecAssert.Check("slots", recorded?.SlotCount ?? 0, slots);
        SpecAssert.Check("placement", recorded?.Placement ?? "none", placement);
    }
}
