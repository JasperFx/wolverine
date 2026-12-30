using Bobcat;
using Bobcat.Engine;
using Bobcat.Runtime;
using Bobcat.Xunit;
using JasperFx.Core;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Sagas;
using Wolverine.Configuration.Capabilities;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Util;

namespace ActorTests.Specs;

// GH-6948. Optional settings on one reminder: what to do about occurrences it missed, when it ends, how far its
// occurrences are spread out, and how late one may still be delivered. Plus a cap on how many due reminders a slot
// delivers per poll. Catching up on missed occurrences (11.1) and cron with a time zone (11.3) are out
[BobcatFeature("Reminder policies")]
[Collection<HostOf<reminder_policies, ActorSpecHost>>]
public abstract class reminder_policies(ActorSpecHost app) : ActorSpec(app), IAsyncLifetime
{
    private readonly Guid theSensor = Guid.NewGuid();
    private readonly Guid theOtherSensor = Guid.NewGuid();
    private readonly Guid theBeacon = Guid.NewGuid();
    private Action? _restore;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _restore?.Invoke();
        return ValueTask.CompletedTask;
    }

    [BobcatRule("A reminder with no policy fires once for all the occurrences it missed")]
    public class with_no_policy(ActorSpecHost app) : reminder_policies(app)
    {
        [BobcatSpec]
        public async Task a_reminder_with_no_policy_fires_once_after_its_slot_was_without_an_owner()
        {
            GivenTheClockReads("12:00");
            await GivenReceived(new InstallSensor(theSensor));
            await GivenReceived(new PollSensorEvery(theSensor, 5));

            await WhenTheSlotHasNoOwner(theSensor, "12:01", "12:23");

            await ThenPolled(theSensor, 1);
            await ThenPollNextDueAt(theSensor, "12:28");
        }

        [BobcatSpec]
        public async Task a_reminder_with_no_policy_fires_once_when_its_paused_actor_is_resumed()
        {
            GivenTheClockReads("12:00");
            await GivenReceived(new InstallSensor(theSensor));
            await GivenReceived(new PollSensorEvery(theSensor, 5));
            await GivenPausedUntil(theSensor, "12:01", "12:23");

            await WhenResumedAndTheSlotsLook(theSensor);

            await ThenPolled(theSensor, 1);
        }
    }

    [BobcatRule("A reminder that skips missed occurrences fires nothing for them, and carries on from the first occurrence of its schedule after now")]
    public class skipping_missed_occurrences(ActorSpecHost app) : reminder_policies(app)
    {
        [BobcatSpec]
        public async Task a_skipping_reminder_fires_nothing_for_the_occurrences_missed_while_its_slot_had_no_owner()
        {
            GivenTheClockReads("12:00");
            await GivenReceived(new InstallSensor(theSensor));
            await GivenReceived(new PollSensorEvery(theSensor, 5, SkipMissed: true));

            await WhenTheSlotHasNoOwner(theSensor, "12:01", "12:23");

            await ThenPolled(theSensor, 0);
            await ThenPollNextDueAt(theSensor, "12:25");
        }

        [BobcatSpec]
        public async Task a_skipping_reminder_fires_nothing_for_the_occurrences_missed_while_its_actor_was_paused()
        {
            GivenTheClockReads("12:00");
            await GivenReceived(new InstallSensor(theSensor));
            await GivenReceived(new PollSensorEvery(theSensor, 5, SkipMissed: true));
            await GivenPausedUntil(theSensor, "12:01", "12:23");

            await WhenResumedAndTheSlotsLook(theSensor);

            await ThenPolled(theSensor, 0);
            await ThenPollNextDueAt(theSensor, "12:25");
        }

        [BobcatSpec]
        public async Task a_skipping_reminder_still_fires_every_occurrence_it_does_not_miss()
        {
            GivenTheClockReads("12:00");
            await GivenReceived(new InstallSensor(theSensor));
            await GivenReceived(new PollSensorEvery(theSensor, 5, SkipMissed: true));

            await WhenElapsed("20 minutes");

            await ThenPolled(theSensor, 4);
        }
    }

    [BobcatRule("A reminder with an end time deletes itself once that time has passed")]
    public class an_end_time(ActorSpecHost app) : reminder_policies(app)
    {
        [BobcatSpec]
        public async Task a_reminder_stops_and_is_deleted_after_its_end_time()
        {
            GivenTheClockReads("12:00");
            await GivenReceived(new InstallSensor(theSensor));
            await GivenReceived(new PollSensorEvery(theSensor, 5, Until: Elapsed.At("12:30")));

            await WhenElapsed("1 hour");

            await ThenPolled(theSensor, 6);
            await ThenNoPollReminder(theSensor);
        }

        [BobcatSpec]
        public async Task a_reminder_whose_end_time_passed_while_its_slot_had_no_owner_is_deleted()
        {
            GivenTheClockReads("11:50");
            await GivenReceived(new InstallSensor(theSensor));
            await GivenReceived(new PollSensorEvery(theSensor, 5, Until: Elapsed.At("12:00")));

            await WhenTheSlotHasNoOwner(theSensor, "11:58", "12:30");

            await ThenPolled(theSensor, 0);
            await ThenNoPollReminder(theSensor);
        }
    }

    [BobcatRule("A reminder with a limit on how many times it fires deletes itself after that many firings")]
    public class a_limit_on_firings(ActorSpecHost app) : reminder_policies(app)
    {
        [BobcatSpec]
        public async Task a_reminder_is_deleted_after_its_last_allowed_firing()
        {
            GivenTheClockReads("12:00");
            await GivenReceived(new InstallSensor(theSensor));
            await GivenReceived(new PollSensorEvery(theSensor, 5, Times: 3));

            await WhenElapsed("30 minutes");

            await ThenPolled(theSensor, 3);
            await ThenNoPollReminder(theSensor);
        }
    }

    [BobcatRule("A skipped occurrence of one reminder does not hold up the reminders that come due after it")]
    public class a_skipped_occurrence(ActorSpecHost app) : reminder_policies(app)
    {
        // The specifications of this class share one application and its slots, so a reminder that skips missed
        // occurrences, left behind by an earlier specification at an earlier time of day, is found missed by the next one.
        // Skipping it delivers nothing, and that must not end the time that is passing
        [BobcatSpec]
        public async Task a_skipped_occurrence_does_not_hold_up_a_later_reminder()
        {
            GivenTheClockReads("11:00");
            await GivenReceived(new InstallSensor(theOtherSensor));
            await GivenReceived(new PollSensorEvery(theOtherSensor, 5, SkipMissed: true));
            GivenTheClockReads("12:00");
            await GivenReceived(new InstallSensor(theSensor));
            await GivenReceived(new PollSensorEvery(theSensor, 5, Times: 3));

            await WhenElapsed("30 minutes");

            await ThenPolled(theSensor, 3);
        }
    }

    [BobcatRule("A reminder with jitter moves each occurrence later by a random amount, never more than its bound")]
    public class jitter_on_an_occurrence(ActorSpecHost app) : reminder_policies(app)
    {
        [BobcatSpec]
        public async Task each_occurrence_is_moved_by_no_more_than_the_jitter()
        {
            GivenTheClockReads("12:00");
            var sensors = await GivenSensorsPolling(20, 5, 30);

            var delivered = await WhenTheOccurrencesAreWorkedOut(sensors);

            ThenEveryOccurrenceIsWithin(delivered, "12:05", 30);
        }
    }

    [BobcatRule("The jitter of one occurrence of one reminder is always the same, so a restart does not reshuffle it")]
    public class the_same_jitter_every_time(ActorSpecHost app) : reminder_policies(app)
    {
        [BobcatSpec]
        public async Task the_jitter_of_an_occurrence_is_the_same_after_the_slot_restarts()
        {
            GivenTheClockReads("12:00");
            await GivenReceived(new InstallSensor(theSensor));
            await GivenReceived(new PollSensorEvery(theSensor, 5, JitterSeconds: 30));
            var before = await GivenTheOccurrenceWorkedOut(theSensor);

            await WhenTheSlotHasNoOwner(theSensor, "12:01", "12:02");

            await ThenTheOccurrenceIsStill(theSensor, before);
        }
    }

    [BobcatRule("A one-time reminder found later than its delivery window is dropped, not fired")]
    public class a_delivery_window(ActorSpecHost app) : reminder_policies(app)
    {
        [BobcatSpec]
        public async Task a_one_time_reminder_that_is_too_late_is_not_fired()
        {
            GivenTheClockReads("11:40");
            await GivenReceived(new InstallSensor(theSensor));
            await GivenReceived(new WarnOwnerAt(theSensor, Elapsed.At("12:00"), DeliverWithinMinutes: 15));

            await WhenTheSlotHasNoOwner(theSensor, "11:50", "13:00");

            await ThenWarned(theSensor, 0);
            await ThenNoReminders(typeof(Sensor), theSensor);
        }

        [BobcatSpec]
        public async Task a_one_time_reminder_found_inside_its_delivery_window_still_fires()
        {
            GivenTheClockReads("11:40");
            await GivenReceived(new InstallSensor(theSensor));
            await GivenReceived(new WarnOwnerAt(theSensor, Elapsed.At("12:00"), DeliverWithinMinutes: 15));

            await WhenTheSlotHasNoOwner(theSensor, "11:50", "12:10");

            await ThenWarned(theSensor, 1);
        }
    }

    [BobcatRule("A one-time reminder with no delivery window fires however late it is found")]
    public class no_delivery_window(ActorSpecHost app) : reminder_policies(app)
    {
        [BobcatSpec]
        public async Task a_late_one_time_reminder_with_no_delivery_window_still_fires()
        {
            GivenTheClockReads("11:40");
            await GivenReceived(new InstallSensor(theSensor));
            await GivenReceived(new WarnOwnerAt(theSensor, Elapsed.At("12:00")));

            await WhenTheSlotHasNoOwner(theSensor, "11:50", "23:50");

            await ThenWarned(theSensor, 1);
        }
    }

    [BobcatRule("An occurrence of a recurring reminder found later than its delivery window is skipped, and the reminder carries on")]
    public class a_late_recurring_reminder(ActorSpecHost app) : reminder_policies(app)
    {
        [BobcatSpec]
        public async Task a_late_occurrence_of_a_recurring_reminder_is_skipped()
        {
            GivenTheClockReads("11:00");
            await GivenReceived(new InstallSensor(theSensor));
            await GivenReceived(new PollSensorEvery(theSensor, 60, DeliverWithinMinutes: 15));

            await WhenTheSlotHasNoOwner(theSensor, "11:50", "12:40");

            await ThenPolled(theSensor, 0);
            await ThenPollNextDueAt(theSensor, "13:00");
        }
    }

    [BobcatRule("A slot delivers no more due reminders per poll than its limit, the earliest first")]
    public class a_limit_for_each_poll(ActorSpecHost app) : reminder_policies(app)
    {
        [BobcatSpec]
        public async Task a_backlog_of_overdue_reminders_is_spread_over_several_polls()
        {
            GivenTheClockReads("12:00");
            await GivenNoOtherRemindersAreWaiting();
            var sensors = await GivenSensorsWithAWarningAt(5, "12:05");

            GivenAtMostRemindersPerPoll(2);
            GivenTheClockReads("12:30");

            var counts = await WhenTheSlotsLookThreeTimes();

            ThenSpreadOverPolls(counts, 2, 5);
            await ThenEveryOneWarnedOnce(sensors);
        }

        [BobcatSpec]
        public async Task a_slot_with_no_limit_delivers_every_due_reminder_at_its_first_poll()
        {
            GivenTheClockReads("12:00");
            await GivenNoOtherRemindersAreWaiting();
            var sensors = await GivenSensorsWithAWarningAt(5, "12:05");

            GivenTheClockReads("12:30");

            var counts = await WhenTheSlotsLookThreeTimes();

            ThenAllAtTheFirstPoll(counts, 5);
        }
    }

    [BobcatRule("A reminder declared on the actor type takes the same policies as one a handler schedules")]
    public class policies_of_a_declared_reminder(ActorSpecHost app) : reminder_policies(app)
    {
        [BobcatSpec]
        public async Task a_declared_reminder_carries_its_policies_to_every_actor_of_the_type()
        {
            await WhenReceived(new InstallBeacon(theBeacon));

            await ThenPingPolicyIs(theBeacon, "skips missed occurrences");
        }
    }

    [BobcatRule("An actor's reminders are listed with their policies")]
    public class listing_the_policies(ActorSpecHost app) : reminder_policies(app)
    {
        [BobcatSpec]
        public async Task the_registry_lists_a_reminders_policies()
        {
            GivenTheClockReads("12:00");
            await GivenReceived(new InstallSensor(theSensor));

            await WhenReceived(new PollSensorEvery(theSensor, 5, SkipMissed: true, Times: 100, JitterSeconds: 30,
                Until: Elapsed.At("12:00").AddDays(30)));

            await ThenPollPolicyIs(theSensor,
                "skips missed occurrences, until 2027-03-31 12:00:00Z, at most 100 times, jitter of 00:00:30");
        }

        [BobcatSpec]
        public void the_description_of_an_actor_type_shows_the_policies_of_its_declared_reminders()
        {
            var description = WhenBeaconTypeDescribed();

            ThenDescribedAs(description, "skips missed occurrences");
        }
    }

    [BobcatRule("A reminder stored before policies existed behaves as it always did")]
    public class reminders_from_before_the_upgrade(ActorSpecHost app) : reminder_policies(app)
    {
        [BobcatSpec]
        public async Task a_reminder_stored_before_the_upgrade_keeps_firing_once_for_missed_occurrences()
        {
            GivenTheClockReads("12:00");
            await GivenReceived(new InstallSensor(theSensor));
            await GivenAPollStoredWithNoPolicy(theSensor, "12:05", 5);

            await WhenTheSlotHasNoOwner(theSensor, "12:01", "12:23");

            await ThenPolled(theSensor, 1);
            await ThenPollPolicyIs(theSensor, "no policy");
        }
    }

    // ---- steps -----------------------------------------------------------------------------

    [When("the slot of the sensor {id} has no owner from {from} to {to}, then starts again and looks for due reminders")]
    public async Task WhenTheSlotHasNoOwner(Guid id, string from, string to)
    {
        GivenTheClockReads(from);
        await GivenSlotStopped(typeof(Sensor), id);
        GivenTheClockReads(to);
        await GivenSlotStartedAgain(typeof(Sensor), id);
        await WhenSlotsLookForDueReminders();
    }

    [Given("{count} sensors are installed, each polled every {minutes} minutes with a jitter of {seconds} seconds")]
    public async Task<Guid[]> GivenSensorsPolling(int count, int minutes, int seconds)
    {
        var sensors = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var sensor in sensors)
        {
            await GivenReceived(new InstallSensor(sensor));
            await GivenReceived(new PollSensorEvery(sensor, minutes, JitterSeconds: seconds));
        }

        return sensors;
    }

    [Given("{count} sensors are installed, each with a warning to its owner due at {time}")]
    public async Task<Guid[]> GivenSensorsWithAWarningAt(int count, string time)
    {
        var sensors = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var sensor in sensors)
        {
            await GivenReceived(new InstallSensor(sensor));
            await GivenReceived(new WarnOwnerAt(sensor, Elapsed.At(time)));
        }

        return sensors;
    }

    [Given("the sensor {id} is paused from {from} to {to}")]
    public async Task GivenPausedUntil(Guid id, string from, string to)
    {
        GivenTheClockReads(from);
        await GivenPaused(typeof(Sensor), id, "maintenance");

        // The slot looks for due reminders while the sensor is paused, and leaves them waiting
        BobcatClock.Controllable().SetUtcNow(Elapsed.At(to).AddMinutes(-1));
        await WhenSlotsLookForDueReminders();
        GivenTheClockReads(to);
    }

    [When("the sensor {id} is resumed, and the slots look for due reminders")]
    public async Task WhenResumedAndTheSlotsLook(Guid id)
    {
        await WhenResumed(typeof(Sensor), id);
        await WhenSlotsLookForDueReminders();
    }

    // GH-7049. The specifications of this class share one application and its slots, and the reminders an earlier
    // one left behind (a poll every five minutes, say) come due at the same times of the same day. A specification
    // that counts what the slots deliver starts with nothing else waiting
    [Given("no other actor's reminder is waiting in the slots")]
    public async Task GivenNoOtherRemindersAreWaiting()
    {
        var actors = theRuntime.ActorRuntime()!;
        var store = App.Host.GetRuntime().Storage.Actors;

        foreach (var slot in actors.AllSlots())
        {
            var aliases = actors.Types.Where(x => x.Topology == slot.Topology).Select(x => x.Alias).ToArray();
            var stored = await store.LoadRemindersAsync(aliases, slot.Index, slot.Topology.Slots.Length,
                CancellationToken.None);
            if (stored.Count > 0)
            {
                await store.ApplyReminderChangesAsync(
                    stored.Select(x => ActorReminderChange.Delete(x.ActorUri, x.Name)).ToArray(), CancellationToken.None);
            }

            slot.Reminders.Clear();
        }
    }

    [Given("the slots deliver at most {max} due reminders per poll")]
    public void GivenAtMostRemindersPerPoll(int max)
    {
        var options = theRuntime.ActorRuntime()!.Options;
        options.MaxRemindersPerPoll = max;
        _restore = () => options.MaxRemindersPerPoll = null;
    }

    [When("the slots look for due reminders three times")]
    public async Task<int[][]> WhenTheSlotsLookThreeTimes()
    {
        // What each slot delivered at each poll
        var polls = new int[3][];
        var actors = theRuntime.ActorRuntime()!;
        for (var i = 0; i < 3; i++)
        {
            var now = Clock.GetUtcNow();
            polls[i] = actors.AllSlots().Select(x => x.Ownership).OfType<ActorSlotOwnership>()
                .Select(x => x.FireDueReminders(now)).ToArray();
            await dueRemindersAreHandledAsync();
        }

        return polls;
    }

    [When("the next occurrence of each sensor's poll reminder is worked out")]
    public async Task<DateTimeOffset[]> WhenTheOccurrencesAreWorkedOut(Guid[] ids)
    {
        var list = new List<DateTimeOffset>();
        foreach (var id in ids) list.Add(await dueAtAsync(id));
        return list.ToArray();
    }

    [Given("the next occurrence of the sensor {id}'s poll reminder was worked out")]
    public Task<DateTimeOffset> GivenTheOccurrenceWorkedOut(Guid id) => dueAtAsync(id);

    private async Task<DateTimeOffset> dueAtAsync(Guid id)
    {
        var reminder = (await theRegistry.RemindersAsync(UriOf(typeof(Sensor), id))).Single(x => x.Name == "poll");
        return reminder.DueAt;
    }

    [Given("a poll reminder of the sensor {id}, due at {time} and every {minutes} minutes, stored by a version without reminder policies")]
    public async Task GivenAPollStoredWithNoPolicy(Guid id, string time, int minutes)
    {
        var uri = UriOf(typeof(Sensor), id).ToString();
        var row = (await theRegistry.FindAsync(new Uri(uri)))!.Record;

        await App.Host.GetRuntime().Storage.Actors.ApplyReminderChangesAsync([
            ActorReminderChange.Replace(new ActorReminder
            {
                ActorUri = uri,
                Name = "poll",
                Alias = "sensor",
                PlacementHash = row.PlacementHash,
                MessageType = typeof(PollSensor).ToMessageTypeName(),
                Body = "{}",
                NextDue = Elapsed.At(time),
                Interval = TimeSpan.FromMinutes(minutes)
            })
        ], CancellationToken.None);
    }

    [When("the description of the Beacon actor type is read")]
    public ActorDescriptor WhenBeaconTypeDescribed() => theRuntime.ActorRuntime()!.Describe(typeof(Beacon))!;

    [Then("the sensor {id} has been polled {count} time(s)")]
    public async Task ThenPolled(Guid id, int count)
    {
        var sensor = await storedAsync<Sensor>(id);
        SpecAssert.Check("polls", sensor?.Polls ?? -1, count);
    }

    [Then("the owner of the sensor {id} has been warned {count} time(s)")]
    public async Task ThenWarned(Guid id, int count)
    {
        var sensor = await storedAsync<Sensor>(id);
        SpecAssert.Check("warnings", sensor?.Warnings ?? -1, count);
    }

    [Then("the owner of every sensor has been warned once")]
    public async Task ThenEveryOneWarnedOnce(Guid[] ids)
    {
        foreach (var id in ids) await ThenWarned(id, 1);
    }

    [Then("the sensor {id}'s poll reminder is next due at {time}")]
    public async Task ThenPollNextDueAt(Guid id, string time)
    {
        // A skipped occurrence is saved right after the slot skipped it
        await SpecAssert.EventuallyAsync("next due", async () =>
            (await theRegistry.RemindersAsync(UriOf(typeof(Sensor), id))).FirstOrDefault(x => x.Name == "poll")?.NextDue,
            (DateTimeOffset?)Elapsed.At(time), timeout: Timeout);
    }

    [Then("the sensor {id} has no poll reminder")]
    public async Task ThenNoPollReminder(Guid id)
    {
        await SpecAssert.EventuallyAsync("poll reminder", async () =>
            (await theRegistry.RemindersAsync(UriOf(typeof(Sensor), id))).Any(x => x.Name == "poll"), false,
            timeout: Timeout);
    }

    [Then("every sensor's poll comes due between {time} and {seconds} seconds later, and not all at the same moment")]
    public void ThenEveryOccurrenceIsWithin(DateTimeOffset[] dueAts, string time, int seconds)
    {
        var nominal = Elapsed.At(time);
        SpecAssert.Fact(dueAts.All(x => x >= nominal && x <= nominal.AddSeconds(seconds)),
            $"every poll comes due between {time} and {seconds} seconds later");
        SpecAssert.Fact(dueAts.Distinct().Count() > 1, "the polls do not all come due at the same moment");
    }

    [Then("the next occurrence of the sensor {id}'s poll reminder is still the same")]
    public async Task ThenTheOccurrenceIsStill(Guid id, DateTimeOffset before) =>
        SpecAssert.Check("due at", await dueAtAsync(id), before);

    [Then("no slot delivered more than {max} reminders at one poll, and the {count} reminders were delivered over more than one poll")]
    public void ThenSpreadOverPolls(int[][] polls, int max, int count)
    {
        SpecAssert.Fact(polls.All(poll => poll.All(x => x <= max)), $"no slot delivered more than {max} at one poll");
        SpecAssert.Check("delivered in all", polls.Sum(poll => poll.Sum()), count);
        SpecAssert.Fact(polls[0].Sum() < count, "the first poll left some for later");
    }

    [Then("the first poll delivered all {count} reminders")]
    public void ThenAllAtTheFirstPoll(int[][] polls, int count) =>
        SpecAssert.Check("delivered at the first poll", polls[0].Sum(), count);

    [Then("the sensor {id}'s poll reminder is listed as: {policy}")]
    public async Task ThenPollPolicyIs(Guid id, string policy)
    {
        var reminder = (await theRegistry.RemindersAsync(UriOf(typeof(Sensor), id))).FirstOrDefault(x => x.Name == "poll");
        SpecAssert.Check("policy", reminder?.Policy?.ToString() ?? (reminder == null ? "no reminder" : "no policy"), policy);
    }

    [Then("the beacon {id}'s ping reminder is listed as: {policy}")]
    public async Task ThenPingPolicyIs(Guid id, string policy)
    {
        var reminder = (await theRegistry.RemindersAsync(UriOf(typeof(Beacon), id))).FirstOrDefault(x => x.Name == "ping");
        SpecAssert.Check("policy", reminder?.Policy?.ToString() ?? "no policy", policy);
    }

    [Then("the beacon's reminder is described as: {text}")]
    public void ThenDescribedAs(ActorDescriptor description, string text)
    {
        var reminder = description.Reminders.Single(x => x.Name == "ping");
        SpecAssert.Check("policy", reminder.Policy ?? "no policy", text);
    }

    private async Task<T?> storedAsync<T>(Guid id) where T : Saga
    {
        var storage = await SagaSupport<Guid, T>.EnrollAndFetchSagaStorage(new MessageContext(theRuntime));
        await using (storage.ConfigureAwait(false))
        {
            return await storage.LoadAsync(id, CancellationToken.None);
        }
    }
}
