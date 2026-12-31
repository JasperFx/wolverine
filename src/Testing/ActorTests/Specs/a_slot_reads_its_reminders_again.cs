using ActorTests.Specs.TwoOwners;
using Bobcat;
using Bobcat.Engine;
using Bobcat.Xunit;
using Wolverine.Actors;
using Wolverine.Util;

namespace ActorTests.Specs;

// GH-7109. A slot holds its reminders in memory, and used to read them only when it started: what another writer did to them
// in the message store after that was found by chance, or not until the slot started again
[BobcatFeature("A slot reads its reminders again")]
[BobcatRule("The node that owns a slot reads the slot's reminders again every ReminderReloadTime, 1 minute by default")]
public class a_slot_reads_its_reminders_again(TwoOwnersSpecHost app) : TwoOwnersSpec(app), IClassFixture<TwoOwnersSpecHost>
{
    [BobcatSpec]
    public async Task a_reminder_another_writer_scheduled_fires()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new OpenAuction(theAuction));
        await GivenAnotherWriterScheduledALastCall(theAuction, "10 minutes");
        await GivenReadAgainAfter("1 minute", theAuction);

        await WhenElapsed("9 minutes");

        await ThenLastCalls(theAuction, 1);
    }

    [BobcatSpec]
    public async Task a_reminder_another_writer_cancelled_is_forgotten()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new OpenAuction(theAuction));
        await GivenAnotherWriterCancelled("check", theAuction);

        await WhenReadAgainAfter("1 minute", theAuction);

        ThenRemindersInMemory(theAuction, "close");
    }

    // ---- GH-7121. Only the reminders due soon are read again ---------------------------------

    private const string DueSoon =
        "Read again, a slot reads only the reminders due within two ReminderReloadTimes, and keeps the later ones it holds";

    [BobcatSpec(Rule = DueSoon)]
    public async Task a_reminder_another_writer_moved_to_tomorrow_leaves_memory()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new OpenAuction(theAuction));
        await GivenAnotherWriterMoved("close", theAuction, "1 day");

        await WhenReadAgainAfter("1 minute", theAuction);

        ThenRemindersInMemory(theAuction, "check");
    }

    [BobcatSpec(Rule = DueSoon)]
    public async Task a_reminder_another_writer_scheduled_for_tomorrow_is_not_read_yet()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new OpenAuction(theAuction));
        await GivenAnotherWriterScheduledALastCall(theAuction, "1 day");

        await WhenReadAgainAfter("1 minute", theAuction);

        ThenRemindersInMemory(theAuction, "check, close");
    }

    [BobcatSpec(Rule = DueSoon)]
    public async Task a_reminder_another_writer_scheduled_for_tomorrow_fires_on_time()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new OpenAuction(theAuction, ClosesInSeconds: 3 * 24 * 3600));
        await GivenAnotherWriterScheduledALastCall(theAuction, "1 day");
        await GivenReadAgainAfter("23 hours", theAuction);

        await WhenElapsed("1 hour");

        await ThenLastCalls(theAuction, 1);
    }

    // ---- the other writer ------------------------------------------------------------------

    [Given("another writer has scheduled a last call of the auction {id} in {time}")]
    public async Task GivenAnotherWriterScheduledALastCall(Guid id, string time)
    {
        var check = (await theStore.RemindersForAsync(theUri, CancellationToken.None)).Single(x => x.Name == "check");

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

    [Given("another writer has moved the {name} reminder of the auction {id} to {time} from now")]
    public async Task GivenAnotherWriterMoved(string name, Guid id, string time)
    {
        var stored = (await theStore.RemindersForAsync(theUri, CancellationToken.None)).Single(x => x.Name == name);
        await theStore.ApplyReminderChangesAsync(
            [ActorReminderChange.Replace(stored with { NextDue = Clock.GetUtcNow().Add(Elapsed.Parse(time)) })],
            CancellationToken.None);
    }

    [Given("another writer has cancelled the {name} reminder of the auction {id}")]
    public Task GivenAnotherWriterCancelled(string name, Guid id) =>
        theStore.ApplyReminderChangesAsync([ActorReminderChange.Delete(theUri, name)], CancellationToken.None);

    // ---- the slot --------------------------------------------------------------------------

    [Given("{time} has passed, and the slot of the auction {id} has read its reminders again")]
    public Task GivenReadAgainAfter(string time, Guid id) => WhenReadAgainAfter(time, id);

    // The slot asks whether it is time to at every poll, and it polls all the time
    [When("{time} passes, and the slot of the auction {id} reads its reminders again")]
    public async Task WhenReadAgainAfter(string time, Guid id)
    {
        var owner = reminderSlotOf(typeof(Auction), id).Ownership!;
        await owner.ReloadRemindersIfDueAsync(CancellationToken.None);

        BobcatClock.Controllable().Advance(Elapsed.Parse(time));
        SpecAssert.Check("read again", await owner.ReloadRemindersIfDueAsync(CancellationToken.None), true);
    }

    [Then("the slot only knows these reminders of the auction {id}: {names}")]
    public void ThenRemindersInMemory(Guid id, string names) =>
        SpecAssert.Check("reminders",
            string.Join(", ", reminderSlotOf(typeof(Auction), id).Reminders.For(theUri).Select(x => x.Name).Order()), names);

    [Then("the auction {id} has made {count} last call(s)")]
    public async Task ThenLastCalls(Guid id, int count) =>
        SpecAssert.Check("last calls", (await storedActorStateAsync<Auction>(id))?.LastCalls ?? -1, count);
}
