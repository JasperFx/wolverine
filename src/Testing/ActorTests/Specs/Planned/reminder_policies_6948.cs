using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6948. Planned, not built. Optional settings on one reminder: what to do about occurrences it missed, when it
// ends, how far its occurrences are spread out, and how late an occurrence may still be delivered. Plus one limit
// for a slot: how many overdue reminders it delivers per poll after it starts.
//
// Open question (Jeremy's): is catching up on missed occurrences wanted at all? It is the setting with a sharp edge:
// a slot that was down for a day replays a day of occurrences. The specs for it are marked "IF DECIDED".
// Open question (Jeremy's): does a reminder's limit on how many times it fires count firings, or messages that were
// handled successfully? The specs below only use firings that succeed, which is the same under either answer.
// Open question (Jeremy's): cron reminders and a time zone. Cron is evaluated in UTC on the application's clock
// today; out of scope unless wanted here, and not specified.
[BobcatFeature("Planned: reminder policies for missed occurrences, an end, jitter and late delivery (GH-6948)")]
public class reminder_policies_6948
{
    [BobcatSpec(Pending = true, Rule = "A reminder with no policy fires once for all the occurrences it missed")]
    public void a_reminder_with_no_policy_fires_once_after_its_slot_was_without_an_owner()
    {
        // Given device A has a reminder to poll it every 5 minutes, with no policy set
        // And the slot of device A has no owner for 22 minutes, so 4 occurrences are missed

        // When a node starts the slot of device A

        // Then device A is polled once
        // And the next poll of device A is due 5 minutes after the slot started
    }

    [BobcatSpec(Pending = true, Rule = "A reminder with no policy fires once for all the occurrences it missed")]
    public void a_reminder_with_no_policy_fires_once_when_its_paused_actor_is_resumed()
    {
        // Given device A has a reminder to poll it every 5 minutes, with no policy set
        // And device A has been paused for 22 minutes, so 4 occurrences came due while it was paused

        // When device A is resumed

        // Then device A is polled once
    }

    [BobcatSpec(Pending = true, Rule = "A reminder that skips missed occurrences fires nothing for them, and carries on from the first occurrence after now")]
    public void a_skipping_reminder_fires_nothing_for_the_occurrences_missed_while_its_slot_had_no_owner()
    {
        // Given device A has a reminder to poll it every 5 minutes, on the hour and every 5 minutes after
        // And the reminder skips missed occurrences
        // And the slot of device A has no owner from 12:01 to 12:23, so the occurrences at 12:05, 12:10, 12:15 and 12:20 are missed

        // When a node starts the slot of device A at 12:23

        // Then device A is not polled for any of the 4 missed occurrences
        // And the next poll of device A is due at 12:25
    }

    [BobcatSpec(Pending = true, Rule = "A reminder that skips missed occurrences fires nothing for them, and carries on from the first occurrence after now")]
    public void a_skipping_reminder_fires_nothing_for_the_occurrences_missed_while_its_actor_was_paused()
    {
        // Given device A has a reminder to poll it every 5 minutes, on the hour and every 5 minutes after
        // And the reminder skips missed occurrences
        // And device A is paused from 12:01 to 12:23

        // When device A is resumed at 12:23

        // Then device A is not polled for any of the 4 occurrences that came due while it was paused
        // And the next poll of device A is due at 12:25
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: catching up is wanted. A reminder that catches up fires once for every occurrence it missed, up to its cap")]
    public void a_catching_up_reminder_fires_once_for_each_missed_occurrence()
    {
        // Given device A has a reminder to poll it every 5 minutes
        // And the reminder catches up on missed occurrences, at most 10 of them
        // And the slot of device A has no owner for 22 minutes, so 4 occurrences are missed

        // When a node starts the slot of device A

        // Then device A is polled 4 times, one after another
        // And the next poll of device A is due at the first occurrence after now
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: catching up is wanted. A reminder that catches up fires once for every occurrence it missed, up to its cap")]
    public void a_catching_up_reminder_stops_at_its_cap()
    {
        // Given device A has a reminder to poll it every 5 minutes
        // And the reminder catches up on missed occurrences, at most 10 of them
        // And the slot of device A has no owner for 24 hours, so 288 occurrences are missed

        // When a node starts the slot of device A

        // Then device A is polled 10 times
        // And the other 278 missed occurrences never fire
    }

    [BobcatSpec(Pending = true, Rule = "A reminder with an end time deletes itself once that time has passed")]
    public void a_reminder_stops_and_is_deleted_after_its_end_time()
    {
        // Given device A has a reminder to poll it every 5 minutes that ends 30 days from now
        // And device A has been polled every 5 minutes for 30 days

        // When the end time passes

        // Then device A is not polled again
        // And device A has no reminder to poll it
    }

    [BobcatSpec(Pending = true, Rule = "A reminder with an end time deletes itself once that time has passed")]
    public void a_reminder_whose_end_time_passed_while_its_slot_had_no_owner_is_deleted()
    {
        // Given device A has a reminder to poll it every 5 minutes that ends at 12:00
        // And the slot of device A has no owner from 11:58 to 12:30

        // When a node starts the slot of device A at 12:30

        // Then device A has no reminder to poll it
        // And device A is not polled at 12:35
    }

    [BobcatSpec(Pending = true, Rule = "A reminder with a limit on how many times it fires deletes itself after that many firings")]
    public void a_reminder_is_deleted_after_its_last_allowed_firing()
    {
        // Given device A has a reminder to poll it every 5 minutes, 3 times
        // And device A has been polled twice, and handled both polls

        // When the third poll of device A comes due and is handled

        // Then device A has been polled 3 times
        // And device A has no reminder to poll it
        // And device A is not polled 5 minutes later
    }

    [BobcatSpec(Pending = true, Rule = "A reminder with jitter moves each occurrence by a random amount, never more than its bound")]
    public void each_occurrence_is_moved_by_no_more_than_the_jitter()
    {
        // Given 100 devices each have a reminder to poll them every 5 minutes, with a jitter of 30 seconds
        // And every one of those reminders has an occurrence at 12:00

        // When the occurrences at 12:00 come due

        // Then no device's poll is moved by more than 30 seconds
        // And the 100 polls do not all come due at the same moment
    }

    [BobcatSpec(Pending = true, Rule = "The jitter of one occurrence of one reminder is always the same, so a restart does not reshuffle it")]
    public void the_jitter_of_an_occurrence_is_the_same_after_the_slot_restarts()
    {
        // Given device A has a reminder to poll it every 5 minutes, with a jitter of 30 seconds
        // And the occurrence at 12:00 has been moved to 12:00:17
        // And the slot of device A is stopped at 11:58

        // When a node starts the slot of device A at 11:59

        // Then the next poll of device A is still due at 12:00:17
    }

    [BobcatSpec(Pending = true, Rule = "A one-time reminder found later than its delivery window is dropped, not fired")]
    public void a_one_time_reminder_that_is_too_late_is_not_fired()
    {
        // Given a cart has a one-time reminder to warn its customer at 12:00, to be delivered within 15 minutes
        // And the slot of the cart has no owner from 11:50 to 13:00

        // When a node starts the slot of the cart at 13:00

        // Then the cart is not told to warn its customer
    }

    [BobcatSpec(Pending = true, Rule = "A one-time reminder found later than its delivery window is dropped, not fired")]
    public void a_one_time_reminder_found_inside_its_delivery_window_still_fires()
    {
        // Given a cart has a one-time reminder to warn its customer at 12:00, to be delivered within 15 minutes
        // And the slot of the cart has no owner from 11:50 to 12:10

        // When a node starts the slot of the cart at 12:10

        // Then the cart is told to warn its customer once
    }

    [BobcatSpec(Pending = true, Rule = "A one-time reminder with no delivery window fires however late it is found")]
    public void a_late_one_time_reminder_with_no_delivery_window_still_fires()
    {
        // Given a cart has a one-time reminder to warn its customer at 12:00, with no delivery window
        // And the slot of the cart has no owner from 11:50 until 12:00 the next day

        // When a node starts the slot of the cart

        // Then the cart is told to warn its customer once
    }

    [BobcatSpec(Pending = true, Rule = "An occurrence of a recurring reminder found later than its delivery window is skipped, and the reminder carries on")]
    public void a_late_occurrence_of_a_recurring_reminder_is_skipped()
    {
        // Given device A has a reminder to poll it every hour on the hour, to be delivered within 15 minutes
        // And the slot of device A has no owner from 11:50 to 12:40

        // When a node starts the slot of device A at 12:40

        // Then device A is not polled for the occurrence at 12:00
        // And the next poll of device A is due at 13:00
    }

    [BobcatSpec(Pending = true, Rule = "A slot that has just started delivers no more overdue reminders per poll than its limit")]
    public void a_backlog_of_overdue_reminders_is_spread_over_several_polls()
    {
        // Given a slot that delivers at most 2 overdue reminders per poll after it starts
        // And 5 devices in that slot each have a reminder that came due while the slot had no owner

        // When a node starts the slot

        // Then 2 devices are polled at the slot's first poll for due reminders
        // And 2 more are polled at its second poll
        // And the last device is polled at its third poll
        // And every one of the 5 devices is polled exactly once
    }

    [BobcatSpec(Pending = true, Rule = "A slot that has just started delivers no more overdue reminders per poll than its limit")]
    public void a_slot_with_no_limit_delivers_every_overdue_reminder_at_its_first_poll()
    {
        // Given a slot with no limit on the overdue reminders it delivers per poll
        // And 5 devices in that slot each have a reminder that came due while the slot had no owner

        // When a node starts the slot

        // Then all 5 devices are polled at the slot's first poll for due reminders
    }

    [BobcatSpec(Pending = true, Rule = "A reminder declared on the actor type takes the same policies as one a handler schedules")]
    public void a_declared_reminder_carries_its_policies_to_every_actor_of_the_type()
    {
        // Given the device actor type declares a reminder to poll every 5 minutes that skips missed occurrences

        // When device A is registered

        // Then device A has a reminder to poll it every 5 minutes
        // And that reminder skips missed occurrences
    }

    [BobcatSpec(Pending = true, Rule = "An actor's reminders are listed with their policies")]
    public void the_registry_lists_a_reminders_policies()
    {
        // Given device A has a reminder to poll it every 5 minutes
        // And the reminder skips missed occurrences, ends 30 days from now, fires at most 100 times and has a jitter of 30 seconds

        // When the reminders of device A are listed from the registry

        // Then the poll reminder is listed as skipping missed occurrences
        // And it is listed with its end time, its limit of 100 firings and its jitter of 30 seconds
    }

    [BobcatSpec(Pending = true, Rule = "An actor's reminders are listed with their policies")]
    public void the_description_of_an_actor_type_shows_the_policies_of_its_declared_reminders()
    {
        // Given the device actor type declares a reminder to poll every 5 minutes that skips missed occurrences

        // When the device actor type is described

        // Then its poll reminder is described as repeating every 5 minutes and skipping missed occurrences
    }

    [BobcatSpec(Pending = true, Rule = "A reminder stored before policies existed behaves as it always did")]
    public void a_reminder_stored_before_the_upgrade_keeps_firing_once_for_missed_occurrences()
    {
        // Given device A has a reminder to poll it every 5 minutes that was stored by a version without reminder policies
        // And the slot of device A has no owner for 22 minutes

        // When a node on the new version starts the slot of device A

        // Then device A is polled once
        // And the reminder is listed with no policy
    }
}
