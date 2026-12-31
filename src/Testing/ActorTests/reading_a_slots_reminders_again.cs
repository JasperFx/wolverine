using Shouldly;
using Wolverine.Actors;

namespace ActorTests;

// GH-7109. The owner of a slot reads the slot's reminders from the message store again, about once a minute, to find what
// another writer changed. What a slot does with the rows it read, while it goes on working with the ones it holds
public class reading_a_slots_reminders_again
{
    private const string A = "actor://device/a";
    private const string B = "actor://device/b";
    private static readonly DateTimeOffset Nine = new(2027, 3, 1, 9, 0, 0, TimeSpan.Zero);

    private DateTimeOffset _now = Nine;
    private readonly ActorSlotReminders theReminders;

    public reading_a_slots_reminders_again()
    {
        theReminders = new ActorSlotReminders(() => _now);
    }

    private static ActorReminder reminder(string name, int minutes, string actor = A, string? tenant = null) => new()
    {
        ActorUri = actor, Name = name, Alias = "device", TenantId = tenant, MessageType = "poll", Body = "{}",
        NextDue = Nine.AddMinutes(minutes)
    };

    private IEnumerable<(string, DateTimeOffset)> held(string actor = A) =>
        theReminders.For(actor).OrderBy(x => x.Name).Select(x => (x.Name, x.NextDue));

    private int? reload(params ActorReminder[] stored) => theReminders.Reload(theReminders.BeginReload(), stored);

    [Fact]
    public void takes_over_what_another_writer_added_moved_and_deleted()
    {
        theReminders.Load([reminder("same", 1), reminder("moved", 1), reminder("deleted", 1), reminder("deleted", 1, B)]);

        reload(reminder("same", 1), reminder("moved", 5), reminder("added", 7)).ShouldBe(4);

        held().ShouldBe([("added", Nine.AddMinutes(7)), ("moved", Nine.AddMinutes(5)), ("same", Nine.AddMinutes(1))]);
        held(B).ShouldBeEmpty();
    }

    [Fact]
    public void takes_over_another_policy_or_interval_at_the_same_due_time()
    {
        var hourly = reminder("hourly", 1) with { Interval = TimeSpan.FromHours(1) };
        var limited = reminder("limited", 1) with { Policy = new ActorReminderPolicy { Times = 3 }, Fired = 1 };
        theReminders.Load([hourly, limited]);

        reload(hourly with { }, limited with { Policy = new ActorReminderPolicy { Times = 3 } }).ShouldBe(0);
        reload(hourly with { Interval = TimeSpan.FromHours(2) },
            limited with { Policy = new ActorReminderPolicy { Times = 5 } }).ShouldBe(2);

        theReminders.Find(A, "hourly")!.Interval.ShouldBe(TimeSpan.FromHours(2));
        theReminders.Find(A, "limited")!.Policy!.Times.ShouldBe(5);
    }

    [Fact]
    public void leaves_a_delivery_that_is_on_its_way_alone()
    {
        theReminders.Load([reminder("poll", 0)]);
        var delivered = theReminders.TakeDue(Nine).Single();

        reload(reminder("poll", 0)).ShouldBe(0);

        theReminders.IsCurrent(delivered).ShouldBeTrue();
        theReminders.TakeDue(Nine).ShouldBeEmpty();
    }

    [Fact]
    public void a_delivery_waiting_in_the_mailbox_is_not_run_once_another_node_has_handled_it()
    {
        theReminders.Load([reminder("poll", 0), reminder("once", 0)]);
        var delivered = theReminders.TakeDue(Nine);

        // The one was moved on, and the other is gone
        reload(reminder("poll", 1)).ShouldBe(2);

        delivered.Count(theReminders.IsCurrent).ShouldBe(0);
        theReminders.AnyInFlight.ShouldBeFalse();
    }

    // MySQL gives the time back rounded to the second
    [Theory]
    [InlineData(0, 0.5)]
    [InlineData(400, 500)]
    public void leaves_the_retry_delay_of_a_failed_reminder_alone(int roundedOffBy, double tolerance)
    {
        theReminders.Load([reminder("poll", 0) with { NextDue = Nine.AddMilliseconds(roundedOffBy) }]);
        var failed = theReminders.TakeDue(Nine.AddSeconds(1)).Single();
        theReminders.Finished(failed, Nine.AddSeconds(31));

        theReminders.Reload(theReminders.BeginReload(), [reminder("poll", 0)], TimeSpan.FromMilliseconds(tolerance))
            .ShouldBe(0);

        theReminders.TakeDue(Nine.AddSeconds(30)).ShouldBeEmpty();
        theReminders.TakeDue(Nine.AddSeconds(31)).Count.ShouldBe(1);
    }

    [Fact]
    public void what_changes_while_the_rows_are_read_wins_over_them()
    {
        ActorReminder[] stored =
        [
            reminder("moved", 1), reminder("cancelled", 1), reminder("untouched", 1), reminder("poll", 1, B),
            reminder("poll", 1, "actor://device/c", "blue")
        ];
        theReminders.Load(stored);

        var reading = theReminders.BeginReload();
        theReminders.Apply([
            ActorReminderChange.Replace(reminder("scheduled", 5)),
            ActorReminderChange.Replace(reminder("moved", 5)),
            ActorReminderChange.Delete(A, "cancelled")
        ]);
        theReminders.RemoveActor(B);
        theReminders.RemoveTenant("blue");
        theReminders.Reload(reading, stored).ShouldBe(0);

        held().ShouldBe([("moved", Nine.AddMinutes(5)), ("scheduled", Nine.AddMinutes(5)), ("untouched", Nine.AddMinutes(1))]);
        theReminders.Count.ShouldBe(3);
    }

    // The slot's memory can be ahead of the message store for a moment, and the rows are still the old ones then
    [Fact]
    public void what_changed_so_shortly_before_that_the_store_may_not_have_it_wins_too()
    {
        ActorReminder[] stored =
        [
            reminder("moved", 1), reminder("cancelled", 1), reminder("skipped", 0), reminder("ended", 0),
            reminder("poll", 1, B), reminder("poll", 1, "actor://device/c", "blue")
        ];
        theReminders.Load(stored);

        theReminders.Apply([
            ActorReminderChange.Replace(reminder("scheduled", 5)),
            ActorReminderChange.Replace(reminder("moved", 5)),
            ActorReminderChange.Delete(A, "cancelled")
        ]);
        foreach (var due in theReminders.TakeDue(Nine))
        {
            theReminders.ReplaceSkipped(due, due.Name == "skipped" ? reminder("skipped", 5) : null);
        }

        theReminders.RemoveActor(B);
        theReminders.RemoveTenant("blue");

        _now += ActorSlotReminders.TrustedFor;
        reload(stored).ShouldBe(0);

        held().ShouldBe([
            ("moved", Nine.AddMinutes(5)), ("scheduled", Nine.AddMinutes(5)), ("skipped", Nine.AddMinutes(5))
        ]);
        theReminders.Count.ShouldBe(3);

        // By now the store has it, or never will
        _now += TimeSpan.FromMilliseconds(1);
        reload(stored);
        held().ShouldBe([
            ("cancelled", Nine.AddMinutes(1)), ("ended", Nine), ("moved", Nine.AddMinutes(1)), ("skipped", Nine)
        ]);
        theReminders.Count.ShouldBe(6);
    }

    // GH-7105. Another node may have owned the slot in between, so what this one changed last is no better than the rows
    [Fact]
    public void after_the_node_was_out_of_touch_the_rows_win_over_what_it_changed_shortly_before()
    {
        theReminders.Load([reminder("moved", 1), reminder("cancelled", 1)]);
        theReminders.Apply([
            ActorReminderChange.Replace(reminder("moved", 5)), ActorReminderChange.Delete(A, "cancelled")
        ]);
        _now += TimeSpan.FromSeconds(1);

        var reading = theReminders.BeginReload(TimeSpan.Zero);
        theReminders.Apply([ActorReminderChange.Replace(reminder("scheduled", 5))]);
        theReminders.Reload(reading, [reminder("moved", 7), reminder("cancelled", 1)]);

        held().ShouldBe([
            ("cancelled", Nine.AddMinutes(1)), ("moved", Nine.AddMinutes(7)), ("scheduled", Nine.AddMinutes(5))
        ]);
    }

    [Fact]
    public void rows_read_for_a_slot_that_was_cleared_or_started_again_since_are_not_used()
    {
        theReminders.Load([reminder("poll", 1)]);

        var reading = theReminders.BeginReload();
        theReminders.Clear();
        theReminders.Reload(reading, [reminder("poll", 1)]).ShouldBeNull();
        theReminders.Count.ShouldBe(0);

        reading = theReminders.BeginReload();
        theReminders.BeginLoad();
        theReminders.Apply([ActorReminderChange.Delete(A, "poll")]);
        theReminders.Reload(reading, [reminder("poll", 1)]).ShouldBeNull();
        theReminders.EndReload(reading);

        // The new start still has its own guard
        theReminders.Load([reminder("poll", 1), reminder("other", 1)]);
        held().ShouldBe([("other", Nine.AddMinutes(1))]);
    }

    [Fact]
    public void rows_that_could_not_be_read_change_nothing()
    {
        theReminders.Load([reminder("poll", 1)]);
        theReminders.EndReload(theReminders.BeginReload());
        held().ShouldBe([("poll", Nine.AddMinutes(1))]);

        reload(reminder("poll", 2)).ShouldBe(1);
    }
}
