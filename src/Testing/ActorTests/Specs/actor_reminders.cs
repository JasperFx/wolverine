using Bobcat;
using Bobcat.Xunit;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

// A Device declares a "health-check" reminder every 60 seconds and schedules a one-time "went-quiet" reminder 15
// minutes after each reading. A Subscription schedules every reminder it has from its handlers
[BobcatFeature("Actor reminders")]
[Collection<HostOf<actor_reminders, ActorSpecHost>>]
public abstract class actor_reminders(ActorSpecHost app) : ActorSpec(app)
{
    // The clock is process-wide, so each specification fixes its own start
    private readonly Guid theDevice = Guid.NewGuid();
    private readonly Guid theSubscription = Guid.NewGuid();

    [BobcatRule("A reminder declared with [ActorReminder] is given to every actor of that type when it's created")]
    public class declared_on_the_type(ActorSpecHost app) : actor_reminders(app)
    {
        [BobcatSpec]
        public async Task a_new_actor_gets_the_reminders_its_type_declares()
        {
            GivenTheClockReads("09:00");

            await WhenReceived(new RegisterDevice(theDevice));

            await ThenReminderNextDueIn(typeof(Device), theDevice, "health-check", "1 minute");
        }
    }

    [BobcatRule("A declared reminder recurs: each time it fires, its next occurrence is one interval later")]
    public class declared_reminders_recur(ActorSpecHost app) : actor_reminders(app)
    {
        [BobcatSpec]
        public async Task a_declared_reminder_fires_at_every_interval()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new RegisterDevice(theDevice));

            await WhenElapsed("5 minutes");

            await ThenHealthChecks(theDevice, 5);
            await ThenReminderNextDueIn(typeof(Device), theDevice, "health-check", "1 minute");
        }
    }

    [BobcatRule("A slot decides from the application's clock whether a reminder has come due")]
    public class on_the_applications_clock(ActorSpecHost app) : actor_reminders(app)
    {
        [BobcatSpec]
        public async Task a_reminder_does_not_fire_before_it_is_due_on_the_applications_clock()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new RegisterDevice(theDevice));

            await WhenElapsed("59 seconds");

            await ThenHealthChecks(theDevice, 0);
        }
    }

    [BobcatRule("A one-time reminder wakes its actor up once, with a message in its own mailbox, and is gone")]
    public class one_time_reminders(ActorSpecHost app) : actor_reminders(app)
    {
        [BobcatSpec]
        public async Task a_one_time_reminder_fires_once_and_is_gone()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));

            await WhenElapsed("15 minutes");

            await ThenDeviceIsOffline(theDevice);
            await ThenNoReminder(typeof(Device), theDevice, "went-quiet");
        }
    }

    [BobcatRule("Scheduling a reminder under a name that's already used replaces it")]
    public class replacing_a_reminder(ActorSpecHost app) : actor_reminders(app)
    {
        [BobcatSpec]
        public async Task scheduling_under_a_name_already_used_replaces_the_reminder()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));
            await GivenElapsed("10 minutes");

            await WhenReceived(new DeviceReading(theDevice, 21.0));

            // Not the 5 minutes that were left of the first one
            await ThenReminderNextDueIn(typeof(Device), theDevice, "went-quiet", "15 minutes");
        }

        [BobcatSpec]
        public async Task a_replaced_reminder_does_not_fire_at_its_earlier_time()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));
            await GivenElapsed("10 minutes");
            await GivenReceived(new DeviceReading(theDevice, 21.0));

            // The first reading's reminder was due 5 minutes into this
            await WhenElapsed("10 minutes");

            await ThenDeviceIsNotOffline(theDevice);
            await ThenReminderNextDueIn(typeof(Device), theDevice, "went-quiet", "5 minutes");
        }
    }

    [BobcatRule("ScheduleReminder() schedules a one-time reminder at the time the handler gives it")]
    public class scheduling_a_one_time_reminder(ActorSpecHost app) : actor_reminders(app)
    {
        [BobcatSpec]
        public async Task a_handler_schedules_a_one_time_reminder()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new StartSubscription(theSubscription));
            await GivenReceived(new StartTrial(theSubscription, Minutes: 45));

            await WhenElapsed("45 minutes");

            await ThenOnTrial(theSubscription, false);
            await ThenNoReminder(typeof(Subscription), theSubscription, "trial-ends");
        }
    }

    [BobcatRule("ScheduleReminder() schedules a reminder that repeats at an interval, first due one interval from now")]
    public class scheduling_an_interval(ActorSpecHost app) : actor_reminders(app)
    {
        [BobcatSpec]
        public async Task a_handler_schedules_a_reminder_that_repeats_at_an_interval()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new StartSubscription(theSubscription));
            await GivenReceived(new BillEvery(theSubscription, Minutes: 30));

            await WhenElapsed("90 minutes");

            await ThenBilled(theSubscription, 3);
            await ThenReminderNextDueIn(typeof(Subscription), theSubscription, "billing", "30 minutes");
        }
    }

    [BobcatRule("ScheduleReminder() schedules a reminder on a cron schedule, first due at the schedule's next occurrence")]
    public class scheduling_with_cron(ActorSpecHost app) : actor_reminders(app)
    {
        [BobcatSpec]
        public async Task a_cron_reminder_is_first_due_at_the_next_occurrence_of_its_schedule()
        {
            GivenTheClockReads("09:20");
            await GivenReceived(new StartSubscription(theSubscription));

            // At the top of every hour
            await WhenReceived(new SendStatementsOn(theSubscription, Cron: "0 * * * *"));

            await ThenReminderNextDueIn(typeof(Subscription), theSubscription, "statement", "40 minutes");
        }
    }

    [BobcatRule("A cron reminder fires at every occurrence of its schedule")]
    public class cron_reminders_recur(ActorSpecHost app) : actor_reminders(app)
    {
        [BobcatSpec]
        public async Task a_cron_reminder_fires_at_every_occurrence_of_its_schedule()
        {
            GivenTheClockReads("09:20");
            await GivenReceived(new StartSubscription(theSubscription));
            await GivenReceived(new SendStatementsOn(theSubscription, Cron: "0 * * * *"));

            // 10:00 and 11:00
            await WhenElapsed("2 hours");

            await ThenStatementsSent(theSubscription, 2);
            await ThenReminderNextDueIn(typeof(Subscription), theSubscription, "statement", "40 minutes");
        }
    }

    [BobcatRule("CancelReminder() cancels a reminder by name, and it never fires again")]
    public class cancelling_a_reminder(ActorSpecHost app) : actor_reminders(app)
    {
        [BobcatSpec]
        public async Task a_reminder_its_actor_cancels_never_fires_again()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new StartSubscription(theSubscription));
            await GivenReceived(new BillEvery(theSubscription, Minutes: 30));
            await GivenElapsed("30 minutes");
            await GivenReceived(new StopBilling(theSubscription));

            await WhenElapsed("2 hours");

            // The one bill from before it was cancelled
            await ThenBilled(theSubscription, 1);
            await ThenNoReminder(typeof(Subscription), theSubscription, "billing");
        }
    }

    [BobcatRule("Completing an actor deletes its reminders")]
    public class when_its_actor_completes(ActorSpecHost app) : actor_reminders(app)
    {
        [BobcatSpec]
        public async Task completing_an_actor_deletes_its_reminders()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));

            await WhenReceived(new DecommissionDevice(theDevice));

            await ThenNoReminders(typeof(Device), theDevice);
        }
    }

    [BobcatRule("A passivated actor's reminders keep firing")]
    public class when_its_actor_is_passivated(ActorSpecHost app) : actor_reminders(app)
    {
        [BobcatSpec]
        public async Task a_reminder_fires_for_an_actor_that_was_dropped_from_memory()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new RegisterDevice(theDevice));
            await WhenPassivated(typeof(Device), theDevice);

            await WhenElapsed("1 minute");

            await ThenHealthChecks(theDevice, 1);
        }
    }

    [BobcatRule("A reminder that came due while nothing was running fires once when its actor's slot starts again, not once for every occurrence it missed")]
    public class missed_occurrences(ActorSpecHost app) : actor_reminders(app)
    {
        [BobcatSpec]
        public async Task occurrences_missed_while_the_slot_was_down_fire_once()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenSlotStopped(typeof(Device), theDevice);

            // Ten health checks came due with nothing running
            GivenTheClockReads("09:10");
            await GivenSlotStartedAgain(typeof(Device), theDevice);

            await WhenSlotsLookForDueReminders();

            await ThenHealthChecks(theDevice, 1);
            await ThenReminderNextDueIn(typeof(Device), theDevice, "health-check", "1 minute");
        }
    }

    [BobcatRule("A reminder whose message fails is tried again after ReminderRetryDelay, 30 seconds by default")]
    public class a_failed_reminder(ActorSpecHost app) : actor_reminders(app)
    {
        [BobcatSpec]
        public async Task a_failed_reminder_is_not_tried_again_before_the_retry_delay()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new StartSubscription(theSubscription));
            await GivenReceived(new BillEvery(theSubscription, Minutes: 30));
            await GivenReceived(new CardDeclined(theSubscription));

            // The bill comes due, and fails
            await GivenElapsed("30 minutes");
            await GivenReceived(new CardReplaced(theSubscription));

            await WhenElapsed("29 seconds");

            await ThenBilled(theSubscription, 0);
        }

        [BobcatSpec]
        public async Task a_failed_reminder_is_tried_again_after_the_retry_delay()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new StartSubscription(theSubscription));
            await GivenReceived(new BillEvery(theSubscription, Minutes: 30));
            await GivenReceived(new CardDeclined(theSubscription));

            // The bill comes due, and fails
            await GivenElapsed("30 minutes");
            await GivenReceived(new CardReplaced(theSubscription));

            await WhenElapsed("30 seconds");

            await ThenBilled(theSubscription, 1);
        }
    }
}
