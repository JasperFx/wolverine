using ActorTests.Backends;
using JasperFx.Core;
using Bobcat;
using Bobcat.Xunit;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Bobcat;
using Wolverine.Transports;

namespace ActorTransportTests.Specs;

// GH-6938. The application of ActorSpecHost (ActorTests) with its slots on each slot transport. These specifications say
// what holds on every one of them; the backend tests in Slots/ prove the rest of the actor behaviour on each (GH-7095).
// Each class carries its transport's trait, so only that transport's gate runs it

/// <summary>The application of <see cref="ActorSpecHost" />, with its slots on Kafka topics</summary>
public class KafkaSlotsSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_slots_kafka";

    protected override IActorBackend Backend { get; } = new KafkaActors();
}

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
[BobcatFeature("Actors on Kafka topics")]
public class actors_on_kafka_slots(KafkaSlotsSpecHost app) : ActorSpec(app), IClassFixture<KafkaSlotsSpecHost>
{
    private readonly Guid theDevice = Guid.NewGuid();

    [BobcatSpec(Rule = "On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot")]
    public async Task readings_are_handled_in_order_on_kafka_slots()
    {
        await GivenReceived(new RegisterDevice(theDevice));

        await WhenReceived(new DeviceReading(theDevice, 20.5));
        await WhenReceived(new DeviceReading(theDevice, 21.0));
        await WhenReceived(new DeviceReading(theDevice, 21.5));

        await ThenDeviceReadings(theDevice, "20.5, 21.0, 21.5");
        ThenInMemory(typeof(Device), theDevice);
    }

    [BobcatSpec(Rule = "On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor")]
    public async Task a_reminder_fires_on_kafka_slots()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new RegisterDevice(theDevice));
        await GivenReceived(new DeviceReading(theDevice, 20.5));

        await WhenElapsed("15 minutes");

        await ThenDeviceIsOffline(theDevice);
    }

    // Actors wave 2: the call chain header shared by the ask (GH-6939) and request-then-continue (GH-6940)
    [BobcatSpec(Rule = "On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged")]
    public async Task the_call_chain_survives_kafka_slots()
    {
        var theSwitchboard = Guid.NewGuid();

        await WhenCallSentThroughTheSlotQueue(theSwitchboard, "actor://order/41 actor://customer/7");

        await ThenTheSwitchboardSawTheCallChains(theSwitchboard, $"actor://order/41 actor://customer/7 | {Switchboard.NoChain}");
    }
}

/// <summary>The application of <see cref="ActorSpecHost" />, with its slots on Amazon SQS queues</summary>
public class AmazonSqsSlotsSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_slots_sqs";

    protected override IActorBackend Backend { get; } = new AmazonSqsActors();
}

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
[BobcatFeature("Actors on Amazon SQS queues")]
public class actors_on_sqs_slots(AmazonSqsSlotsSpecHost app) : ActorSpec(app), IClassFixture<AmazonSqsSlotsSpecHost>
{
    private readonly Guid theDevice = Guid.NewGuid();

    [BobcatSpec(Rule = "On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot")]
    public async Task readings_are_handled_in_order_on_sqs_slots()
    {
        await GivenReceived(new RegisterDevice(theDevice));

        await WhenReceived(new DeviceReading(theDevice, 20.5));
        await WhenReceived(new DeviceReading(theDevice, 21.0));
        await WhenReceived(new DeviceReading(theDevice, 21.5));

        await ThenDeviceReadings(theDevice, "20.5, 21.0, 21.5");
        ThenInMemory(typeof(Device), theDevice);
    }

    [BobcatSpec(Rule = "On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor")]
    public async Task a_reminder_fires_on_sqs_slots()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new RegisterDevice(theDevice));
        await GivenReceived(new DeviceReading(theDevice, 20.5));

        await WhenElapsed("15 minutes");

        await ThenDeviceIsOffline(theDevice);
    }

    // Actors wave 2: the call chain header shared by the ask (GH-6939) and request-then-continue (GH-6940)
    [BobcatSpec(Rule = "On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged")]
    public async Task the_call_chain_survives_sqs_slots()
    {
        var theSwitchboard = Guid.NewGuid();

        await WhenCallSentThroughTheSlotQueue(theSwitchboard, "actor://order/41 actor://customer/7");

        await ThenTheSwitchboardSawTheCallChains(theSwitchboard, $"actor://order/41 actor://customer/7 | {Switchboard.NoChain}");
    }
}

/// <summary>The application of <see cref="ActorSpecHost" />, with its slots on NATS subjects</summary>
public class NatsSlotsSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_slots_nats";

    protected override IActorBackend Backend { get; } = new NatsActors();
}

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
[BobcatFeature("Actors on NATS subjects")]
public class actors_on_nats_slots(NatsSlotsSpecHost app) : ActorSpec(app), IClassFixture<NatsSlotsSpecHost>
{
    private readonly Guid theDevice = Guid.NewGuid();

    [BobcatSpec(Rule = "On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot")]
    public async Task readings_are_handled_in_order_on_nats_slots()
    {
        await GivenReceived(new RegisterDevice(theDevice));

        await WhenReceived(new DeviceReading(theDevice, 20.5));
        await WhenReceived(new DeviceReading(theDevice, 21.0));
        await WhenReceived(new DeviceReading(theDevice, 21.5));

        await ThenDeviceReadings(theDevice, "20.5, 21.0, 21.5");
        ThenInMemory(typeof(Device), theDevice);
    }

    [BobcatSpec(Rule = "On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor")]
    public async Task a_reminder_fires_on_nats_slots()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new RegisterDevice(theDevice));
        await GivenReceived(new DeviceReading(theDevice, 20.5));

        await WhenElapsed("15 minutes");

        await ThenDeviceIsOffline(theDevice);
    }

    // Actors wave 2: the call chain header shared by the ask (GH-6939) and request-then-continue (GH-6940)
    [BobcatSpec(Rule = "On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged")]
    public async Task the_call_chain_survives_nats_slots()
    {
        var theSwitchboard = Guid.NewGuid();

        await WhenCallSentThroughTheSlotQueue(theSwitchboard, "actor://order/41 actor://customer/7");

        await ThenTheSwitchboardSawTheCallChains(theSwitchboard, $"actor://order/41 actor://customer/7 | {Switchboard.NoChain}");
    }
}

/// <summary>The application of <see cref="ActorSpecHost" />, with its slots on Redis streams</summary>
public class RedisSlotsSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_slots_redis";

    protected override IActorBackend Backend { get; } = new RedisActors();

    // GH-6986. Each Redis stream listener polls for due scheduled messages on this timer. The first poll is over at once,
    // and the wait between polls is long, so a listener that waited it out when it stopped would show it
    protected override void Configure(WolverineOptions opts)
    {
        opts.Durability.ScheduledJobFirstExecution = 100.Milliseconds();
        opts.Durability.ScheduledJobPollingTime = 30.Seconds();
    }

    // GH-6987. Gauges get slots of their own, so the application calls UseRedisTransport() a second time
    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors)
    {
        actors.ForActor<Gauge>(x => x.GlobalPartitioned(t =>
        {
            Backend.UseSlots(opts, t, Schema, "gauges", 2);

            // GH-7122. Its slots catch up by a round trip too
            SlotWarmUps.IncludeInOwnSlots(opts, t);
        }));
    }
}

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
[BobcatFeature("Actors on Redis streams")]
public class actors_on_redis_slots(RedisSlotsSpecHost app) : ActorSpec(app), IClassFixture<RedisSlotsSpecHost>
{
    private readonly Guid theDevice = Guid.NewGuid();
    private readonly Guid theGauge = Guid.NewGuid();

    [BobcatSpec(Rule = "On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot")]
    public async Task readings_are_handled_in_order_on_redis_slots()
    {
        await GivenReceived(new RegisterDevice(theDevice));

        await WhenReceived(new DeviceReading(theDevice, 20.5));
        await WhenReceived(new DeviceReading(theDevice, 21.0));
        await WhenReceived(new DeviceReading(theDevice, 21.5));

        await ThenDeviceReadings(theDevice, "20.5, 21.0, 21.5");
        ThenInMemory(typeof(Device), theDevice);
    }

    [BobcatSpec(Rule = "On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor")]
    public async Task a_reminder_fires_on_redis_slots()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new RegisterDevice(theDevice));
        await GivenReceived(new DeviceReading(theDevice, 20.5));

        await WhenElapsed("15 minutes");

        await ThenDeviceIsOffline(theDevice);
    }

    // Actors wave 2: the call chain header shared by the ask (GH-6939) and request-then-continue (GH-6940)
    [BobcatSpec(Rule = "On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged")]
    public async Task the_call_chain_survives_redis_slots()
    {
        var theSwitchboard = Guid.NewGuid();

        await WhenCallSentThroughTheSlotQueue(theSwitchboard, "actor://order/41 actor://customer/7");

        await ThenTheSwitchboardSawTheCallChains(theSwitchboard, $"actor://order/41 actor://customer/7 | {Switchboard.NoChain}");
    }

    // GH-6986. Stopping a Redis stream listener waited out its scheduled-message poll (5 seconds by default), and a node
    // that left kept its slots, and went on running its actors' own steps, for that long
    [BobcatSpec(Rule = "On Redis slots, a node that stops lets go of a slot at once, without waiting for the next scheduled-message poll")]
    public async Task a_slot_listener_stops_at_once_on_redis_slots()
    {
        await GivenReceived(new RegisterDevice(theDevice));

        await WhenTheSlotListenerStopsAndStarts(theDevice);

        ThenTheSlotListenerStoppedWithin("2 seconds");

        await WhenReceived(new DeviceReading(theDevice, 20.5));
        await ThenDeviceReadings(theDevice, "20.5");
    }

    // GH-6987. A second UseRedisTransport() call used to replace the Redis transport, and the slots configured on the
    // first one were never started
    [BobcatSpec(Rule = "On Redis slots, an actor type with slots of its own gets them on the one Redis transport, however many times the application calls UseRedisTransport()")]
    public async Task an_actor_type_with_slots_of_its_own_on_redis_slots()
    {
        await GivenReceived(new InstallGauge(theGauge));

        await WhenReceived(new RecordPressure(theGauge, 1.5));
        await WhenReceived(new RecordPressure(theGauge, 2.5));

        await ThenPressures(theGauge, "1.5, 2.5");
    }
}

/// <summary>The application of <see cref="ActorSpecHost" />, with its slots on Pulsar topics</summary>
public class PulsarSlotsSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_slots_pulsar";

    protected override IActorBackend Backend { get; } = new PulsarActors();
}

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
[BobcatFeature("Actors on Pulsar topics")]
public class actors_on_pulsar_slots(PulsarSlotsSpecHost app) : ActorSpec(app), IClassFixture<PulsarSlotsSpecHost>
{
    private readonly Guid theDevice = Guid.NewGuid();

    [BobcatSpec(Rule = "On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot")]
    public async Task readings_are_handled_in_order_on_pulsar_slots()
    {
        await GivenReceived(new RegisterDevice(theDevice));

        await WhenReceived(new DeviceReading(theDevice, 20.5));
        await WhenReceived(new DeviceReading(theDevice, 21.0));
        await WhenReceived(new DeviceReading(theDevice, 21.5));

        await ThenDeviceReadings(theDevice, "20.5, 21.0, 21.5");
        ThenInMemory(typeof(Device), theDevice);
    }

    [BobcatSpec(Rule = "On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor")]
    public async Task a_reminder_fires_on_pulsar_slots()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new RegisterDevice(theDevice));
        await GivenReceived(new DeviceReading(theDevice, 20.5));

        await WhenElapsed("15 minutes");

        await ThenDeviceIsOffline(theDevice);
    }

    // Actors wave 2: the call chain header shared by the ask (GH-6939) and request-then-continue (GH-6940)
    [BobcatSpec(Rule = "On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged")]
    public async Task the_call_chain_survives_pulsar_slots()
    {
        var theSwitchboard = Guid.NewGuid();

        await WhenCallSentThroughTheSlotQueue(theSwitchboard, "actor://order/41 actor://customer/7");

        await ThenTheSwitchboardSawTheCallChains(theSwitchboard, $"actor://order/41 actor://customer/7 | {Switchboard.NoChain}");
    }
}

/// <summary>The application of <see cref="ActorSpecHost" />, with its slots on GCP Pub/Sub topics</summary>
public class PubsubSlotsSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_slots_pubsub";

    protected override IActorBackend Backend { get; } = new PubsubActors();
}

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
[BobcatFeature("Actors on GCP Pub/Sub topics")]
public class actors_on_pubsub_slots(PubsubSlotsSpecHost app) : ActorSpec(app), IClassFixture<PubsubSlotsSpecHost>
{
    private readonly Guid theDevice = Guid.NewGuid();

    [BobcatSpec(Rule = "On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot")]
    public async Task readings_are_handled_in_order_on_pubsub_slots()
    {
        await GivenReceived(new RegisterDevice(theDevice));

        await WhenReceived(new DeviceReading(theDevice, 20.5));
        await WhenReceived(new DeviceReading(theDevice, 21.0));
        await WhenReceived(new DeviceReading(theDevice, 21.5));

        await ThenDeviceReadings(theDevice, "20.5, 21.0, 21.5");
        ThenInMemory(typeof(Device), theDevice);
    }

    [BobcatSpec(Rule = "On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor")]
    public async Task a_reminder_fires_on_pubsub_slots()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new RegisterDevice(theDevice));
        await GivenReceived(new DeviceReading(theDevice, 20.5));

        await WhenElapsed("15 minutes");

        await ThenDeviceIsOffline(theDevice);
    }

    // Actors wave 2: the call chain header shared by the ask (GH-6939) and request-then-continue (GH-6940)
    [BobcatSpec(Rule = "On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged")]
    public async Task the_call_chain_survives_pubsub_slots()
    {
        var theSwitchboard = Guid.NewGuid();

        await WhenCallSentThroughTheSlotQueue(theSwitchboard, "actor://order/41 actor://customer/7");

        await ThenTheSwitchboardSawTheCallChains(theSwitchboard, $"actor://order/41 actor://customer/7 | {Switchboard.NoChain}");
    }
}

/// <summary>
///     GH-7046. The application of <see cref="ActorSpecHost" /> with its message store in MySQL and its slots on MySQL
///     queues, each slot's listener holding its queue's lock (GET_LOCK) while it reads it
/// </summary>
public class MySqlQueueSlotsSpecHost : ActorSpecHost
{
    protected override string Schema => RunScope.MySqlDatabase("actor_specs_slots_myq");

    protected override IActorBackend Backend { get; } = new MySqlQueueActors();

    protected override void Configure(WolverineOptions opts) =>
        opts.Durability.FenceExclusiveDatabaseQueueListeners = true;
}

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
[BobcatFeature("Actors on MySQL queues")]
public class actors_on_mysql_queue_slots(MySqlQueueSlotsSpecHost app) : ActorSpec(app), IClassFixture<MySqlQueueSlotsSpecHost>
{
    private readonly Guid theDevice = Guid.NewGuid();

    [BobcatSpec(Rule = "On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot")]
    public async Task readings_are_handled_in_order_on_mysql_queue_slots()
    {
        await GivenReceived(new RegisterDevice(theDevice));

        await WhenReceived(new DeviceReading(theDevice, 20.5));
        await WhenReceived(new DeviceReading(theDevice, 21.0));
        await WhenReceived(new DeviceReading(theDevice, 21.5));

        await ThenDeviceReadings(theDevice, "20.5, 21.0, 21.5");
        ThenInMemory(typeof(Device), theDevice);
    }

    [BobcatSpec(Rule = "On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor")]
    public async Task a_reminder_fires_on_mysql_queue_slots()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new RegisterDevice(theDevice));
        await GivenReceived(new DeviceReading(theDevice, 20.5));

        await WhenElapsed("15 minutes");

        await ThenDeviceIsOffline(theDevice);
    }

    // Actors wave 2: the call chain header shared by the ask (GH-6939) and request-then-continue (GH-6940)
    [BobcatSpec(Rule = "On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged")]
    public async Task the_call_chain_survives_mysql_queue_slots()
    {
        var theSwitchboard = Guid.NewGuid();

        await WhenCallSentThroughTheSlotQueue(theSwitchboard, "actor://order/41 actor://customer/7");

        await ThenTheSwitchboardSawTheCallChains(theSwitchboard, $"actor://order/41 actor://customer/7 | {Switchboard.NoChain}");
    }

    // GH-6340. The fence a database queue slot has on PostgreSQL and SQL Server (GH-6331)
    [BobcatSpec(Rule = "With FenceExclusiveDatabaseQueueListeners on, the owner of a MySQL queue slot holds the slot's database lock")]
    public async Task with_the_fence_on_a_mysql_queue_slots_owner_holds_its_lock()
    {
        await ThenSlotsOwnedWithFence(2, ListenerFenceStatus.Held);
    }
}

/// <summary>
///     GH-7056. The application of <see cref="ActorSpecHost" /> with its message store in Oracle and its slots on Oracle
///     queues, each slot's listener holding its queue's lock (DBMS_LOCK) while it reads it
/// </summary>
public class OracleQueueSlotsSpecHost : ActorSpecHost
{
    protected override string Schema => new OracleQueueActors().SchemaFor("actor_specs_slots");

    protected override IActorBackend Backend { get; } = new OracleQueueActors();

    // In Balanced mode an actor slot on Oracle queues is fenced by default; this host is Solo, so it says so
    protected override void Configure(WolverineOptions opts) =>
        opts.Durability.FenceExclusiveDatabaseQueueListeners = true;
}

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
[BobcatFeature("Actors on Oracle queues")]
public class actors_on_oracle_queue_slots(OracleQueueSlotsSpecHost app) : ActorSpec(app), IClassFixture<OracleQueueSlotsSpecHost>
{
    private readonly Guid theDevice = Guid.NewGuid();

    [BobcatSpec(Rule = "On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot")]
    public async Task readings_are_handled_in_order_on_oracle_queue_slots()
    {
        await GivenReceived(new RegisterDevice(theDevice));

        await WhenReceived(new DeviceReading(theDevice, 20.5));
        await WhenReceived(new DeviceReading(theDevice, 21.0));
        await WhenReceived(new DeviceReading(theDevice, 21.5));

        await ThenDeviceReadings(theDevice, "20.5, 21.0, 21.5");
        ThenInMemory(typeof(Device), theDevice);
    }

    [BobcatSpec(Rule = "On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor")]
    public async Task a_reminder_fires_on_oracle_queue_slots()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new RegisterDevice(theDevice));
        await GivenReceived(new DeviceReading(theDevice, 20.5));

        await WhenElapsed("15 minutes");

        await ThenDeviceIsOffline(theDevice);
    }

    // Actors wave 2: the call chain header shared by the ask (GH-6939) and request-then-continue (GH-6940)
    [BobcatSpec(Rule = "On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged")]
    public async Task the_call_chain_survives_oracle_queue_slots()
    {
        var theSwitchboard = Guid.NewGuid();

        await WhenCallSentThroughTheSlotQueue(theSwitchboard, "actor://order/41 actor://customer/7");

        await ThenTheSwitchboardSawTheCallChains(theSwitchboard, $"actor://order/41 actor://customer/7 | {Switchboard.NoChain}");
    }

    // GH-6340. The fence a database queue slot has on PostgreSQL and SQL Server (GH-6331)
    [BobcatSpec(Rule = "With FenceExclusiveDatabaseQueueListeners on, the owner of an Oracle queue slot holds the slot's database lock")]
    public async Task with_the_fence_on_an_oracle_queue_slots_owner_holds_its_lock()
    {
        await ThenSlotsOwnedWithFence(2, ListenerFenceStatus.Held);
    }
}
