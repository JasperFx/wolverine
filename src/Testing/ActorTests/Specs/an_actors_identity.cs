using Bobcat;
using Bobcat.Xunit;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

[BobcatFeature("An actor's identity")]
[Collection<SharedHost<ActorSpecHost>>]
public abstract class an_actors_identity(ActorSpecHost app) : ActorSpec(app)
{
    private readonly Guid theDevice = Guid.NewGuid();

    [BobcatRule("Every actor has a Uri identity, actor://{name}/{id}")]
    public class the_uri_identity(ActorSpecHost app) : an_actors_identity(app)
    {
        [BobcatSpec]
        public async Task an_actor_is_known_by_its_name_and_its_id()
        {
            await WhenReceived(new RegisterDevice(theDevice));

            await ThenIdentityIs(typeof(Device), "device", theDevice);
        }
    }

    [BobcatRule("An actor's slot depends only on its identity, so Wolverine sets the group id of its messages itself")]
    public class the_slot_of_an_actor(ActorSpecHost app) : an_actors_identity(app)
    {
        [BobcatSpec]
        public async Task a_message_for_an_actor_is_placed_by_the_actors_identity()
        {
            await GivenReceived(new RegisterDevice(theDevice));

            await WhenReceived(new DeviceReading(theDevice, 20.5));

            ThenPlacedByIdentity(typeof(DeviceReading), "device", theDevice);
        }
    }

    [BobcatRule("A message for an actor sent with a group id that disagrees with the actor's placement is refused")]
    public class a_group_id_of_ones_own(ActorSpecHost app) : an_actors_identity(app)
    {
        [BobcatSpec]
        public async Task a_group_id_that_disagrees_with_the_actors_placement_is_refused()
        {
            await GivenReceived(new RegisterDevice(theDevice));

            await WhenSentWithGroupId(new DeviceReading(theDevice, 20.5), "something-else");

            ThenSendRefused("do not set a GroupId on messages for actors");
        }
    }
}
