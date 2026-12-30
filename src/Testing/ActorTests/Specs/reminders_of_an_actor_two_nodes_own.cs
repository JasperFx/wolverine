using ActorTests.Specs.TwoOwners;
using Bobcat;
using Bobcat.Xunit;
using JasperFx.Core;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Util;

namespace ActorTests.Specs;

// A node that hangs goes on when it wakes up, with the reminders it read before, while another node has taken its slot
// over. Until one of them stops, both deliver each reminder that comes due, from their own memory. The chaos rig found
// one-time reminders fired twice, an actor completed twice, and reminders that never fired. The other node is played by
// what it does to the message store here, behind the back of this one
[BobcatFeature("Reminders of an actor two nodes own")]
public class reminders_of_an_actor_two_nodes_own(TwoOwnersSpecHost app) : ActorSpec(app), IClassFixture<TwoOwnersSpecHost>
{
    private readonly Guid theAuction = Guid.NewGuid();

    private IActorStore theStore => App.Host.GetRuntime().Storage.Actors;

    private string theUri => UriOf(typeof(Auction), theAuction).ToString();

    [BobcatSpec(Rule = "One occurrence of a reminder is handled once, by the node that is first to commit")]
    public async Task an_occurrence_the_other_node_handled_is_not_handled_again()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new OpenAuction(theAuction));
        await GivenTheOtherNodeChecked(theAuction);

        await WhenElapsed("1 minute");

        await ThenChecked(theAuction, 1);
        await ThenReminderNextDueIn(typeof(Auction), theAuction, "check", "1 minute");
    }

    [BobcatSpec(Rule = "One occurrence of a reminder is handled once, by the node that is first to commit")]
    public async Task the_next_occurrence_is_handled_as_usual()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new OpenAuction(theAuction));
        await GivenTheOtherNodeChecked(theAuction);

        await WhenElapsed("5 minutes");

        // Once by the other node, and at the four occurrences after that by this one
        await ThenChecked(theAuction, 5);
        await ThenReminderNextDueIn(typeof(Auction), theAuction, "check", "1 minute");
    }

    [BobcatSpec(Rule = "Only one of the two nodes can complete an actor on a reminder")]
    public async Task an_actor_the_other_node_completed_is_not_completed_again()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new OpenAuction(theAuction, ClosesInSeconds: 30));
        await GivenTheOtherNodeClosed(theAuction);

        await WhenElapsed("30 seconds");

        await ThenAnnouncedHere(theAuction, 0);
    }

    [BobcatSpec(Rule = "Only one of the two nodes can complete an actor on a reminder")]
    public async Task the_reminders_of_an_actor_the_other_node_completed_stop()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new OpenAuction(theAuction));
        await GivenTheOtherNodeClosed(theAuction);

        await WhenElapsed("1 minute");

        ThenNoRemindersInMemory(theAuction);
        await ThenNoReminder(typeof(Auction), theAuction, "check");
    }

    [BobcatSpec(Rule = "A version conflict makes the slot read the actor's reminders again, so one the other node scheduled fires")]
    public async Task a_reminder_the_other_node_scheduled_fires_here()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new OpenAuction(theAuction));
        await GivenTheOtherNodeScheduledALastCall(theAuction, "10 minutes");
        await GivenReceived(new PlaceBid(theAuction, 100));
        await GivenRemindersInMemory(theAuction, 3);

        await WhenElapsed("10 minutes");

        await ThenLastCalls(theAuction, 1);
        await ThenNoReminder(typeof(Auction), theAuction, "last-call");
    }

    // ---- the other node --------------------------------------------------------------------

    [Given("the other node has handled the next check of the auction {id}, which this node does not know")]
    public async Task GivenTheOtherNodeChecked(Guid id)
    {
        var check = (await theStore.RemindersForAsync(theUri, CancellationToken.None)).Single(x => x.Name == "check");

        await savedByTheOtherNodeAsync(id, x => x.Checks++);
        await theStore.ApplyReminderChangesAsync(
            [ActorReminderChange.Replace(check.AfterFiring(check.NextDue)!)], CancellationToken.None);
    }

    [Given("the other node has closed the auction {id}, which this node does not know")]
    public async Task GivenTheOtherNodeClosed(Guid id)
    {
        var storage = await SagaSupport<Guid, Auction>.EnrollAndFetchSagaStorage(new MessageContext(theRuntime));
        await using (storage)
        {
            await storage.DeleteAsync((await storage.LoadAsync(id, CancellationToken.None))!, CancellationToken.None);
            await storage.SaveChangesAsync(CancellationToken.None);
        }

        await theStore.CompleteAsync(theUri, Clock.GetUtcNow(), null, CancellationToken.None);
    }

    [Given("the other node has scheduled a last call of the auction {id} in {time}, which this node does not know")]
    public async Task GivenTheOtherNodeScheduledALastCall(Guid id, string time)
    {
        var check = (await theStore.RemindersForAsync(theUri, CancellationToken.None)).Single(x => x.Name == "check");

        await savedByTheOtherNodeAsync(id, _ => { });
        await theStore.ApplyReminderChangesAsync([
            ActorReminderChange.Replace(check with
            {
                Name = "last-call",
                MessageType = typeof(LastCall).ToMessageTypeName(),
                NextDue = Clock.GetUtcNow().Add(Elapsed.Parse(time)),
                Interval = null
            })
        ], CancellationToken.None);
    }

    private async Task savedByTheOtherNodeAsync(Guid id, Action<Auction> change)
    {
        var storage = await SagaSupport<Guid, Auction>.EnrollAndFetchSagaStorage(new MessageContext(theRuntime));
        await using (storage)
        {
            var auction = (await storage.LoadAsync(id, CancellationToken.None))!;
            change(auction);
            await storage.UpdateAsync(auction, CancellationToken.None);
            await storage.SaveChangesAsync(CancellationToken.None);
        }
    }

    // ---- this node -------------------------------------------------------------------------

    private int remindersInMemory(Guid id) => reminderSlotOf(typeof(Auction), id).Reminders.For(theUri).Count;

    // They are read right after the message that ran into the conflict
    [Given("this node knows {count} reminders of the auction {id}")]
    public Task GivenRemindersInMemory(Guid id, int count) =>
        SpecAssert.EventuallyAsync("reminders", () => remindersInMemory(id), count, timeout: Timeout);

    [Then("this node knows no reminders of the auction {id} any more")]
    public void ThenNoRemindersInMemory(Guid id) => SpecAssert.Check("reminders", remindersInMemory(id), 0);

    [Then("the auction {id} has been checked {count} time(s)")]
    public async Task ThenChecked(Guid id, int count) =>
        SpecAssert.Check("checks", (await storedActorStateAsync<Auction>(id))?.Checks ?? -1, count);

    [Then("the auction {id} has made {count} last call(s)")]
    public async Task ThenLastCalls(Guid id, int count) =>
        SpecAssert.Check("last calls", (await storedActorStateAsync<Auction>(id))?.LastCalls ?? -1, count);

    [Then("this node has announced the close of the auction {id} {count} time(s)")]
    public async Task ThenAnnouncedHere(Guid id, int count)
    {
        // Announcements are handled in order, so any made by the auction is counted once this one has been
        await App.Host.TrackActivity().Timeout(Timeout).SendMessageAndWaitAsync(new AuctionClosed(Guid.NewGuid()));
        SpecAssert.Check("announcements", AuctionAnnouncements.Made.GetValueOrDefault(id), count);
    }
}
