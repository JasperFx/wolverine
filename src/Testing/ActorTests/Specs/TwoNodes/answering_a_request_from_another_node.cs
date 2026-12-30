using Bobcat;
using Bobcat.Xunit;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs.TwoNodes;

// GH-7088. A beacon asks its keeper, who is outside the application, what they see. The keeper's answer comes in through
// whichever node the load balancer picks
[BobcatFeature("Answering a request from another node")]
[BobcatRule("A request's token can be used on any node, and the actor handles the reply on the node that owns it")]
public class answering_a_request_from_another_node : TwoNodeActorSpec, IClassFixture<TwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public answering_a_request_from_another_node(TwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("one");
    }

    [BobcatSpec]
    public async Task a_reply_given_on_another_node_is_handled_on_the_owner()
    {
        GivenOwnedBy("one", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "one");
        await GivenSentFrom(new AskTheKeeper(theBeacon), "one");

        await WhenTheKeeperAnswersOn("two", theBeacon, "a ship");

        ThenTheKeeperIsTold("Accepted");
        await ThenHandledOn(theBeacon, "one, one, one");
        await ThenTheKeeperSaw(theBeacon, "a ship");
    }

    [BobcatSpec]
    public async Task a_token_used_on_one_node_is_refused_on_the_other()
    {
        GivenOwnedBy("one", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "one");
        await GivenSentFrom(new AskTheKeeper(theBeacon), "one");
        await GivenTheKeeperAnsweredOn("one", theBeacon, "a ship");

        await WhenTheKeeperAnswersOn("two", theBeacon, "a whale");

        ThenTheKeeperIsTold("AlreadyAnswered");
        await ThenTheKeeperSaw(theBeacon, "a ship");
    }
}

// Node two is the one that stops, so this specification has a cluster of its own
[BobcatFeature("Answering a request after its actor's node stopped")]
[BobcatRule("A request's token is still good after the actor moved to another node")]
public class answering_a_request_after_its_actors_node_stopped : TwoNodeActorSpec, IClassFixture<TwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public answering_a_request_after_its_actors_node_stopped(TwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task the_reply_is_handled_on_the_surviving_node()
    {
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "one");
        await GivenSentFrom(new AskTheKeeper(theBeacon), "one");
        await GivenNodeStopped("two", "one");

        await WhenTheKeeperAnswersOn("one", theBeacon, "a ship");

        ThenTheKeeperIsTold("Accepted");
        await ThenHandledOn(theBeacon, "two, two, one");
        await ThenTheKeeperSaw(theBeacon, "a ship");
    }
}
