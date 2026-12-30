using Bobcat;
using Bobcat.Engine;
using Bobcat.Xunit;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using ActorTests.Backends;

namespace ActorTests.Specs;

/// <summary>
///     GH-6947. The application of <see cref="ActorSpecHost" /> on 16 slots, where an order line is placed with its order
///     and a shipment by the key "order", both worked out from the part of the id before the slash
/// </summary>
public class PlacementSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_placement";

    protected override int Slots => 16;

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors)
    {
        actors.ForActor<OrderLine>(x => x.PlaceWith<PurchaseOrder>(id => id.Split('/')[0]));
        actors.ForActor<Shipment>(x => x.PlaceBy("order", id => id.Split('/')[0]));
    }
}

// GH-6947, part 1. An actor type may be placed by a key worked out from its id, so related actors share a slot. The
// slot is still a pure function of the actor's identity: no lookup, no pinning, no directory. Node marks, lasting pins
// and version-aware assignment (parts 2 to 4) are agent assignment work, still planned in
// Planned/slot_placement_6947.cs
[BobcatFeature("Placing actors by a key")]
[Collection<HostOf<placing_actors_by_a_key, PlacementSpecHost>>]
public abstract class placing_actors_by_a_key(PlacementSpecHost app)
    : ActorSpec(app), IAsyncLifetime
{
    // The specifications name their orders, so each one starts with none: the reset empties the registry, not the
    // actors' saga tables
    public async ValueTask InitializeAsync()
    {
        await App.Host.ResetResourceState();

        await using var conn = await new PostgresqlActors().OpenConnectionAsync();
        var tables = new List<string>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "select table_name from information_schema.tables where table_schema = 'actor_specs_placement' and table_name like '%_saga'";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        }

        foreach (var table in tables)
        {
            await using var delete = conn.CreateCommand();
            delete.CommandText = $"delete from actor_specs_placement.{table}";
            await delete.ExecuteNonQueryAsync();
        }

        // What the nodes held in memory went with the reset
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // GH-7096. Wolverine meets the actor types in an order the application does not choose, but it is the same for both
    // of these services. They have the shipment and the order line in opposite places in the chain, so one of them has
    // the start of its chain set up first, and the other the middle
    private const string NoChains =
        "An actor type can only be placed with an actor type that is not itself placed with another one";

    // TFirst placed with TMiddle, and TMiddle placed with the purchase order
    private static void configureChain<TFirst, TMiddle>(WolverineOptions opts) where TFirst : Actor where TMiddle : Actor
    {
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Discovery.DisableConventionalDiscovery();
        new PostgresqlActors().PersistMessages(opts, "actor_specs_placement_refused");
        foreach (var type in new[] { typeof(PurchaseOrder), typeof(OrderLine), typeof(Shipment) })
        {
            opts.Discovery.IncludeType(type);
            opts.AddSagaType(type);
        }

        opts.UseActors(actors =>
        {
            actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("placement-refused", 2));
            actors.ForActor<TFirst>(x => x.PlaceWith<TMiddle>(id => id));
            actors.ForActor<TMiddle>(x => x.PlaceWith<PurchaseOrder>(id => id.Split('/')[0]));
        });
    }

    [BobcatRule("An actor placed with an actor of another type lives in that actor's slot")]
    public class placed_with_another_type(PlacementSpecHost app) : placing_actors_by_a_key(app)
    {
        [BobcatSpec]
        public async Task the_lines_of_an_order_live_in_the_slot_of_the_order()
        {
            await GivenReceived(new OpenPurchaseOrder("order-123"));

            await WhenReceived(new AddOrderLine("order-123/line-4"));
            await WhenReceived(new AddOrderLine("order-123/line-7"));
            await WhenReceived(new AddOrderLine("order-123/line-9"));

            ThenHeldInOneSlot("purchase-order order-123, order-line order-123/line-4, order-line order-123/line-7, order-line order-123/line-9");
        }
    }

    [BobcatRule("Actors placed by the same key always share a slot")]
    public class placed_by_the_same_key(PlacementSpecHost app) : placing_actors_by_a_key(app)
    {
        [BobcatSpec]
        public async Task shipments_placed_by_the_order_key_share_a_slot()
        {
            await WhenReceived(new PlanShipment("order-555/ship-1"));
            await WhenReceived(new PlanShipment("order-555/ship-2"));
            await WhenReceived(new PlanShipment("order-555/ship-3"));

            ThenHeldInOneSlot("shipment order-555/ship-1, shipment order-555/ship-2, shipment order-555/ship-3");
        }

        [BobcatSpec]
        public async Task actors_of_different_orders_are_spread_over_the_slots()
        {
            await GivenShipmentsOfTwelveOrders();

            ThenTheShipmentsOfTwelveOrdersUseMoreThanOneSlot();
        }
    }

    [BobcatRule("The registry still finds actors that are placed by a key")]
    public class the_registry(PlacementSpecHost app) : placing_actors_by_a_key(app)
    {
        [BobcatSpec]
        public async Task the_registry_finds_each_line_in_the_slot_of_its_order()
        {
            await GivenReceived(new OpenPurchaseOrder("order-321"));
            await GivenReceived(new AddOrderLine("order-321/line-1"));
            await GivenReceived(new AddOrderLine("order-321/line-2"));

            await ThenTheRegistryNamesOneSlot("purchase-order order-321, order-line order-321/line-1, order-line order-321/line-2");
        }
    }

    [BobcatRule("Every node agrees on how an actor type is placed: its placement is recorded in the topology's layout")]
    public class the_recorded_placement(PlacementSpecHost app) : placing_actors_by_a_key(app)
    {
        [BobcatSpec]
        public void the_placement_is_described_and_recorded_in_the_layout()
        {
            ThenPlacedAs(typeof(OrderLine), "with:purchase-order");
            ThenPlacedAs(typeof(Shipment), "key:order");
            ThenTheLayoutRecords("order-line=with:purchase-order", "shipment=key:order");
        }
    }

    [BobcatRule("An actor type can only be placed with an actor type on the same topology")]
    public class only_on_one_topology(PlacementSpecHost app) : placing_actors_by_a_key(app)
    {
        [BobcatSpec]
        public async Task placing_a_type_with_one_on_another_topology_is_refused_at_startup()
        {
            var failure = await WhenAServiceWithOrderLinesOnSlotsOfTheirOwnStarts();

            ThenRefusedBecause(failure, "is on another topology");
        }
    }

    [BobcatRule(NoChains)]
    public class no_chains_of_placements(PlacementSpecHost app) : placing_actors_by_a_key(app)
    {
        [BobcatSpec]
        public async Task a_shipment_placed_with_an_order_line_that_is_placed_with_its_order_is_refused_at_startup()
        {
            await WhenAServiceStarts(
                "with Shipment placed with OrderLine, and OrderLine placed with PurchaseOrder",
                opts => configureChain<Shipment, OrderLine>(opts));

            ThenTheServiceRefusedToStart("which is itself placed with another actor type",
                typeof(InvalidActorException), typeof(Shipment), typeof(OrderLine), typeof(PurchaseOrder));
        }

        [BobcatSpec]
        public async Task an_order_line_placed_with_a_shipment_that_is_placed_with_its_order_is_refused_at_startup()
        {
            await WhenAServiceStarts(
                "with OrderLine placed with Shipment, and Shipment placed with PurchaseOrder",
                opts => configureChain<OrderLine, Shipment>(opts));

            ThenTheServiceRefusedToStart("which is itself placed with another actor type",
                typeof(InvalidActorException), typeof(OrderLine), typeof(Shipment), typeof(PurchaseOrder));
        }
    }

    [BobcatRule("A message between actors that share a slot never leaves the node")]
    public class messages_within_a_slot(PlacementSpecHost app) : placing_actors_by_a_key(app)
    {
        [BobcatSpec(Pending = true)]
        public void an_order_line_reaches_its_order_without_leaving_the_node()
        {
            // Given two nodes that share the slots between them
            // And order "order-123" and its line "order-123/line-4" are placed by the same key

            // When the line, while handling a message, sends a message to its order

            // Then the order handles the message on the same node as the line
            // And the message was never sent through the slot's queue on the transport
        }
    }

    [BobcatRule("The slot of an actor is still worked out from its identity alone, on every node")]
    public class no_lookup(PlacementSpecHost app) : placing_actors_by_a_key(app)
    {
        [BobcatSpec(Pending = true)]
        public void every_sender_works_out_the_same_slot_without_a_lookup()
        {
            // Given two nodes that share the slots between them
            // And an order line is placed with its order

            // When a message for line "order-123/line-4" is sent from each of the two nodes

            // Then both messages arrive in the same slot, in the line's one mailbox
        }
    }

    // ---- steps -----------------------------------------------------------------------------

    [Given("a shipment is planned for each of the orders order-1 to order-12")]
    public async Task GivenShipmentsOfTwelveOrders()
    {
        foreach (var order in Enumerable.Range(1, 12)) await GivenReceived(new PlanShipment($"order-{order}/ship-1"));
    }

    private (ActorSlot? Slot, string Identity)[] slotsOf(string actors)
    {
        var runtime = theRuntime.ActorRuntime()!;
        return actors.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(x =>
            {
                var parts = x.Split(' ', 2);
                var identity = ActorIdentity.UriFor(parts[0], parts[1]).ToString();
                return (runtime.AllSlots().FirstOrDefault(s => s.TryFind(identity, out _)), identity);
            }).ToArray();
    }

    [Then("the {actors} are held in memory in one slot")]
    public void ThenHeldInOneSlot(string actors)
    {
        var found = slotsOf(actors);
        foreach (var (slot, identity) in found) SpecAssert.Fact(slot != null, $"{identity} is held in memory");
        SpecAssert.Check("slots holding them", found.Select(x => x.Slot).Distinct().Count(), 1);
    }

    [Then("the shipments of the twelve orders are spread over more than one slot")]
    public void ThenTheShipmentsOfTwelveOrdersUseMoreThanOneSlot()
    {
        var found = slotsOf(string.Join(",", Enumerable.Range(1, 12).Select(x => $"shipment order-{x}/ship-1")));
        SpecAssert.Fact(found.All(x => x.Slot != null), "every shipment is held in memory");
        SpecAssert.Fact(found.Select(x => x.Slot).Distinct().Count() > 1,
            "the shipments of different orders use more than one slot");
    }

    [Then("the registry names one slot for the {actors}")]
    public async Task ThenTheRegistryNamesOneSlot(string actors)
    {
        var slots = new List<int>();
        foreach (var (_, identity) in slotsOf(actors))
        {
            var snapshot = await theRegistry.FindAsync(new Uri(identity));
            SpecAssert.Fact(snapshot != null, $"the registry finds {identity}");
            if (snapshot != null) slots.Add(snapshot.Slot);
        }

        SpecAssert.Check("slots the registry names", slots.Distinct().Count(), 1);
    }

    [Then("the {actorType} actor type is described as placed by {placement}")]
    public void ThenPlacedAs(Type actorType, string placement) =>
        SpecAssert.Check("placement", theRuntime.ActorRuntime()!.Describe(actorType)?.Placement ?? "none", placement);

    [Then("the topology's layout records {first} and {second}")]
    public void ThenTheLayoutRecords(string first, string second)
    {
        var runtime = theRuntime.ActorRuntime()!;
        var placement = runtime.LayoutOf(runtime.TypeFor(typeof(OrderLine))!.Topology).Placement;
        SpecAssert.Fact(placement.Contains(first), $"the layout records {first}");
        SpecAssert.Fact(placement.Contains(second), $"the layout records {second}");
    }

    [When("a service starts in which order lines have slots of their own, and are placed with their orders")]
    public async Task<Exception?> WhenAServiceWithOrderLinesOnSlotsOfTheirOwnStarts()
    {
        var backend = new PostgresqlActors();
        try
        {
            using var host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.Durability.Mode = DurabilityMode.Solo;
                    opts.Discovery.DisableConventionalDiscovery();
                    backend.PersistMessages(opts, "actor_specs_placement_refused");
                    foreach (var type in new[] { typeof(PurchaseOrder), typeof(OrderLine) })
                    {
                        opts.Discovery.IncludeType(type);
                        opts.AddSagaType(type);
                    }

                    opts.UseActors(actors =>
                    {
                        actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("placement-refused", 2));
                        actors.ForActor<OrderLine>(x =>
                        {
                            x.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("lines", 2));
                            x.PlaceWith<PurchaseOrder>(id => id.Split('/')[0]);
                        });
                    });
                }).StartAsync();

            await host.StopAsync();
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    [Then("the service is refused at startup because the type it is placed with {reason}")]
    public void ThenRefusedBecause(Exception? failure, string reason)
    {
        var refusal = failure as InvalidActorException ?? failure?.InnerException as InvalidActorException;
        SpecAssert.Fact(refusal != null, "the service is refused with an InvalidActorException");
        SpecAssert.Fact(refusal?.Message.Contains(reason) == true, $"the refusal says the type it is placed with {reason}");
    }
}
