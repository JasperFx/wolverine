using Bobcat;
using Bobcat.Xunit;
using Wolverine;
using Wolverine.Bobcat;
using Wolverine.Postgresql.Transport;

namespace ActorTests.Specs.TwoNodes;

/// <summary>The cluster of <see cref="TwoNodeSpecHost" />, with PostgreSQL queue notifications turned on</summary>
public class NotifiedTwoNodeSpecHost : TwoNodeSpecHost
{
    protected override string Schema => "actor_specs_two_nodes_notified";

    protected override void Configure(WolverineOptions opts)
    {
        // What EnableQueueNotifications() sets
        opts.Transports.GetOrCreate<PostgresqlTransport>().EnableQueueNotifications = true;
    }
}

// GH-7113. Two nodes of one application, "one" and "two"
[BobcatFeature("Actors on a cluster of two nodes with queue notifications")]
[BobcatRule("With PostgreSQL's queue notifications on, a message wakes the slot's owner, and the queue is only read every 5 seconds in between")]
public class queue_notifications_on_two_nodes : TwoNodeActorSpec, IClassFixture<NotifiedTwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public queue_notifications_on_two_nodes(NotifiedTwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("one");
    }

    [BobcatSpec]
    public async Task a_message_from_another_node_wakes_the_slots_owner()
    {
        GivenOwnedBy("one", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "one");
        ThenTheSlotIsReadEvery("one", theBeacon, "5 seconds");

        await WhenSignalledInTurnFrom("two", theBeacon, 4);

        ThenTheSignalsTookLessThan("5 seconds");
        await ThenHandledOn(theBeacon, "one, one, one, one, one");
    }
}
