using ActorTests.Backends;
using ActorTests.Specs.TwoNodes;
using ActorTransportTests.Backends;
using Bobcat;
using Bobcat.Xunit;
using JasperFx.Core;
using Wolverine;

namespace ActorTransportTests.Specs;

// GH-7146 (7.5). Kafka's consumer group and Pulsar's exclusive subscription keep a second node from reading a slot, but
// not a frozen node from running what it had already read. So a node out of touch holds the actors of these slots too,
// as GH-7105 has it for the other brokers. The steps and the actor are those of the RabbitMQ specifications

/// <summary>The cluster of <see cref="TwoNodeSpecHost" />, with its slots on Kafka topics</summary>
public class KafkaTwoNodeSpecHost : TwoNodeSpecHost
{
    protected override PostgresqlActors Backend { get; } = new KafkaActors();

    protected override string Schema => "actor_specs_two_nodes_kafka";

    // How often a slot looks for messages another node handed back
    protected override void Configure(WolverineOptions opts) => opts.Durability.ScheduledJobPollingTime = 1.Seconds();
}

/// <summary>The cluster of <see cref="TwoNodeSpecHost" />, with its slots on Pulsar topics</summary>
public class PulsarTwoNodeSpecHost : TwoNodeSpecHost
{
    protected override PostgresqlActors Backend { get; } = new PulsarActors();

    protected override string Schema => "actor_specs_two_nodes_pulsar";

    protected override void Configure(WolverineOptions opts) => opts.Durability.ScheduledJobPollingTime = 1.Seconds();
}

// Each specification has a cluster of its own, as on RabbitMQ

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
[BobcatFeature("An owner that was out of touch, on Kafka and Pulsar")]
[BobcatRule("A node that wakes up after its Kafka slots were given away runs nothing it had already read, and the new owner does")]
public class a_node_that_wakes_up_on_kafka : OutOfTouchSpec, IClassFixture<KafkaTwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_node_that_wakes_up_on_kafka(KafkaTwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task messages_a_woken_node_had_read_from_kafka_are_handled_by_the_new_owner()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        await GivenInMemoryOn(theBeacon, "two");
        GivenHealthChecksStop("two");
        await GivenTheSlotGivenTo(theBeacon, "one");
        await GivenTheSlotStaysOn(theBeacon, "one");

        await WhenItGoesOnWith("two", new Flash(theBeacon, 1), new Flash(theBeacon, 2));

        await ThenNotFlashedOn("2 seconds", theBeacon, "two");
        await ThenNotInMemoryOn(theBeacon, "two");

        WhenHealthChecksGoOn("two");

        await ThenFlashed(theBeacon, "1 on one, 2 on one");
        await ThenNoLongerOwned("two", theBeacon);
        await ThenNothingDeadLettered();
    }
}

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
[BobcatFeature("An owner that was out of touch, on Kafka and Pulsar")]
[BobcatRule("After an outage of the message store a node finds its Kafka or Pulsar slots still its own, and goes on by itself")]
public class an_outage_of_the_message_store_on_kafka : OutOfTouchSpec, IClassFixture<KafkaTwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public an_outage_of_the_message_store_on_kafka(KafkaTwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task a_kafka_slot_does_not_move_and_what_was_held_is_handled_where_it_was()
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

// On Pulsar the new owner can't start the slot's listener while the frozen node still holds the exclusive subscription, so
// it never writes its assignment. The woken node finds the slot is nobody's, takes it back, and runs what it held: once each,
// in order, and only after it knows
[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
[BobcatFeature("An owner that was out of touch, on Kafka and Pulsar")]
[BobcatRule("On Pulsar a woken node runs nothing it had already read until the message store says whose slot it is")]
public class a_node_that_wakes_up_on_pulsar : OutOfTouchSpec, IClassFixture<PulsarTwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_node_that_wakes_up_on_pulsar(PulsarTwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task messages_a_woken_node_had_read_from_pulsar_wait_until_it_knows_whose_slot_it_is()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        await GivenInMemoryOn(theBeacon, "two");
        GivenHealthChecksStop("two");
        await GivenTheSlotGivenTo(theBeacon, "one");

        await WhenItGoesOnWith("two", new Flash(theBeacon, 1), new Flash(theBeacon, 2));

        await ThenNotFlashedOn("2 seconds", theBeacon, "two");
        await ThenNotInMemoryOn(theBeacon, "two");

        WhenHealthChecksGoOn("two");

        await ThenFlashed(theBeacon, "1 on two, 2 on two");
        await ThenNothingDeadLettered();
    }
}

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
[BobcatFeature("An owner that was out of touch, on Kafka and Pulsar")]
[BobcatRule("After an outage of the message store a node finds its Kafka or Pulsar slots still its own, and goes on by itself")]
public class an_outage_of_the_message_store_on_pulsar : OutOfTouchSpec, IClassFixture<PulsarTwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public an_outage_of_the_message_store_on_pulsar(PulsarTwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task a_pulsar_slot_does_not_move_and_what_was_held_is_handled_where_it_was()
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
