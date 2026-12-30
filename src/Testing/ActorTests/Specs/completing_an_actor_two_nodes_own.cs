using ActorTests.Specs.TwoOwners;
using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs;

// GH-7110. Completing an actor checks its version, as saving it always has: a copy another node changed or completed since
// is thrown away, and the message runs again on what is stored
[BobcatFeature("Completing an actor two nodes own")]
public class completing_an_actor_two_nodes_own(TwoOwnersSpecHost app) : TwoOwnersSpec(app), IClassFixture<TwoOwnersSpecHost>
{
    [BobcatSpec(Rule = "An actor is completed only by a copy of it that is up to date")]
    public async Task completing_an_actor_does_not_lose_what_the_other_node_saved()
    {
        await GivenReceived(new OpenAuction(theAuction));
        await GivenReceived(new PlaceBid(theAuction, 100));
        await GivenTheOtherNodeTookABid(theAuction, 250);

        await WhenReceived(new WithdrawAuction(theAuction));

        ThenWithdrawnWith(theAuction, 250);
        await ThenNoSuchAuction(theAuction);
    }

    [BobcatSpec(Rule = "An actor that is completed stays completed")]
    public async Task an_actor_the_other_node_completed_does_not_come_back()
    {
        await GivenReceived(new OpenAuction(theAuction));
        await GivenReceived(new PlaceBid(theAuction, 100));
        await GivenTheOtherNodeClosed(theAuction);

        await WhenReceived(new PlaceBid(theAuction, 300));

        ThenRefusedBid(theAuction, 300);
        await ThenNoSuchAuction(theAuction);
    }

    [Given("the other node has taken a bid of {amount} for the auction {id}, which this node does not know")]
    public Task GivenTheOtherNodeTookABid(Guid id, decimal amount) =>
        savedByTheOtherNodeAsync(id, x => x.HighestBid = amount);

    [Then("the highest bidder of the withdrawn auction {id} was the one who bid {amount}")]
    public void ThenWithdrawnWith(Guid id, decimal amount) => SpecAssert.Check("highest bid",
        AuctionAnnouncements.Withdrawn.TryGetValue(id, out var bid) ? bid : -1, amount);

    [Then("the bid of {amount} for the auction {id} was refused, because there is no such auction")]
    public void ThenRefusedBid(Guid id, decimal amount) => SpecAssert.Check("refused bid",
        AuctionAnnouncements.RefusedBids.TryGetValue(id, out var bid) ? bid : -1, amount);

    [Then("the auction {id} is not stored any more")]
    public async Task ThenNoSuchAuction(Guid id) => SpecAssert.Check("stored",
        await storedActorStateAsync<Auction>(id) == null ? "no auction" : "an auction", "no auction");
}
