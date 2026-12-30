using ActorTests.Backends;
using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs;

// Actors wave 2. The call chain header (ActorCallChain, EnvelopeConstants.ActorCallChainKey) that the ask through an
// actor's mailbox (GH-6939) and request-then-continue (GH-6940) share: the actors an envelope acts for, oldest first,
// the last one being the actor that sent it. Specified before either feature uses it. The transports beyond these three
// each have a specification of their own in actors_on_every_slot_transport.cs and actors_on_azure_service_bus_slots.cs
[BobcatFeature("The call chain an actor's message carries")]
[Collection<SharedHost<ActorSpecHost>>]
public abstract class an_actors_call_chain(ActorSpecHost app) : ActorSpec(app)
{
    private const string AnOrderWaitingOnACustomer = "actor://order/41 actor://customer/7";

    private readonly Guid theSwitchboard = Guid.NewGuid();

    [BobcatRule("On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged")]
    public class through_the_slots_transport(ActorSpecHost app) : an_actors_call_chain(app)
    {
        [BobcatSpec]
        public async Task the_call_chain_survives_postgresql_slots()
        {
            await WhenCallSentThroughTheSlotQueue(theSwitchboard, AnOrderWaitingOnACustomer);

            await ThenTheSwitchboardSawTheCallChains(theSwitchboard, $"{AnOrderWaitingOnACustomer} | {Switchboard.NoChain}");
        }
    }

    [BobcatRule("The call chain is never copied onto the messages a handler sends")]
    public class not_copied_onto_other_messages(ActorSpecHost app) : an_actors_call_chain(app)
    {
        [BobcatSpec]
        public async Task a_message_an_actor_sends_does_not_carry_its_call_chain_on()
        {
            await WhenCallSentThroughTheSlotQueue(theSwitchboard, "actor://order/41");

            // The call was logged by a message the switchboard sent to itself while it handled the call
            await ThenTheSwitchboardSawTheCallChains(theSwitchboard, $"actor://order/41 | {Switchboard.NoChain}");
        }
    }
}

/// <summary>The application of <see cref="ActorSpecHost" />, with its slots on RabbitMQ queues</summary>
public class RabbitMqSlotsSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_slots_rabbitmq";

    protected override IActorBackend Backend { get; } = new RabbitMqActors();
}

[BobcatFeature("The call chain an actor's message carries, on RabbitMQ slots")]
[BobcatRule("On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged")]
public class an_actors_call_chain_on_rabbitmq_slots(RabbitMqSlotsSpecHost app)
    : ActorSpec(app), IClassFixture<RabbitMqSlotsSpecHost>
{
    private readonly Guid theSwitchboard = Guid.NewGuid();

    [BobcatSpec]
    public async Task the_call_chain_survives_rabbitmq_slots()
    {
        await WhenCallSentThroughTheSlotQueue(theSwitchboard, "actor://order/41 actor://customer/7");

        await ThenTheSwitchboardSawTheCallChains(theSwitchboard, $"actor://order/41 actor://customer/7 | {Switchboard.NoChain}");
    }
}

/// <summary>The application of <see cref="ActorSpecHost" />, in SQL Server with its slots on SQL Server queues</summary>
public class SqlServerSlotsSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_slots_sqlserver";

    protected override IActorBackend Backend { get; } = new SqlServerActors();
}

[BobcatFeature("The call chain an actor's message carries, on SQL Server slots")]
[BobcatRule("On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged")]
public class an_actors_call_chain_on_sql_server_slots(SqlServerSlotsSpecHost app)
    : ActorSpec(app), IClassFixture<SqlServerSlotsSpecHost>
{
    private readonly Guid theSwitchboard = Guid.NewGuid();

    [BobcatSpec]
    public async Task the_call_chain_survives_sql_server_slots()
    {
        await WhenCallSentThroughTheSlotQueue(theSwitchboard, "actor://order/41 actor://customer/7");

        await ThenTheSwitchboardSawTheCallChains(theSwitchboard, $"actor://order/41 actor://customer/7 | {Switchboard.NoChain}");
    }
}
