using Bobcat;
using Bobcat.Xunit;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

// One node stands in for two: stopping the slot's listener is what the old owner does when the slot moves, and
// starting it again is what the next owner does
[BobcatFeature("A slot changes owner")]
[Collection<HostOf<a_slot_changes_owner, ActorSpecHost>>]
public abstract class a_slot_changes_owner(ActorSpecHost app) : ActorSpec(app), IAsyncDisposable
{
    private readonly Guid theDevice = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatRule("A node that gives a slot up forgets every actor in that slot")]
    public class the_old_owner(ActorSpecHost app) : a_slot_changes_owner(app)
    {
        [BobcatSpec]
        public async Task the_old_owner_forgets_the_slots_actors()
        {
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));
            ThenInMemory(typeof(Device), theDevice);

            await WhenSlotGivenUp(typeof(Device), theDevice);

            ThenNotInMemory(typeof(Device), theDevice);
            await ThenDeviceReadings(theDevice, "20.5");
        }
    }

    [BobcatRule("When a slot starts on a node, that node loads the slot's registered actors into memory")]
    public class the_next_owner(ActorSpecHost app) : a_slot_changes_owner(app)
    {
        [BobcatSpec]
        public async Task the_next_owner_loads_the_slots_registered_actors()
        {
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));
            await GivenSlotGivenUp(typeof(Device), theDevice);

            await WhenSlotGetsItsNextOwner(typeof(Device), theDevice);

            ThenInMemory(typeof(Device), theDevice);
            await ThenRegisteredAs(typeof(Device), theDevice, ActorStatus.Active);
        }
    }

    [BobcatRule("An actor's state is intact after its slot moves: its next message runs against what the old owner saved")]
    public class the_state_after_a_move(ActorSpecHost app) : a_slot_changes_owner(app)
    {
        [BobcatSpec]
        public async Task the_state_is_intact_after_the_move()
        {
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));
            await GivenSlotGivenUp(typeof(Device), theDevice);
            await GivenSlotHasItsNextOwner(typeof(Device), theDevice);

            await WhenReceived(new DeviceReading(theDevice, 21.0));

            await ThenDeviceReadings(theDevice, "20.5, 21.0");
        }
    }

    [BobcatRule("Messages sent to an actor while its slot has no owner are handled once the slot has one")]
    public class messages_without_an_owner(ActorSpecHost app) : a_slot_changes_owner(app)
    {
        [BobcatSpec]
        public async Task messages_sent_while_the_slot_has_no_owner_are_handled_by_the_next_owner()
        {
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));
            await GivenSlotGivenUp(typeof(Device), theDevice);
            await GivenSentWhileTheSlotHadNoOwner(new DeviceReading(theDevice, 21.0));

            await WhenSlotGetsItsNextOwner(typeof(Device), theDevice);

            await ThenDeviceReadings(theDevice, "20.5, 21.0");
        }
    }
}
