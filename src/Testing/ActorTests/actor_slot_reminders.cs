using Shouldly;
using Wolverine.Actors;

namespace ActorTests;

// The reminders a slot holds in memory, while they are first read and when they are read again
public class actor_slot_reminders
{
    private static readonly DateTimeOffset Nine = new(2027, 3, 1, 9, 0, 0, TimeSpan.Zero);
    private readonly ActorSlotReminders theReminders = new();

    private static ActorReminder reminder(string name, int minutes, string actor = "actor://device/a",
        string? tenant = null) => new()
    {
        ActorUri = actor, Name = name, Alias = "device", TenantId = tenant, MessageType = "poll", Body = "{}",
        NextDue = Nine.AddMinutes(minutes)
    };

    private IEnumerable<(string, DateTimeOffset)> held(string actor = "actor://device/a") =>
        theReminders.For(actor).OrderBy(x => x.Name).Select(x => (x.Name, x.NextDue));

    // The slot takes messages while its reminders are still being read. A reminder one of them scheduled after the rows
    // were read used to be thrown out of memory when they were loaded, and did not fire until the slot started again
    [Fact]
    public void a_reminder_changed_while_the_slot_reads_its_reminders_wins_over_what_was_read()
    {
        ActorReminder[] read = [reminder("moved", 1), reminder("cancelled", 1), reminder("untouched", 1)];

        theReminders.BeginLoad();
        theReminders.Apply([
            ActorReminderChange.Replace(reminder("scheduled", 5)),
            ActorReminderChange.Replace(reminder("moved", 5)),
            ActorReminderChange.Delete("actor://device/a", "cancelled")
        ]);
        theReminders.Load(read);

        held().ShouldBe([("moved", Nine.AddMinutes(5)), ("scheduled", Nine.AddMinutes(5)), ("untouched", Nine.AddMinutes(1))]);
    }

    [Fact]
    public void the_reminders_of_an_actor_that_completed_or_a_tenant_purged_while_they_were_read_do_not_come_back()
    {
        ActorReminder[] read =
            [reminder("poll", 1), reminder("poll", 1, "actor://device/b", "blue"), reminder("poll", 1, "actor://device/c")];

        theReminders.BeginLoad();
        theReminders.RemoveActor("actor://device/a");
        theReminders.RemoveTenant("blue");
        theReminders.Load(read);

        held().ShouldBeEmpty();
        held("actor://device/b").ShouldBeEmpty();
        held("actor://device/c").Count().ShouldBe(1);
    }

    [Fact]
    public void starting_again_forgets_what_changed_before()
    {
        theReminders.BeginLoad();
        theReminders.Apply([ActorReminderChange.Delete("actor://device/a", "poll")]);
        theReminders.EndLoad();

        theReminders.BeginLoad();
        theReminders.Load([reminder("poll", 1)]);

        held().Count().ShouldBe(1);
    }

    [Fact]
    public void reading_an_actors_reminders_again_takes_over_what_is_stored()
    {
        theReminders.Load([reminder("same", 1), reminder("moved", 1), reminder("gone", 1), reminder("other", 1, "actor://device/b")]);

        // On its way to the actor
        var delivered = theReminders.TakeDue(Nine.AddMinutes(1)).Single(x => x.Name == "same");

        theReminders.Refresh("actor://device/a",
            [reminder("same", 1), reminder("moved", 5), reminder("new", 5)], () => true).ShouldBeTrue();

        held().ShouldBe([("moved", Nine.AddMinutes(5)), ("new", Nine.AddMinutes(5)), ("same", Nine.AddMinutes(1))]);
        held("actor://device/b").Count().ShouldBe(1);

        // The delivery that is on its way still counts, so the same occurrence is not delivered twice from here
        theReminders.IsCurrent(delivered).ShouldBeTrue();
        theReminders.TakeDue(Nine.AddMinutes(1)).ShouldBeEmpty();
    }

    [Fact]
    public void reading_them_again_changes_nothing_once_the_slot_moved_on()
    {
        theReminders.Load([reminder("poll", 1)]);

        theReminders.Refresh("actor://device/a", [], () => false).ShouldBeFalse();

        held().Count().ShouldBe(1);
    }
}
