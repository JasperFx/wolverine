using ActorTests.Specs.TwoOwners;
using Bobcat;
using Bobcat.Xunit;
using JasperFx.Core;

namespace ActorTests.Specs;

// GH-7111. A slot reads its reminders once, when it starts. When the message store could not be reached at that moment,
// none of them used to fire until the slot moved to another node or this one was restarted
[BobcatFeature("A slot that cannot read its reminders")]
[BobcatRule("A slot that cannot read its reminders when it starts tries again until it can")]
public class a_slot_that_cannot_read_its_reminders(TwoOwnersSpecHost app)
    : ActorSpec(app), IClassFixture<TwoOwnersSpecHost>, IAsyncDisposable
{
    private readonly Guid theAuction = Guid.NewGuid();
    private InterceptedActorStore? _store;

    public ValueTask DisposeAsync()
    {
        _store?.Dispose();
        return ValueTask.CompletedTask;
    }

    [BobcatSpec]
    public async Task a_reminder_fires_once_the_message_store_is_back()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new OpenAuction(theAuction));
        await GivenStartedWithoutItsReminders(theAuction);
        await GivenTheMessageStoreIsBack(theAuction);

        await WhenElapsed("1 minute");

        await ThenChecked(theAuction, 1);
    }

    [BobcatSpec]
    public async Task its_actors_go_on_handling_messages_meanwhile()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new OpenAuction(theAuction));
        await GivenStartedWithoutItsReminders(theAuction);

        await WhenReceived(new PlaceBid(theAuction, 100));

        await ThenHighestBid(theAuction, 100);
    }

    [Given("the slot of the auction {id} has started again, and could not read its reminders")]
    public async Task GivenStartedWithoutItsReminders(Guid id)
    {
        await GivenSlotStopped(typeof(Auction), id);

        _store = InterceptedActorStore.Around(App.Host);
        _store.BeforeLoadingReminders = () => Task.FromException(new TimeoutException("The database is unreachable"));

        await GivenSlotStartedAgain(typeof(Auction), id);
        SpecAssert.Check("reminders", reminderSlotOf(typeof(Auction), id).Reminders.Count, 0);
    }

    [Given("the message store has answered the slot of the auction {id} since")]
    public async Task GivenTheMessageStoreIsBack(Guid id)
    {
        _store!.Dispose();
        await reminderSlotOf(typeof(Auction), id).Ownership!.RemindersLoaded.WaitAsync(60.Seconds());
    }

    [Then("the auction {id} has been checked {count} time(s)")]
    public async Task ThenChecked(Guid id, int count) =>
        SpecAssert.Check("checks", (await storedActorStateAsync<Auction>(id))?.Checks ?? -1, count);

    [Then("the highest bid for the auction {id} is {amount}")]
    public async Task ThenHighestBid(Guid id, decimal amount) =>
        SpecAssert.Check("highest bid", (await storedActorStateAsync<Auction>(id))?.HighestBid ?? -1, amount);
}
