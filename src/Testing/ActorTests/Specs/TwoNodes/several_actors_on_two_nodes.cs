using System.Globalization;
using Bobcat;
using Bobcat.Engine;
using Bobcat.Runtime;
using Bobcat.Xunit;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Bobcat;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests.Specs.TwoNodes;

/// <summary>
///     The cluster of <see cref="TwoNodeSpecHost" /> with more actor types on its slots: the relays, pumps, orders and
///     credit accounts of the specifications for one node, and order lines that are placed with their order
/// </summary>
public class SeveralActorsTwoNodeHost : TwoNodeSpecHost
{
    private static readonly Type[] ActorTypes =
        [typeof(Relay), typeof(Pump), typeof(ShopOrder), typeof(CreditAccount), typeof(PurchaseOrder), typeof(OrderLine)];

    protected override string Schema => "actor_specs_two_nodes_more";

    protected override void Configure(WolverineOptions opts)
    {
        foreach (var type in ActorTypes)
        {
            opts.Discovery.IncludeType(type);
            opts.AddSagaType(type);
        }

        opts.UseActors(actors => actors.ForActor<OrderLine>(x => x.PlaceWith<PurchaseOrder>(id => id.Split('/')[0])));
    }
}

// What the specifications for one node cannot show: each of these is about two actors, or an actor and its caller, that
// are on different nodes
[BobcatFeature("Several actors on a cluster of two nodes")]
[Collection<HostOf<several_actors_on_two_nodes, SeveralActorsTwoNodeHost>>]
public abstract class several_actors_on_two_nodes(SeveralActorsTwoNodeHost app) : TwoNodeActorSpec(app), IAsyncDisposable
{
    private readonly List<Guid> _shutValves = [];

    // A pump held in the middle of a reading would otherwise hold up its node's stop
    public ValueTask DisposeAsync()
    {
        foreach (var id in _shutValves) Valve.Open(id);
        return ValueTask.CompletedTask;
    }

    [BobcatRule("An ask that would make two actors wait on each other is refused, on whichever nodes they are")]
    public class a_circle_across_nodes(SeveralActorsTwoNodeHost app) : several_actors_on_two_nodes(app)
    {
        [BobcatSpec]
        public async Task a_cycle_is_caught_when_the_actors_are_on_different_nodes()
        {
            var relayA = idOwnedBy(typeof(Relay), "one");
            var relayB = idOwnedBy(typeof(Relay), "two");

            // A asks B, and B, to answer, asks A
            await WhenSentFrom(new PassAlong(relayA, [relayB, relayA]), "one");

            await ThenRelayOutcomes(relayB, "refused: Cycle");
            await ThenRelayOutcomes(relayA, "answered");
            await ThenHeldOnlyOn("two", typeof(Relay), relayB);
        }
    }

    [BobcatRule("The deepest mailboxes are those of the whole cluster, whichever node is asked")]
    public class the_deepest_mailboxes(SeveralActorsTwoNodeHost app) : several_actors_on_two_nodes(app)
    {
        [BobcatSpec]
        public async Task the_deepest_mailboxes_across_two_nodes()
        {
            var pumpA = idOwnedBy(typeof(Pump), "one");
            var pumpB = idOwnedBy(typeof(Pump), "two");
            await GivenBusyPumpWithReadingsWaiting(pumpA, "one", 5);
            await GivenBusyPumpWithReadingsWaiting(pumpB, "two", 2);

            await WhenDeepestAskedForOn("one", 2);

            ThenDeepestAre((pumpA, 5), (pumpB, 2));
        }
    }

    [BobcatRule("An actor's last saved state can be read on a node that does not own the actor")]
    public class reading_state_across_nodes(SeveralActorsTwoNodeHost app) : several_actors_on_two_nodes(app)
    {
        [BobcatSpec]
        public async Task the_saved_state_is_read_on_a_node_that_does_not_own_the_actor()
        {
            var theBeacon = IdOfABeaconOwnedBy("two");
            await GivenSentFrom(new LightBeacon(theBeacon), "two");
            await GivenSentFrom(new Signal(theBeacon), "two");

            await WhenBeaconReadOn("one", theBeacon);

            ThenTheBeaconReadWasHandledOn("two, two");
            await ThenNotInMemoryOn(theBeacon, "one");
        }
    }

    [BobcatRule("The reply to an actor's request comes back to that actor's own mailbox, on the node that owns it")]
    public class asking_and_answering_across_nodes(SeveralActorsTwoNodeHost app) : several_actors_on_two_nodes(app)
    {
        [BobcatSpec]
        public async Task asker_and_answerer_on_different_nodes()
        {
            var theOrder = idOwnedBy(typeof(ShopOrder), "one");
            var theCustomer = idOwnedBy(typeof(CreditAccount), "two");
            await GivenSentFrom(new OpenCreditAccount(theCustomer, CreditStance.Approve), "two");

            await WhenSentFrom(new PlaceOrder(theOrder, theCustomer), "one");

            await ThenTheOrdersLogIs(theOrder, "approved for the customer");
            await ThenHeldOnlyOn("one", typeof(ShopOrder), theOrder);
            await ThenHeldOnlyOn("two", typeof(CreditAccount), theCustomer);
        }
    }

    [BobcatRule("A message between actors that share a slot never leaves the node")]
    public class messages_within_a_slot(SeveralActorsTwoNodeHost app) : several_actors_on_two_nodes(app)
    {
        [BobcatSpec]
        public async Task an_order_line_reaches_its_order_without_leaving_the_node()
        {
            var theOrder = orderOwnedBy("one");
            await GivenSentFrom(new OpenPurchaseOrder(theOrder), "one");
            await GivenSentFrom(new AddOrderLine($"{theOrder}/line-4"), "one");

            await WhenSentFrom(new PackOrderLine($"{theOrder}/line-4"), "one");

            await ThenTheOrderHasPacked(theOrder, $"{theOrder}/line-4");
            ThenSentOnlyWithinTheNode<OrderLinePacked>();
        }
    }

    [BobcatRule("The slot of an actor is worked out from its identity alone, on every node")]
    public class no_lookup(SeveralActorsTwoNodeHost app) : several_actors_on_two_nodes(app)
    {
        [BobcatSpec]
        public async Task every_sender_works_out_the_same_slot_without_a_lookup()
        {
            var theOrder = orderOwnedBy("one");
            var theLine = $"{theOrder}/line-4";
            await GivenSentFrom(new OpenPurchaseOrder(theOrder), "one");
            await GivenSentFrom(new AddOrderLine(theLine), "two");
            await GivenSentFrom(new PackOrderLine(theLine), "one");

            await WhenSentFrom(new PackOrderLine(theLine), "two");

            await ThenTheLineWasPacked(theLine, 2);
            await ThenHeldOnlyOn("one", typeof(OrderLine), theLine);
        }
    }

    // ---- helpers ---------------------------------------------------------------------------

    private static (ActorSlot Slot, string Identity) slotOf(IHost node, Type actorType, object id)
    {
        var actors = node.GetRuntime().ActorRuntime()!;
        var type = actors.TypeFor(actorType)!;
        var identity = ActorIdentity.UriFor(type.Alias, id).ToString();
        return (actors.SlotFor(type, identity, null), identity);
    }

    private Guid idOwnedBy(Type actorType, string node)
    {
        while (true)
        {
            var candidate = Guid.NewGuid();
            if (slotOf(App.Node(node), actorType, candidate).Slot.IsOwned) return candidate;
        }
    }

    private string orderOwnedBy(string node)
    {
        while (true)
        {
            var candidate = $"order-{Guid.NewGuid():N}";
            if (slotOf(App.Node(node), typeof(PurchaseOrder), candidate).Slot.IsOwned) return candidate;
        }
    }

    private bool isHeldOn(string node, Type actorType, object id)
    {
        var (slot, identity) = slotOf(App.Node(node), actorType, id);
        return slot.TryFind(identity, out var activation) && activation.IsLoaded;
    }

    private int waitingOn(string node, Guid pump)
    {
        var (slot, identity) = slotOf(App.Node(node), typeof(Pump), pump);
        return slot.TryFind(identity, out var activation) ? activation.QueueCount : 0;
    }

    private IActorRegistry registryOf(string node) => App.Node(node).Services.GetRequiredService<IActorRegistry>();

    // ---- steps -----------------------------------------------------------------------------

    [Given("the pump {id}, on node {node}, is in the middle of a slow reading with {count} more waiting")]
    public async Task GivenBusyPumpWithReadingsWaiting(Guid id, string node, int count)
    {
        await GivenSentFrom(new InstallPump(id), node);

        Valve.Shut(id);
        _shutValves.Add(id);
        var bus = App.Node(node).MessageBus();
        await bus.SendAsync(new PumpReadingSlowly(id, 1.0));
        await SpecAssert.EventuallyAsync("slow readings running", () => Valve.WaitingAt(id), 1, timeout: 30.Seconds());

        for (var i = 0; i < count; i++) await bus.SendAsync(new PumpReading(id, i));
        await SpecAssert.EventuallyAsync("waiting in the mailbox", () => waitingOn(node, id), count, timeout: 30.Seconds());
    }

    private IReadOnlyList<ActorMailboxDepth> _deepest = [];

    [When("the {count} deepest mailboxes are asked for on node {node}")]
    public async Task WhenDeepestAskedForOn(string node, int count) =>
        _deepest = await registryOf(node).DeepestMailboxesAsync(count);

    [Then("the deepest mailboxes are {expected}")]
    public void ThenDeepestAre(params (Guid Pump, int Depth)[] expected) =>
        SpecAssert.Check("deepest", string.Join(", ", _deepest.Select(x => $"{x.Actor} with {x.Depth}")),
            string.Join(", ", expected.Select(x => $"{ActorIdentity.UriFor("pump", x.Pump)} with {x.Depth}")));

    private Beacon? _beacon;

    [When("the state of the beacon {id} is read on node {node}")]
    public async Task WhenBeaconReadOn(string node, Guid id) => _beacon = await registryOf(node).StateAsync<Beacon>(id);

    [Then("the answer is a beacon whose messages were handled on nodes {nodes}")]
    public void ThenTheBeaconReadWasHandledOn(string nodes) =>
        SpecAssert.Check("handled on", string.Join(", ", _beacon?.HandledOn ?? []), nodes);

    [Then("the relay {id} wrote down {outcomes}")]
    public Task ThenRelayOutcomes(Guid id, string outcomes) =>
        SpecAssert.EventuallyAsync("outcomes",
            async () => string.Join(", ", (await theRegistry.StateAsync<Relay>(id))?.Outcomes ?? []), outcomes,
            timeout: 30.Seconds());

    [Then("the order {id} has the log {log}")]
    public Task ThenTheOrdersLogIs(Guid id, string log) =>
        SpecAssert.EventuallyAsync("log",
            async () => string.Join("; ", (await theRegistry.StateAsync<ShopOrder>(id))?.Log ?? []), log, timeout: 30.Seconds());

    [Then("the order {id} knows that its line {line} was packed")]
    public Task ThenTheOrderHasPacked(string id, string line) =>
        SpecAssert.EventuallyAsync("packed",
            async () => string.Join(", ", (await theRegistry.StateAsync<PurchaseOrder>(id))?.Packed ?? []), line,
            timeout: 30.Seconds());

    [Then("the order line {id} was packed {count} times")]
    public Task ThenTheLineWasPacked(string id, int count) =>
        SpecAssert.EventuallyAsync("packed",
            async () => (await theRegistry.StateAsync<OrderLine>(id))?.TimesPacked.ToString(CultureInfo.InvariantCulture) ?? "(no line)",
            count.ToString(CultureInfo.InvariantCulture), timeout: 30.Seconds());

    [Then("the {actorType} {id} is held in memory on node {node}, and on no other")]
    public async Task ThenHeldOnlyOn(string node, Type actorType, object id)
    {
        await SpecAssert.EventuallyAsync($"held in memory on {node}", () => isHeldOn(node, actorType, id), true, timeout: 30.Seconds());
        foreach (var other in App.Running.Where(x => x != node))
        {
            SpecAssert.Check($"held in memory on {other}", isHeldOn(other, actorType, id), false);
        }
    }

    [Then("the message was handed to its actor on the same node, without going through the slot's queue")]
    public void ThenSentOnlyWithinTheNode<T>()
    {
        var sent = LastSession!.Sent.RecordsInOrder().Concat(LastSession.ExecutionFinished.RecordsInOrder())
            .Where(x => x.Envelope?.Message is T).Select(x => x.Envelope!.Destination?.Scheme ?? "(nowhere)").Distinct();
        SpecAssert.Check("sent over", string.Join(", ", sent), "local");
    }
}
