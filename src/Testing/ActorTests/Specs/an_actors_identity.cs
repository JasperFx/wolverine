using Bobcat;
using Bobcat.Xunit;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

[BobcatFeature("An actor's identity")]
public class an_actors_identity(ActorSpecHost app) : ActorSpec(app), IClassFixture<ActorSpecHost>
{
    private readonly Guid theDevice = Guid.NewGuid();

    [BobcatSpec(Rule = "Every actor has a Uri identity, actor://{name}/{id}")]
    public async Task an_actor_is_known_by_its_name_and_its_id()
    {
        await WhenReceived(new RegisterDevice(theDevice));

        await ThenIdentityIs(typeof(Device), "device", theDevice);
    }

    [BobcatSpec(Rule = "An actor's slot depends only on its identity, so Wolverine sets the group id of its messages itself")]
    public async Task a_message_for_an_actor_is_placed_by_the_actors_identity()
    {
        await GivenReceived(new RegisterDevice(theDevice));

        await WhenReceived(new DeviceReading(theDevice, 20.5));

        ThenPlacedByIdentity(typeof(DeviceReading), "device", theDevice);
    }

    [BobcatSpec(Rule = "A message for an actor sent with a group id that disagrees with the actor's placement is refused")]
    public async Task a_group_id_that_disagrees_with_the_actors_placement_is_refused()
    {
        await GivenReceived(new RegisterDevice(theDevice));

        await WhenSentWithGroupId(new DeviceReading(theDevice, 20.5), "something-else");

        ThenSendRefused("do not set a GroupId on messages for actors");
    }
}
