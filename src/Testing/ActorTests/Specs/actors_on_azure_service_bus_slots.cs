using ActorTests.Backends;
using Bobcat;
using Bobcat.Xunit;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

// GH-6938. The application of ActorSpecHost with its slots on Azure Service Bus queues in the emulator. Opt-in, like the
// backend tests in azure_service_bus_slots_6938.cs: only CIActorsAzureServiceBus, or a gate run with
// --gate-with AzureServiceBus, runs it

/// <summary>The application of <see cref="ActorSpecHost" />, with its slots on Azure Service Bus queues</summary>
public class AzureServiceBusSlotsSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_slots_asb";

    protected override IActorBackend Backend { get; } = new AzureServiceBusActors();

    // The emulator holds at most 50 queues and topics: start from an empty one
    protected override Task BeforeStartAsync() => new EmptyAzureServiceBusEmulator().InitializeAsync().AsTask();
}

[Trait(ActorBackends.Trait, ActorBackends.AzureServiceBus)]
[BobcatFeature("Actors on Azure Service Bus queues")]
public class actors_on_azure_service_bus_slots(AzureServiceBusSlotsSpecHost app)
    : ActorSpec(app), IClassFixture<AzureServiceBusSlotsSpecHost>
{
    private readonly Guid theDevice = Guid.NewGuid();

    [BobcatSpec(Rule = "On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot")]
    public async Task readings_are_handled_in_order_on_azure_service_bus_slots()
    {
        await GivenReceived(new RegisterDevice(theDevice));

        await WhenReceived(new DeviceReading(theDevice, 20.5));
        await WhenReceived(new DeviceReading(theDevice, 21.0));
        await WhenReceived(new DeviceReading(theDevice, 21.5));

        await ThenDeviceReadings(theDevice, "20.5, 21.0, 21.5");
        ThenInMemory(typeof(Device), theDevice);
    }

    [BobcatSpec(Rule = "On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor")]
    public async Task a_reminder_fires_on_azure_service_bus_slots()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new RegisterDevice(theDevice));
        await GivenReceived(new DeviceReading(theDevice, 20.5));

        await WhenElapsed("15 minutes");

        await ThenDeviceIsOffline(theDevice);
    }

    // Actors wave 2: the call chain header shared by the ask (GH-6939) and request-then-continue (GH-6940)
    [BobcatSpec(Rule = "On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged")]
    public async Task the_call_chain_survives_azure_service_bus_slots()
    {
        var theSwitchboard = Guid.NewGuid();

        await WhenCallSentThroughTheSlotQueue(theSwitchboard, "actor://order/41 actor://customer/7");

        await ThenTheSwitchboardSawTheCallChains(theSwitchboard, $"actor://order/41 actor://customer/7 | {Switchboard.NoChain}");
    }
}
