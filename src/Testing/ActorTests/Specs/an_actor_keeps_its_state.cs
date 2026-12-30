using Bobcat;
using Bobcat.Xunit;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

[BobcatFeature("An actor keeps its state")]
[Collection<SharedHost<ActorSpecHost>>]
public abstract class an_actor_keeps_its_state(ActorSpecHost app) : ActorSpec(app)
{
    private readonly Guid theDevice = Guid.NewGuid();

    [BobcatRule("An actor handles its own messages one at a time, in the order they were sent")]
    public class one_message_at_a_time(ActorSpecHost app) : an_actor_keeps_its_state(app)
    {
        [BobcatSpec]
        public async Task readings_are_handled_in_the_order_they_were_sent()
        {
            await GivenReceived(new RegisterDevice(theDevice));

            await WhenTracked("the readings 20.5, 21 and 21.5 are sent to the device, one after another", async bus =>
            {
                await bus.SendAsync(new DeviceReading(theDevice, 20.5));
                await bus.SendAsync(new DeviceReading(theDevice, 21.0));
                await bus.SendAsync(new DeviceReading(theDevice, 21.5));
            });

            await ThenDeviceHandledReadings(theDevice, "20.5, 21, 21.5");
        }
    }

    [BobcatRule("An actor's state is saved on every message, and the actor stays in memory between messages")]
    public class saved_on_every_message(ActorSpecHost app) : an_actor_keeps_its_state(app)
    {
        [BobcatSpec]
        public async Task the_state_is_saved_and_the_actor_stays_in_memory()
        {
            await GivenReceived(new RegisterDevice(theDevice));

            await WhenReceived(new DeviceReading(theDevice, 20.5));

            await ThenDeviceHandledReadings(theDevice, "20.5");
            ThenInMemory(typeof(Device), theDevice);
            await ThenRegisteredAs(typeof(Device), theDevice, ActorStatus.Active);
        }
    }

    [BobcatRule("An actor dropped from memory is loaded again by its next message")]
    public class loaded_again(ActorSpecHost app) : an_actor_keeps_its_state(app)
    {
        [BobcatSpec]
        public async Task an_actor_dropped_from_memory_is_loaded_by_its_next_message()
        {
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));

            await WhenPassivated(typeof(Device), theDevice);
            ThenNotInMemory(typeof(Device), theDevice);
            await ThenRegisteredAs(typeof(Device), theDevice, ActorStatus.Passivated);

            await WhenReceived(new DeviceReading(theDevice, 21.0));

            await ThenDeviceHandledReadings(theDevice, "20.5, 21");
            ThenInMemory(typeof(Device), theDevice);
        }
    }
}
