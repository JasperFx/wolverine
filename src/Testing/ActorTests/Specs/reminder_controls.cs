using Bobcat;
using Bobcat.Xunit;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

// What an operator, or any code that isn't the actor, can do to one of an actor's reminders through IActorRegistry.
// A Device has a declared "health-check" reminder every 60 seconds and a one-time "went-quiet" reminder 15 minutes
// after each reading
[BobcatFeature("Operator controls over an actor's reminders")]
[Collection<HostOf<reminder_controls, ActorSpecHost>>]
public abstract class reminder_controls(ActorSpecHost app) : ActorSpec(app)
{
    // The clock is process-wide, so each specification fixes its own start
    private readonly Guid theDevice = Guid.NewGuid();
    private readonly Guid theOtherDevice = Guid.NewGuid();
    private readonly Guid aDeviceNobodyRegistered = Guid.NewGuid();

    [BobcatRule("CancelReminderAsync() cancels one of an actor's reminders without touching its other reminders")]
    public class cancelling_one_reminder(ActorSpecHost app) : reminder_controls(app)
    {
        [BobcatSpec]
        public async Task an_operator_cancels_one_reminder_and_the_others_stay()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));

            await WhenReminderCancelled(typeof(Device), theDevice, "went-quiet");

            ThenRegistryAnswers(ActorControlOutcome.Accepted);
            await ThenNoReminder(typeof(Device), theDevice, "went-quiet");
            await ThenReminderNextDueIn(typeof(Device), theDevice, "health-check", "1 minute");
        }
    }

    [BobcatRule("Cancelling a reminder declared with [ActorReminder] turns it off for that one actor")]
    public class cancelling_a_declared_reminder(ActorSpecHost app) : reminder_controls(app)
    {
        [BobcatSpec]
        public async Task cancelling_a_declared_reminder_turns_it_off_for_that_one_actor()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new RegisterDevice(theOtherDevice));
            await GivenReminderCancelled(typeof(Device), theDevice, "health-check");

            await WhenElapsed("5 minutes");

            await ThenHealthChecks(theDevice, 0);
            await ThenHealthChecks(theOtherDevice, 5);
        }
    }

    [BobcatRule("RescheduleReminderAsync() moves a reminder so it is next due at the time given")]
    public class rescheduling_a_reminder(ActorSpecHost app) : reminder_controls(app)
    {
        [BobcatSpec]
        public async Task an_operator_moves_a_reminder_to_another_time()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));

            await WhenReminderRescheduled(typeof(Device), theDevice, "went-quiet", "1 hour");

            ThenRegistryAnswers(ActorControlOutcome.Accepted);
            await ThenReminderNextDueIn(typeof(Device), theDevice, "went-quiet", "1 hour");
        }
    }

    [BobcatRule("A rescheduled recurring reminder keeps its interval, and the schedule carries on from that occurrence")]
    public class rescheduling_a_recurring_reminder(ActorSpecHost app) : reminder_controls(app)
    {
        [BobcatSpec]
        public async Task a_rescheduled_recurring_reminder_keeps_its_interval()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReminderRescheduled(typeof(Device), theDevice, "health-check", "10 minutes");

            // Due at 10, 11 and 12 minutes, and not in the first 9
            await WhenElapsed("12 minutes");

            await ThenHealthChecks(theDevice, 3);
            await ThenReminderNextDueIn(typeof(Device), theDevice, "health-check", "1 minute");
        }
    }

    [BobcatRule("FireReminderNowAsync() makes a reminder due now, so it fires the next time its slot looks for due reminders")]
    public class firing_a_reminder_now(ActorSpecHost app) : reminder_controls(app)
    {
        [BobcatSpec]
        public async Task a_reminder_fired_now_does_not_wait_for_its_time()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));

            // 15 minutes ahead of its time
            await GivenReminderFiredNow(typeof(Device), theDevice, "went-quiet");

            await WhenSlotsLookForDueReminders();

            await ThenDeviceIsOffline(theDevice);
            await ThenNoReminder(typeof(Device), theDevice, "went-quiet");
        }
    }

    [BobcatRule("Firing a recurring reminder now keeps its interval, and the schedule carries on from that occurrence")]
    public class firing_a_recurring_reminder_now(ActorSpecHost app) : reminder_controls(app)
    {
        [BobcatSpec]
        public async Task a_recurring_reminder_fired_now_keeps_its_schedule()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenElapsed("20 seconds");
            await GivenReminderFiredNow(typeof(Device), theDevice, "health-check");

            await WhenSlotsLookForDueReminders();

            await ThenHealthChecks(theDevice, 1);

            // One interval after the occurrence the operator fired, not 40 seconds after it
            await ThenReminderNextDueIn(typeof(Device), theDevice, "health-check", "1 minute");
        }
    }

    [BobcatRule("A reminder control answers NotFound for an actor that isn't there")]
    public class an_actor_that_is_not_there(ActorSpecHost app) : reminder_controls(app)
    {
        [BobcatSpec]
        public async Task a_reminder_control_answers_not_found_for_a_missing_actor()
        {
            await WhenReminderCancelled(typeof(Device), aDeviceNobodyRegistered, "health-check");

            ThenRegistryAnswers(ActorControlOutcome.NotFound);
        }
    }

    [BobcatRule("A reminder control answers NotFound for a reminder that isn't there")]
    public class a_reminder_that_is_not_there(ActorSpecHost app) : reminder_controls(app)
    {
        [BobcatSpec]
        public async Task a_reminder_control_answers_not_found_for_a_missing_reminder()
        {
            await GivenReceived(new RegisterDevice(theDevice));

            await WhenReminderFiredNow(typeof(Device), theDevice, "nightly-sync");

            ThenRegistryAnswers(ActorControlOutcome.NotFound);
        }

        [BobcatSpec]
        public async Task a_cancelled_reminder_is_no_longer_there_to_move()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReminderCancelled(typeof(Device), theDevice, "health-check");

            await WhenReminderRescheduled(typeof(Device), theDevice, "health-check", "10 minutes");

            ThenRegistryAnswers(ActorControlOutcome.NotFound);
        }
    }
}
