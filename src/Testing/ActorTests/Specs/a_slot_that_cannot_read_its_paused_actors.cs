using ActorTests.Specs.TwoOwners;
using Bobcat;
using Bobcat.Xunit;
using JasperFx.Core;

namespace ActorTests.Specs;

// GH-7127. A slot reads which of its actors are paused or parked when it starts, before its mailboxes run anything. When the
// message store could not be reached at that moment, it went on without them, and a paused actor handled its messages
[BobcatFeature("A slot that cannot read its paused actors")]
[BobcatRule("A slot that cannot read its paused actors when it starts runs nothing until it can, or until it stops")]
public class a_slot_that_cannot_read_its_paused_actors(TwoOwnersSpecHost app)
    : ActorSpec(app), IClassFixture<TwoOwnersSpecHost>, IAsyncDisposable
{
    private readonly Guid theAuction = Guid.NewGuid();
    private InterceptedActorStore? _store;

    public async ValueTask DisposeAsync()
    {
        _store?.Dispose();

        // The next specification of this class shares the application, and a specification may have stopped the slot
        var slot = reminderSlotOf(typeof(Auction), theAuction);
        if (!slot.IsOwned) await theRuntime.Endpoints.StartListenerAsync(slot.External, CancellationToken.None);
    }

    [BobcatSpec]
    public async Task a_paused_actor_stays_paused_once_the_message_store_is_back()
    {
        await GivenReceived(new OpenAuction(theAuction));
        await GivenPaused(typeof(Auction), theAuction, "under review");
        await GivenStartedWithoutItsPausedActors(theAuction);

        await WhenSentWithoutWaiting(new PlaceBid(theAuction, 100));

        await ThenStillHighestBid("2 seconds", theAuction, 0);

        await WhenTheMessageStoreIsBack(theAuction);

        await ThenStillHighestBid("1 second", theAuction, 0);

        await WhenResumed(typeof(Auction), theAuction);

        await ThenHighestBid(theAuction, 100);
    }

    [BobcatSpec]
    public async Task the_slot_stops_although_it_has_not_read_them()
    {
        await GivenReceived(new OpenAuction(theAuction));
        await GivenPaused(typeof(Auction), theAuction, "under review");
        await GivenStartedWithoutItsPausedActors(theAuction);
        await WhenSentWithoutWaiting(new PlaceBid(theAuction, 100));

        await WhenTheSlotStops(theAuction, "10 seconds");

        await ThenStillHighestBid("1 second", theAuction, 0);
    }

    [Given("the slot of the auction {id} has started again, and could not read which of its actors are paused")]
    public async Task GivenStartedWithoutItsPausedActors(Guid id)
    {
        await GivenSlotStopped(typeof(Auction), id);

        _store = InterceptedActorStore.Around(App.Host);
        _store.BeforeLoadingPausedActors = () => Task.FromException(new TimeoutException("The database is unreachable"));

        // Not until the slot has read them: it keeps trying
        await theRuntime.Endpoints.StartListenerAsync(reminderSlotOf(typeof(Auction), id).External, CancellationToken.None);
    }

    [When("the message store answers the slot of the auction {id} again")]
    public async Task WhenTheMessageStoreIsBack(Guid id)
    {
        _store!.Dispose();
        await reminderSlotOf(typeof(Auction), id).PausesLoaded.WaitAsync(60.Seconds());
    }

    [When("the slot of the auction {id} stops, within {time}")]
    public async Task WhenTheSlotStops(Guid id, string time)
    {
        var slot = reminderSlotOf(typeof(Auction), id);
        await theRuntime.Endpoints.StopListenerAsync(slot.External, CancellationToken.None).WaitAsync(Elapsed.Parse(time));
        SpecAssert.Check("this node owns the slot", slot.IsOwned, false);
    }

    [Then("after {time}, the highest bid for the auction {id} is still {amount}")]
    public async Task ThenStillHighestBid(string time, Guid id, decimal amount)
    {
        // Nothing is meant to happen in the meantime, so this waits a fixed time and no longer
        await Task.Delay(Elapsed.Parse(time));
        SpecAssert.Check("highest bid", (await storedActorStateAsync<Auction>(id))?.HighestBid ?? -1, amount);
    }

    [Then("the highest bid for the auction {id} is {amount}")]
    public Task ThenHighestBid(Guid id, decimal amount) =>
        SpecAssert.EventuallyAsync("highest bid",
            async () => (await storedActorStateAsync<Auction>(id))?.HighestBid ?? -1, amount, timeout: Timeout);
}
