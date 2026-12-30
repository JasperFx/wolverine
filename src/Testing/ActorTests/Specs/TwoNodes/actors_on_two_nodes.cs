using Bobcat;
using Bobcat.Xunit;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs.TwoNodes;

// Two nodes of one application, "one" and "two". A Beacon writes down the node that handled each of its messages
[BobcatFeature("Actors on a cluster of two nodes")]
[Collection<HostOf<actors_on_two_nodes, TwoNodeSpecHost>>]
public abstract class actors_on_two_nodes : TwoNodeActorSpec
{
    private readonly Guid theBeacon;

    protected actors_on_two_nodes(TwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("one");
    }

    [BobcatRule("Each slot is owned by one node at a time, and the slots are spread over the nodes")]
    public class one_owner_for_each_slot(TwoNodeSpecHost app) : actors_on_two_nodes(app)
    {
        [BobcatSpec]
        public void the_slots_are_spread_over_the_nodes()
        {
            ThenSlotsOwnedBy("one", 1);
            ThenSlotsOwnedBy("two", 1);
        }
    }

    [BobcatRule("A message sent from any node is handled on the node that owns the actor's slot")]
    public class sending_from_any_node(TwoNodeSpecHost app) : actors_on_two_nodes(app)
    {
        [BobcatSpec]
        public async Task a_message_sent_from_another_node_is_handled_on_the_owner()
        {
            GivenOwnedBy("one", theBeacon);
            await GivenSentFrom(new LightBeacon(theBeacon), "one");

            await WhenSentFrom(new Signal(theBeacon), "two");

            await ThenHandledOn(theBeacon, "one, one");
            await ThenInMemoryOn(theBeacon, "one");
            await ThenNotInMemoryOn(theBeacon, "two");
        }
    }

    [BobcatRule("The owner of a slot on a database queue reads the queue every 250 milliseconds, so a message from another node does not wait long")]
    public class a_message_from_another_node_does_not_wait_long(TwoNodeSpecHost app) : actors_on_two_nodes(app)
    {
        // GH-7113. At the 5 seconds every other database queue is read at, these take 15 seconds or more: each of them
        // is sent just after a read
        [BobcatSpec]
        public async Task messages_from_another_node_arrive_within_moments()
        {
            GivenOwnedBy("one", theBeacon);
            await GivenSentFrom(new LightBeacon(theBeacon), "one");

            await WhenSignalledInTurnFrom("two", theBeacon, 4);

            ThenTheSignalsTookLessThan("5 seconds");
            await ThenHandledOn(theBeacon, "one, one, one, one, one");
        }
    }

    [BobcatRule("An actor's first message can come from a node that does not own its slot")]
    public class starting_from_any_node(TwoNodeSpecHost app) : actors_on_two_nodes(app)
    {
        [BobcatSpec]
        public async Task an_actor_is_started_from_another_node()
        {
            GivenOwnedBy("one", theBeacon);

            await WhenSentFrom(new LightBeacon(theBeacon), "two");

            await ThenHandledOn(theBeacon, "one");
            await ThenRegisteredAs(typeof(Beacon), theBeacon, ActorStatus.Active);
        }
    }

    [BobcatRule("An ask reaches the actor on whichever node owns its slot, and the answer comes back to the caller")]
    public class asking_across_nodes(TwoNodeSpecHost app) : actors_on_two_nodes(app)
    {
        // GH-6939. Pending in ask_through_the_mailbox.cs until GH-7088, which found that the answer never came back
        [BobcatSpec]
        public async Task an_ask_from_another_node_is_answered_by_the_owner()
        {
            GivenOwnedBy("one", theBeacon);
            await GivenSentFrom(new LightBeacon(theBeacon), "one");

            await WhenAskedFrom("two", new WhereWereYouLit(theBeacon));

            ThenTheAnswerIs("lit on one, asked on one");
        }
    }

    [BobcatRule("Over the database control queue, an ask of an actor on another node waits 15 seconds unless the caller says otherwise")]
    public class the_default_wait_across_nodes(TwoNodeSpecHost app) : actors_on_two_nodes(app)
    {
        // The nodes of this cluster have no broker, so the answer comes back through the database control queue
        [BobcatSpec]
        public async Task an_ask_of_another_node_leaves_time_for_the_database_control_queue()
        {
            GivenOwnedBy("one", theBeacon);
            await GivenSentFrom(new LightBeacon(theBeacon), "one");

            await WhenAskedWithNoTimeoutFrom("two", new WatchTheHorizon(theBeacon));

            ThenTheAskTimedOut("15 seconds");
        }
    }

    [BobcatRule("InvokeAsync() runs an actor's message on the node that invoked it, whichever node owns the actor's slot")]
    public class invoking_stays_on_the_calling_node(TwoNodeSpecHost app) : actors_on_two_nodes(app)
    {
        [BobcatSpec]
        public async Task an_invoked_message_runs_on_the_node_that_invoked_it()
        {
            GivenOwnedBy("one", theBeacon);
            await GivenSentFrom(new LightBeacon(theBeacon), "one");

            await WhenInvokedOn(new Signal(theBeacon), "two");

            await ThenHandledOn(theBeacon, "one, two");
            await ThenNotInMemoryOn(theBeacon, "two");
        }
    }

    [BobcatRule("An operator can pause an actor from a node that does not own its slot")]
    public class pausing_across_nodes(TwoNodeSpecHost app) : actors_on_two_nodes(app)
    {
        [BobcatSpec]
        public async Task an_operator_pauses_an_actor_from_another_node()
        {
            GivenOwnedBy("one", theBeacon);
            await GivenSentFrom(new LightBeacon(theBeacon), "one");

            await WhenPausedFrom("two", theBeacon, "maintenance");

            ThenAnswered(ActorControlOutcome.Accepted);
            await ThenRegisteredAs(typeof(Beacon), theBeacon, ActorStatus.Paused);
        }
    }

    [BobcatRule("An operator can drop an actor from memory from a node that does not own its slot")]
    public class passivating_across_nodes(TwoNodeSpecHost app) : actors_on_two_nodes(app)
    {
        [BobcatSpec]
        public async Task an_operator_drops_an_actor_from_memory_from_another_node()
        {
            GivenOwnedBy("one", theBeacon);
            await GivenSentFrom(new LightBeacon(theBeacon), "one");

            await WhenPassivatedFrom("two", theBeacon);

            ThenAnswered(ActorControlOutcome.Accepted);
            await ThenNotInMemoryOn(theBeacon, "one");
            await ThenRegisteredAs(typeof(Beacon), theBeacon, ActorStatus.Passivated);
        }
    }
}

// Node two is the one that stops, so each specification here has a cluster of its own. The nodes judge each other's
// health on the application's clock, so the clock is only moved once node two is gone
[BobcatFeature("A node of the cluster stops")]
[BobcatRule("When a node stops, its slots start on a surviving node, and its actors and their reminders carry on there")]
public class a_node_of_the_cluster_stops : TwoNodeActorSpec, IClassFixture<TwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_node_of_the_cluster_stops(TwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task a_stopped_nodes_actors_and_reminders_carry_on_on_the_surviving_node()
    {
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "one");
        await GivenSentFrom(new DimLater(theBeacon), "one");

        await WhenNodeStops("two", "one");

        ThenSlotsOwnedBy("one", 2);
        await ThenInMemoryOn(theBeacon, "one");

        await WhenSentFrom(new Signal(theBeacon), "one");
        await ThenHandledOn(theBeacon, "two, two, one");

        await WhenTimePassesOn("15 minutes", "one");
        await ThenDimmedOn(theBeacon, "one");
    }
}
