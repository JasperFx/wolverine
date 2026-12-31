using ActorTests.Backends;
using Bobcat;
using Bobcat.Engine;
using Bobcat.Xunit;
using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Bobcat;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace ActorTests.Specs.TwoNodes;

// GH-7105 (7.5). A node that was frozen (a paused VM, SIGSTOP, a laptop's sleep) wakes up with the actors it had in memory,
// next to the node its slots were given to meanwhile. Slots on database queues have the fence for that; RabbitMQ and most
// brokers have nothing. So a node whose own health check is too old holds its actors until it knows it still owns them.
//
// Nothing is frozen for real here: a node's health checks are held back, and everything else in it runs on, which is what
// the cluster sees of a node that has just woken up

/// <summary>The cluster of <see cref="TwoNodeSpecHost" />, with its slots on RabbitMQ queues</summary>
public class RabbitMqTwoNodeSpecHost : TwoNodeSpecHost
{
    protected override PostgresqlActors Backend { get; } = new RabbitMqActors();

    protected override string Schema => "actor_specs_two_nodes_rmq";

    // How often a slot looks for messages another node handed back
    protected override void Configure(WolverineOptions opts) => opts.Durability.ScheduledJobPollingTime = 1.Seconds();
}

/// <summary>The same, with <see cref="ActorOptions.HoldSlotsWhenOutOfTouch" /> turned off</summary>
public class HeedlessTwoNodeSpecHost : RabbitMqTwoNodeSpecHost
{
    protected override string Schema => "actor_specs_two_nodes_heedless";

    protected override void Configure(WolverineOptions opts)
    {
        base.Configure(opts);
        opts.UseActors(actors => actors.HoldSlotsWhenOutOfTouch = false);
        opts.Policies.OnException<ConcurrencyException>().RetryTimes(3);
    }
}

/// <summary>GH-7105. The steps about a node whose health checks stop for a while</summary>
public abstract class OutOfTouchSpec(TwoNodeSpecHost app) : HungOwnerSpec(app)
{
    private readonly Dictionary<string, TaskCompletionSource> _frozen = new();

    private NodeAgentController controllerOf(string node) => App.Node(node).GetRuntime().NodeController!;

    private IListeningAgent listenerOf(string node, Guid id) =>
        App.Node(node).GetRuntime().Endpoints.FindListeningAgent(slotOf(App.Node(node), id).External.Uri)!;

    private async Task<string> flashesOfAsync(Guid id) => string.Join(", ", (await storedBeaconAsync(id))?.Flashes ?? []);

    // What the documentation promises: up to a second until the health check is tried again, one health check period, and
    // what an order can wait in a control queue that is polled. Then the slot's owner looks for messages handed back to it
    private void allowForTheHold()
    {
        var options = theRuntime.Options;
        var hold = 1.Seconds() + options.Durability.HealthCheckPollingTime;
        if (options.Transports.NodeControlEndpoint is IPolledControlEndpoint polled) hold += polled.MaximumPollDelay;

        Timeout += hold + options.Durability.ScheduledJobPollingTime;
    }

    private static string describe(string flashes) => flashes.Length == 0 ? "(none)" : flashes;

    // ---- arrange ---------------------------------------------------------------------------

    [Given("node {node} is frozen, and its health checks stop")]
    public void GivenHealthChecksStop(string node)
    {
        var frozen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _frozen[node] = frozen;

        var controller = controllerOf(node);
        controller.BeforeHeartbeatForTesting = _ => frozen.Task;

        _cleanUp.Add(() =>
        {
            controller.BeforeHeartbeatForTesting = null;
            frozen.TrySetResult();
            return Task.CompletedTask;
        });
    }

    [Given("the message store is away, and neither node can write a health check")]
    public async Task GivenTheStoreIsAway()
    {
        foreach (var node in App.Running.ToArray())
        {
            var controller = controllerOf(node);
            controller.BeforeHeartbeatForTesting = _ => throw new TimeoutException("The message store is away");
            _cleanUp.Add(() =>
            {
                controller.BeforeHeartbeatForTesting = null;
                return Task.CompletedTask;
            });
        }

        // Longer than the three seconds after which a node of this cluster counts as gone
        await Task.Delay(4.Seconds());
    }

    // Two nodes share two slots evenly, so the leader would hand one of them back to the node that woke up
    [Given("the slot of the beacon {id} is to stay on node {node}")]
    public async Task GivenTheSlotStaysOn(Guid id, string node)
    {
        var restrictions = new AgentRestrictions([]);
        restrictions.PinAgent(ExclusiveListenerAgent.AgentUriFor(slotOf(App.Node(node), id).External),
            App.Node(node).GetRuntime().Options.Durability.AssignedNodeNumber);

        // Read by the leader in its next health check. Applied through the runtime it would be weighed at once, against the
        // nodes as they were before the frozen one was found gone, and wait for an answer from that one
        await App.Node("one").GetRuntime().Storage.Nodes.PersistAgentRestrictionsAsync(restrictions.Current.ToArray(),
            CancellationToken.None);
    }

    [Given("{flash} is being handled on node {node}")]
    public async Task GivenBeingHandled(SlowFlash flash, string node)
    {
        Shutters.Close(flash.BeaconId, node);
        _cleanUp.Add(() =>
        {
            Shutters.Open(flash.BeaconId, node);
            return Task.CompletedTask;
        });

        await App.Node(node).MessageBus().SendAsync(flash);
        await SpecAssert.EventuallyAsync("being handled", () => Shutters.WaitingAt(flash.BeaconId, node), 1, timeout: Timeout);
    }

    // As an error policy or an outage of the message store pauses it. The slot stays this node's meanwhile
    [Given("node {node} pauses its listener for the slot of the beacon {id} for {time}")]
    public async Task GivenTheListenerPaused(string node, Guid id, string time)
    {
        await ((IListenerCircuit)listenerOf(node, id)).PauseAsync(Elapsed.Parse(time));
        SpecAssert.Check($"the listener on node {node}", listenerOf(node, id).Status, ListeningStatus.Paused);
    }

    [Given("the beacon {id} has flashed {flashes}")]
    public Task GivenFlashed(Guid id, string flashes) => ThenFlashed(id, flashes);

    // ---- act -------------------------------------------------------------------------------

    [When("node {node} wakes up, and goes on with {first} and {second} before anything else")]
    public async Task WhenItGoesOnWith(string node, object first, object second)
    {
        await App.Node(node).MessageBus().SendAsync(first);
        await App.Node(node).MessageBus().SendAsync(second);
    }

    [When("the pause of node {node}'s listener for the slot of the beacon {id} is over, and it listens again")]
    public Task WhenThePauseIsOver(string node, Guid id) =>
        SpecAssert.EventuallyAsync($"the listener on node {node}", () => listenerOf(node, id).Status,
            ListeningStatus.Accepting, timeout: Timeout);

    [When("node {node} writes a health check again")]
    public void WhenHealthChecksGoOn(string node)
    {
        allowForTheHold();
        controllerOf(node).BeforeHeartbeatForTesting = null;
        _frozen[node].TrySetResult();
    }

    [When("the inbox messages of node {node} are handed back, as its peers do for a node they take for gone")]
    public Task WhenHandedBack(string node)
    {
        var runtime = App.Node(node).GetRuntime();
        return runtime.Storage.Admin.ReleaseAllOwnershipAsync(runtime.Options.Durability.AssignedNodeNumber);
    }

    [When("the message store is back")]
    public void WhenTheStoreIsBack()
    {
        allowForTheHold();
        foreach (var node in App.Running.ToArray()) controllerOf(node).BeforeHeartbeatForTesting = null;
    }

    [When("the handler of the beacon {id} that was running on node {node} finishes")]
    public void WhenTheHandlerFinishes(Guid id, string node) => Shutters.Open(id, node);

    [When("the handler of the beacon {id} that was running on node {node} fails with a version conflict, every time it runs")]
    public async Task WhenTheHandlerKeepsLosing(Guid id, string node)
    {
        Shutters.Open(id, node, new ConcurrencyException(typeof(Beacon), id));

        // As long as it takes to run it again a few times
        await Task.Delay(1.Seconds());
    }

    [When("the handler of the beacon {id} that was running on node {node} fails with {message}, every time it runs")]
    public async Task WhenTheHandlerKeepsFailing(Guid id, string node, string message)
    {
        Shutters.Open(id, node, new InvalidOperationException(message));

        // As long as it takes to run it again a few times
        await Task.Delay(1.Seconds());
    }

    [When("nothing else saves the beacon {id} on node {node} any more")]
    public void WhenNothingElseSaves(Guid id, string node) => Shutters.Open(id, node);

    [When("{time} later, node {node} wakes up and looks for due reminders before anything else")]
    public Task WhenItLooksForReminders(string time, string node) => WhenTimePassesOn(time, node);

    [When("the slots of node {node} look for due reminders")]
    public async Task WhenRemindersAreLookedForOn(string node)
    {
        // The jump in time is a gap in this node's health checks too, so it first makes sure of its slots
        var actors = App.Node(node).GetRuntime().ActorRuntime()!;
        await SpecAssert.EventuallyAsync("reminders sent", () => actors.FireDueReminders(), 1, timeout: Timeout);
    }

    // ---- assert ----------------------------------------------------------------------------

    [Then("the beacon {id} flashed {flashes}")]
    public Task ThenFlashed(Guid id, string flashes) =>
        SpecAssert.EventuallyAsync("flashes", () => flashesOfAsync(id), flashes, timeout: Timeout);

    [Then("the beacon {id} flashed {flashes}, in either order")]
    public Task ThenFlashedInEitherOrder(Guid id, string flashes) =>
        SpecAssert.EventuallyAsync("flashes",
            async () => string.Join(", ", ((await storedBeaconAsync(id))?.Flashes ?? []).Order()), flashes, timeout: Timeout);

    [Then("after {time}, the flashes of the beacon {id} are still {flashes}")]
    public async Task ThenStillFlashed(string time, Guid id, string flashes)
    {
        // Nothing is meant to happen in the meantime, so this waits a fixed time and no longer
        await Task.Delay(Elapsed.Parse(time));
        SpecAssert.Check("flashes", describe(await flashesOfAsync(id)), flashes);
    }

    [Then("after {time}, the beacon {id} has not flashed on node {node}")]
    public async Task ThenNotFlashedOn(string time, Guid id, string node)
    {
        await Task.Delay(Elapsed.Parse(time));
        var flashes = (await storedBeaconAsync(id))?.Flashes ?? [];
        SpecAssert.Check($"flashes on {node}", describe(string.Join(", ", flashes.Where(x => x.EndsWith($" on {node}")))), "(none)");
    }

    [Then("after {time}, no node has taken the {count} messages for itself")]
    public async Task ThenNotTakenBack(string time, int count)
    {
        await Task.Delay(Elapsed.Parse(time));
        var incoming = await theRuntime.Storage.Admin.AllIncomingAsync();
        SpecAssert.Check("messages for any node",
            incoming.Count(x => x.Status == EnvelopeStatus.Incoming && x.OwnerId == TransportConstants.AnyNode), count);
    }

    [Then("the beacon {id} was not dimmed")]
    public async Task ThenNotDimmed(Guid id) =>
        SpecAssert.Check("dimmed on", (await storedBeaconAsync(id))?.DimmedOn ?? "(no beacon)", "");

    [Then("no message was dead-lettered")]
    public async Task ThenNothingDeadLettered()
    {
        var results = await theRuntime.Storage.DeadLetters.QueryAsync(
            new DeadLetterEnvelopeQuery { PageSize = 10 }, CancellationToken.None);
        SpecAssert.Check("dead letters",
            results.Envelopes.Count == 0 ? "(none)" : string.Join(", ", results.Envelopes.Select(x => $"{x.MessageType}: {x.ExceptionType}")),
            "(none)");
    }

    [Then("the slow flash of the beacon {id} has run {times} times on node {node}")]
    public Task ThenRan(Guid id, int times, string node) =>
        SpecAssert.EventuallyAsync("runs", () => Shutters.WaitingAt(id, node), times, timeout: Timeout);

    [Then("only {messageType} was dead-lettered, with {message}")]
    public async Task ThenOnlyDeadLettered(string messageType, string message)
    {
        await SpecAssert.EventuallyAsync("dead letters", async () =>
        {
            var results = await theRuntime.Storage.DeadLetters.QueryAsync(
                new DeadLetterEnvelopeQuery { PageSize = 10 }, CancellationToken.None);
            return string.Join(", ", results.Envelopes.Select(x => $"{x.MessageType.Split('.').Last()}: {x.ExceptionMessage}"));
        }, $"{messageType}: {message}", timeout: Timeout);
    }

    [Then("node {node} no longer owns the slot of the beacon {id}")]
    public Task ThenNoLongerOwned(string node, Guid id) =>
        SpecAssert.EventuallyAsync($"node {node} owns the slot", () => slotOf(App.Node(node), id).IsOwned, false, timeout: Timeout);

    [Then("after {time}, node {node} still does not listen to the slot of the beacon {id}")]
    public async Task ThenNotListening(string time, string node, Guid id)
    {
        await Task.Delay(Elapsed.Parse(time));
        SpecAssert.Check($"the listener on node {node}", listenerOf(node, id).Status, ListeningStatus.Stopped);
        SpecAssert.Check($"node {node} owns the slot", slotOf(App.Node(node), id).IsOwned, false);
    }

    [Then("node {node} still owns the slot of the beacon {id}")]
    public void ThenStillOwned(string node, Guid id) =>
        SpecAssert.Check($"node {node} owns the slot", slotOf(App.Node(node), id).IsOwned, true);
}

// GH-7105. As with the hung owner, each specification has a cluster of its own
[BobcatFeature("An owner that was out of touch")]
[BobcatRule("A node that wakes up after its slots were given away runs nothing for their actors, and what it holds goes to the new owner")]
public class a_message_on_a_node_that_wakes_up : OutOfTouchSpec, IClassFixture<RabbitMqTwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_message_on_a_node_that_wakes_up(RabbitMqTwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task messages_a_woken_node_still_holds_are_handled_by_the_new_owner_in_order()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        await GivenInMemoryOn(theBeacon, "two");
        GivenHealthChecksStop("two");
        await GivenTheSlotGivenTo(theBeacon, "one");
        await GivenTheSlotStaysOn(theBeacon, "one");

        await WhenItGoesOnWith("two", new Flash(theBeacon, 1), new Flash(theBeacon, 2));

        // Node one may handle them already: once node two is ejected, its messages are handed back
        await ThenNotFlashedOn("2 seconds", theBeacon, "two");
        await ThenNotInMemoryOn(theBeacon, "two");

        WhenHealthChecksGoOn("two");

        await ThenFlashed(theBeacon, "1 on one, 2 on one");
        await ThenNoLongerOwned("two", theBeacon);
        await ThenNothingDeadLettered();
    }
}

[BobcatFeature("An owner that was out of touch")]
[BobcatRule("A node that wakes up after its slots were given away runs nothing for their actors, and what it holds goes to the new owner")]
public class a_reminder_on_a_node_that_wakes_up : OutOfTouchSpec, IClassFixture<RabbitMqTwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_reminder_on_a_node_that_wakes_up(RabbitMqTwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task a_reminder_that_comes_due_on_a_woken_node_fires_on_the_new_owner()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        await GivenSentFrom(new DimLater(theBeacon), "two");
        GivenHealthChecksStop("two");
        await GivenTheSlotGivenTo(theBeacon, "one");
        await GivenTheSlotStaysOn(theBeacon, "one");

        await WhenItLooksForReminders("15 minutes", "two");

        await ThenNotDimmed(theBeacon);

        WhenHealthChecksGoOn("two");
        await WhenRemindersAreLookedForOn("one");

        await ThenDimmedOn(theBeacon, "one");
        await ThenNoLongerOwned("two", theBeacon);
    }
}

[BobcatFeature("An owner that was out of touch")]
[BobcatRule("A pause of the slot's listener changes nothing: when it ends the node still holds the slot, and it never brings back a slot that was given up")]
public class a_pause_that_ends_on_a_node_that_wakes_up : OutOfTouchSpec, IClassFixture<RabbitMqTwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_pause_that_ends_on_a_node_that_wakes_up(RabbitMqTwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task a_listener_that_starts_again_on_a_woken_node_does_not_end_the_hold()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        GivenHealthChecksStop("two");
        await GivenTheListenerPaused("two", theBeacon, "8 seconds");
        await GivenTheSlotGivenTo(theBeacon, "one");
        await GivenTheSlotStaysOn(theBeacon, "one");

        await WhenThePauseIsOver("two", theBeacon);
        await WhenItGoesOnWith("two", new Flash(theBeacon, 1), new Flash(theBeacon, 2));

        await ThenNotFlashedOn("2 seconds", theBeacon, "two");

        WhenHealthChecksGoOn("two");

        await ThenFlashed(theBeacon, "1 on one, 2 on one");
        await ThenNoLongerOwned("two", theBeacon);
        await ThenNothingDeadLettered();
    }
}

[BobcatFeature("An owner that was out of touch")]
[BobcatRule("A pause of the slot's listener changes nothing: when it ends the node still holds the slot, and it never brings back a slot that was given up")]
public class a_slot_given_up_during_a_pause : OutOfTouchSpec, IClassFixture<RabbitMqTwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_slot_given_up_during_a_pause(RabbitMqTwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task the_end_of_a_pause_does_not_bring_back_a_slot_the_node_gave_up()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        GivenHealthChecksStop("two");
        await GivenTheSlotGivenTo(theBeacon, "one");
        await GivenTheSlotStaysOn(theBeacon, "one");
        await WhenItGoesOnWith("two", new Flash(theBeacon, 1), new Flash(theBeacon, 2));
        await GivenTheListenerPaused("two", theBeacon, "15 seconds");

        WhenHealthChecksGoOn("two");

        await ThenFlashed(theBeacon, "1 on one, 2 on one");
        await ThenNoLongerOwned("two", theBeacon);
        await ThenNotListening("17 seconds", "two", theBeacon);
        await ThenNothingDeadLettered();
    }
}

[BobcatFeature("An owner that was out of touch")]
[BobcatRule("After an outage of the message store every node finds its slots still its own, and goes on by itself")]
public class an_outage_of_the_message_store : OutOfTouchSpec, IClassFixture<RabbitMqTwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public an_outage_of_the_message_store(RabbitMqTwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task no_slot_moves_and_what_was_held_is_handled_where_it_was()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        await GivenTheStoreIsAway();

        await WhenSentWithoutWaiting(new Flash(theBeacon, 1), "two");
        await WhenSentWithoutWaiting(new Flash(theBeacon, 2), "two");

        await ThenStillFlashed("1 second", theBeacon, "(none)");

        WhenTheStoreIsBack();

        await ThenFlashed(theBeacon, "1 on two, 2 on two");
        ThenStillOwned("two", theBeacon);
        await ThenNothingDeadLettered();
    }
}

[BobcatFeature("An owner that was out of touch")]
[BobcatRule("A node that does not know whether it still owns a slot takes none of the slot's messages back from the inbox")]
public class messages_handed_back_by_a_node_out_of_touch : OutOfTouchSpec, IClassFixture<RabbitMqTwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public messages_handed_back_by_a_node_out_of_touch(RabbitMqTwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task a_node_out_of_touch_takes_no_messages_back_from_the_inbox()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        await GivenTheStoreIsAway();

        await WhenSentWithoutWaiting(new Flash(theBeacon, 1), "two");
        await WhenSentWithoutWaiting(new Flash(theBeacon, 2), "two");

        await WhenHandedBack("two");

        await ThenNotTakenBack("3 seconds", 2);

        WhenTheStoreIsBack();

        await ThenFlashed(theBeacon, "1 on two, 2 on two");
        await ThenNothingDeadLettered();
    }
}

[BobcatFeature("An owner that was out of touch")]
[BobcatRule("A message that was already running when the node lost touch may finish, and its save counts only if no other node saved the actor meanwhile")]
public class a_message_that_ran_through_an_outage : OutOfTouchSpec, IClassFixture<RabbitMqTwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_message_that_ran_through_an_outage(RabbitMqTwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task a_running_message_finishes_and_the_next_one_waits()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        await GivenBeingHandled(new SlowFlash(theBeacon, 1), "two");
        await GivenTheStoreIsAway();
        await WhenSentWithoutWaiting(new Flash(theBeacon, 2), "two");

        WhenTheHandlerFinishes(theBeacon, "two");

        await ThenFlashed(theBeacon, "1 on two");
        await ThenStillFlashed("1 second", theBeacon, "1 on two");

        WhenTheStoreIsBack();

        await ThenFlashed(theBeacon, "1 on two, 2 on two");
        ThenStillOwned("two", theBeacon);
    }
}

[BobcatFeature("An owner that was out of touch")]
[BobcatRule("A message that was already running when the node lost touch may finish, and its save counts only if no other node saved the actor meanwhile")]
public class a_message_that_ran_while_its_slot_moved : OutOfTouchSpec, IClassFixture<RabbitMqTwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_message_that_ran_while_its_slot_moved(RabbitMqTwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task a_running_message_whose_slot_moved_counts_once_on_the_new_owner()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        await GivenBeingHandled(new SlowFlash(theBeacon, 1), "two");
        GivenHealthChecksStop("two");
        await GivenTheSlotGivenTo(theBeacon, "one");
        await GivenTheSlotStaysOn(theBeacon, "one");
        await GivenSentFrom(new Signal(theBeacon), "one");

        WhenTheHandlerFinishes(theBeacon, "two");
        WhenHealthChecksGoOn("two");

        await ThenFlashed(theBeacon, "1 on one");
        await ThenHandledOn(theBeacon, "two, one");
        await ThenNoLongerOwned("two", theBeacon);
        await ThenNothingDeadLettered();
    }
}

[BobcatFeature("An owner that was out of touch")]
[BobcatRule("A message that fails while the node does not know whether it still owns the slot waits with the others, and is not dead-lettered")]
public class a_message_that_fails_out_of_touch : OutOfTouchSpec, IClassFixture<RabbitMqTwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_message_that_fails_out_of_touch(RabbitMqTwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task a_version_conflict_out_of_touch_does_not_dead_letter_the_message()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        await GivenBeingHandled(new SlowFlash(theBeacon, 1), "two");
        await GivenTheStoreIsAway();
        await WhenSentWithoutWaiting(new Flash(theBeacon, 2), "two");

        await WhenTheHandlerKeepsLosing(theBeacon, "two");

        await ThenNothingDeadLettered();

        WhenNothingElseSaves(theBeacon, "two");
        WhenTheStoreIsBack();

        await ThenFlashed(theBeacon, "1 on two, 2 on two");
        await ThenNothingDeadLettered();
    }
}

[BobcatFeature("An owner that was out of touch")]
[BobcatRule("A message goes back at most once each time its node was out of touch. A second failure follows the usual error rules")]
public class a_message_that_fails_again_afterwards : OutOfTouchSpec, IClassFixture<RabbitMqTwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_message_that_fails_again_afterwards(RabbitMqTwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task a_message_that_fails_again_once_the_node_is_back_in_touch_is_dead_lettered()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        await GivenBeingHandled(new SlowFlash(theBeacon, 1), "two");
        await GivenTheStoreIsAway();
        await WhenSentWithoutWaiting(new Flash(theBeacon, 2), "two");

        await WhenTheHandlerKeepsFailing(theBeacon, "two", "The lamp is broken");

        await ThenRan(theBeacon, 1, "two");
        await ThenNothingDeadLettered();

        WhenTheStoreIsBack();

        await ThenOnlyDeadLettered("SlowFlash", "The lamp is broken");
        await ThenFlashed(theBeacon, "2 on two");
        await ThenRan(theBeacon, 2, "two");
    }
}

[BobcatFeature("An owner that was out of touch")]
[BobcatRule("With HoldSlotsWhenOutOfTouch turned off, a node that wakes up runs what it holds, next to the new owner")]
public class a_node_that_wakes_up_with_the_hold_turned_off : OutOfTouchSpec, IClassFixture<HeedlessTwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_node_that_wakes_up_with_the_hold_turned_off(HeedlessTwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task a_woken_node_handles_what_it_holds_when_the_hold_is_turned_off()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        GivenHealthChecksStop("two");
        await GivenTheSlotGivenTo(theBeacon, "one");
        await GivenTheSlotStaysOn(theBeacon, "one");

        await WhenItGoesOnWith("two", new Flash(theBeacon, 1), new Flash(theBeacon, 2));

        await ThenFlashed(theBeacon, "1 on two, 2 on two");
    }
}
