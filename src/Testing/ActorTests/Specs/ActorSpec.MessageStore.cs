using Bobcat;
using Bobcat.Engine;
using JasperFx.Core;
using Wolverine.Actors;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests.Specs;

// GH-6953 / GH-6954. Steps about what a relational message store keeps for actors: the registry rows a slot loads, and a
// reminder change written in the transaction of the message that made it
public abstract partial class ActorSpec
{
    private const int SpecSlots = 2;

    private IActorStore theActorStore => App.Host.GetRuntime().Storage.Actors;

    private IMessageDatabase theMessageDatabase => (IMessageDatabase)App.Host.GetRuntime().Storage;

    private static ActorReminder truckReminder(string plate, string name, DateTimeOffset due) => new()
    {
        ActorUri = ActorIdentity.UriFor("truck", plate).ToString(),
        Name = name,
        Alias = "truck",
        PlacementHash = ActorIdentity.PlacementHash(plate),
        MessageType = "inspection-due",
        Body = "{}",
        NextDue = due
    };

    [When("the truck {plate}'s {name} reminder, due at {time}, is written in a message's transaction, and the transaction rolls back")]
    public Task WhenReminderWrittenAndRolledBack(string plate, string name, string time) =>
        writeReminderInTransactionAsync(truckReminder(plate, name, Elapsed.At(time)), commit: false);

    [When("the truck {plate}'s {name} reminder, due at {time}, is written in a message's transaction, and the transaction commits")]
    public Task WhenReminderWrittenAndCommitted(string plate, string name, string time) =>
        writeReminderInTransactionAsync(truckReminder(plate, name, Elapsed.At(time)), commit: true);

    [Given("the truck {plate} has a {name} reminder due at {time}")]
    public Task GivenTruckReminder(string plate, string name, string time) =>
        theActorStore.ApplyReminderChangesAsync([ActorReminderChange.Replace(truckReminder(plate, name, Elapsed.At(time)))],
            CancellationToken.None);

    private async Task writeReminderInTransactionAsync(ActorReminder reminder, bool commit)
    {
        await using var conn = await theMessageDatabase.DataSource.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        using var transaction = new DatabaseEnvelopeTransaction(theMessageDatabase, tx);
        var written = await transaction.TryApplyActorReminderChangesAsync([ActorReminderChange.Replace(reminder)],
            CancellationToken.None);
        SpecAssert.Fact(written, "the message's transaction reaches the reminder table");

        if (commit)
        {
            await tx.CommitAsync();
        }
        else
        {
            await tx.RollbackAsync();
        }
    }

    [Then("the truck {plate} has no reminders")]
    public async Task ThenTruckHasNoReminders(string plate)
    {
        var reminders = await theRegistry.RemindersAsync(ActorIdentity.UriFor("truck", plate));
        SpecAssert.Check("reminders", reminders.Select(x => x.Name).Join(", "), "");
    }

    [Then("the truck {plate} has a {name} reminder due at {time}")]
    public async Task ThenTruckHasReminder(string plate, string name, string time)
    {
        var reminder = (await theRegistry.RemindersAsync(ActorIdentity.UriFor("truck", plate)))
            .FirstOrDefault(x => x.Name == name);
        SpecAssert.Check("due", reminder?.NextDue, (DateTimeOffset?)Elapsed.At(time));
    }

    private Dictionary<int, IReadOnlyList<ActorRecord>> _slotLoads = [];
    private Dictionary<int, IReadOnlyList<ActorReminder>> _slotReminders = [];

    [When("each of the two slots loads its trucks from the registry, as a node taking the slot over does")]
    public async Task WhenEachSlotLoadsItsTrucks()
    {
        _slotLoads = [];
        for (var slot = 0; slot < SpecSlots; slot++)
        {
            _slotLoads[slot] = await theActorStore.LoadSlotAsync(["truck"], slot, SpecSlots, ActorStatus.Active,
                CancellationToken.None);
        }
    }

    [Then("each of the trucks {plates} is loaded by one slot only: the one its placement names")]
    public async Task ThenEachTruckLoadedByItsOwnSlot(params string[] plates)
    {
        foreach (var plate in plates)
        {
            var record = (await theRegistry.FindAsync(ActorIdentity.UriFor("truck", plate)))?.Record;
            SpecAssert.Fact(record != null, $"{plate} has a row in the registry");
            if (record == null) continue;

            var expected = ActorIdentity.SlotFor(record.PlacementHash, SpecSlots);
            var loadedBy = _slotLoads.Where(x => x.Value.Any(r => r.Id == plate)).Select(x => x.Key).ToArray();
            SpecAssert.Check($"slots that loaded {plate}", string.Join(", ", loadedBy), expected.ToString());
        }
    }

    [When("each of the two slots loads its reminders from the message store, as a node taking the slot over does")]
    public async Task WhenEachSlotLoadsItsReminders()
    {
        _slotReminders = [];
        for (var slot = 0; slot < SpecSlots; slot++)
        {
            _slotReminders[slot] = await theActorStore.LoadRemindersAsync(["truck"], slot, SpecSlots, CancellationToken.None);
        }
    }

    [Then("the slot that owns the truck {plate} holds its {name} reminder, due at {time}, and the other slot does not")]
    public void ThenTheOwningSlotHoldsTheReminder(string plate, string name, string time)
    {
        var uri = ActorIdentity.UriFor("truck", plate).ToString();
        var owner = ActorIdentity.SlotFor(ActorIdentity.PlacementHash(plate), SpecSlots);

        foreach (var (slot, reminders) in _slotReminders)
        {
            var reminder = reminders.FirstOrDefault(x => x.ActorUri == uri && x.Name == name);
            if (slot == owner)
            {
                SpecAssert.Check($"due, in slot {slot}", reminder?.NextDue, (DateTimeOffset?)Elapsed.At(time));
            }
            else
            {
                SpecAssert.Fact(reminder == null, $"slot {slot} does not hold the reminder");
            }
        }
    }

    [Then("the registry has one row for the truck {plate}")]
    public async Task ThenOneRowForTruck(string plate)
    {
        var page = await theRegistry.QueryAsync(new ActorQuery { Alias = "truck", IdPrefix = plate, PageSize = 100 });
        SpecAssert.Check("rows", page.Actors.Count(x => x.Id == plate), 1);
    }
}
