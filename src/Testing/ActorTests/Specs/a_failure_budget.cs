using Bobcat;
using Bobcat.Xunit;
using JasperFx.Core;
using Wolverine;
using Wolverine.Actors;

namespace ActorTests.Specs;

// GH-6943. A failure budget that parks a broken actor (decisions 6.1-6.4, 12/27): a parked actor is Paused with a reason
// Wolverine writes and a stored IsParked flag; only final failures count (dead-lettered, discarded by an error policy, a
// failed reminder message), not an attempt that will be retried, the retry after a stale copy, or a failed ask; resume is
// manual only; an ask to a parked actor is refused at once. The actor's own retry of a ConcurrencyException (GH-7023) is
// left as it is: only its final outcome counts.
//
// From the Pending specifications (Planned/failure_budget_6943.cs, now gone): automatic resume with a doubling delay is
// out of the first version (6.3); "every failed attempt counts" was decided against (6.2); a failed load counts through
// the message whose load failed, which ends in the dead letter queue like any other.
[BobcatFeature("A failure budget that parks a broken actor")]
[Collection<HostOf<a_failure_budget, FailureBudgetSpecHost>>]
public abstract class a_failure_budget(FailureBudgetSpecHost app) : ActorSpec(app)
{
    private readonly Guid thePump = Guid.NewGuid();
    private readonly Guid otherPump = Guid.NewGuid();

    [BobcatRule("An actor that uses up its failure budget is parked")]
    public class using_up_the_budget(FailureBudgetSpecHost app) : a_failure_budget(app)
    {
        [BobcatSpec]
        public async Task five_failures_within_a_minute_park_the_pump()
        {
            GivenTheClockReads("09:00");
            await GivenPump(thePump);
            await GivenPumpFailures(4, thePump);

            await WhenPumpReadingFails(thePump);

            await ThenPumpParked(thePump, "Parked after 5 failure(s) within 00:01:00; the last failure: InvalidOperationException");
        }

        [BobcatSpec]
        public async Task four_failures_do_not_park_the_pump()
        {
            GivenTheClockReads("09:00");
            await GivenPump(thePump);
            await GivenPumpFailures(3, thePump);

            await WhenPumpReadingFails(thePump);
            await WhenReceived(new PumpReading(thePump, 20.5));

            await ThenPumpNotParked(thePump);
            await ThenPumpReadings(thePump, "20.5");
        }

        [BobcatSpec]
        public async Task five_failures_spread_over_more_than_a_minute_do_not_park_the_pump()
        {
            GivenTheClockReads("09:00");
            await GivenPump(thePump);
            await GivenPumpFailuresApart(4, thePump, "30 seconds");
            await GivenElapsed("30 seconds");

            await WhenPumpReadingFails(thePump);

            await ThenPumpNotParked(thePump);
        }
    }

    [BobcatRule("A parked actor holds its messages in order, and handles them once it is resumed")]
    public class while_an_actor_is_parked(FailureBudgetSpecHost app) : a_failure_budget(app)
    {
        [BobcatSpec]
        public async Task a_parked_pump_holds_its_readings_until_it_is_resumed()
        {
            GivenTheClockReads("09:00");
            await GivenPump(thePump);
            await GivenPumpFailures(5, thePump);
            await ThenPumpParked(thePump, "Parked after 5 failure(s)");
            await GivenPumpReadingsWaiting("20.5, 21, 21.5", thePump);

            await WhenResumed(typeof(Pump), thePump);

            await ThenPumpReadings(thePump, "20.5, 21, 21.5");
            await ThenPumpNotParked(thePump);
        }

        [BobcatSpec]
        public async Task a_pump_parked_before_it_was_installed_can_be_resumed()
        {
            GivenTheClockReads("09:00");
            await GivenPumpFailures(5, thePump);
            await ThenPumpParked(thePump, "Parked after 5 failure(s)");
            await GivenSentWithoutWaiting(new InstallPump(thePump));
            await ThenHolding(typeof(Pump), thePump, 1);

            await WhenResumed(typeof(Pump), thePump);

            await ThenPumpNotParked(thePump);
            await WhenReceived(new PumpReading(thePump, 20.5));
            await ThenPumpReadings(thePump, "20.5");
        }

        [BobcatSpec]
        public async Task another_pump_in_the_same_slot_carries_on()
        {
            GivenTheClockReads("09:00");
            await GivenPump(thePump);
            await GivenPump(otherPump);
            await GivenPumpFailures(5, thePump);

            await WhenReceived(new PumpReading(otherPump, 20.5));

            await ThenPumpReadings(otherPump, "20.5");
        }
    }

    [BobcatRule("The park is recorded on the actor's registry row, so the slot's next owner keeps the actor parked")]
    public class the_park_survives_a_new_owner(FailureBudgetSpecHost app) : a_failure_budget(app)
    {
        [BobcatSpec]
        public async Task the_park_survives_the_slot_stopping_and_starting_again()
        {
            GivenTheClockReads("09:00");
            await GivenPump(thePump);
            await GivenPumpFailures(5, thePump);
            await ThenPumpParked(thePump, "Parked after 5 failure(s)");
            await GivenSlotStopped(typeof(Pump), thePump);
            await GivenSlotStartedAgain(typeof(Pump), thePump);

            await WhenSentWithoutWaiting(new PumpReading(thePump, 20.5));

            await ThenHolding(typeof(Pump), thePump, 1);
            await ThenPumpParked(thePump, "Parked after 5 failure(s)");
        }
    }

    [BobcatRule("A message that is dead-lettered and a failed reminder each count as a failure")]
    public class what_counts_as_a_failure(FailureBudgetSpecHost app) : a_failure_budget(app)
    {
        [BobcatSpec]
        public async Task a_failing_reminder_parks_the_pump_and_stops_being_delivered()
        {
            GivenTheClockReads("09:00");
            await GivenPump(thePump);
            await GivenReceived(new BreakPumpSelfTest(thePump));

            // The self test comes due every minute, and a failed one is tried again 10 seconds later
            await WhenElapsed("10 minutes");

            await ThenPumpParked(thePump, "the last failure: InvalidOperationException: The pump failed its self test");
            await ThenPumpSelfTests(thePump, 0);
        }
    }

    [BobcatRule("A failed ask does not count as a failure, because its caller hears about it")]
    public class a_failed_ask(FailureBudgetSpecHost app) : a_failure_budget(app)
    {
        [BobcatSpec]
        public async Task a_failed_ask_does_not_count()
        {
            GivenTheClockReads("09:00");
            await GivenPump(thePump);
            await GivenPumpFailures(4, thePump);

            await WhenPumpAsked(thePump, -1.0);

            ThenTheAskFailed("A pump cannot read -1");
            await ThenPumpNotParked(thePump);
        }
    }

    [BobcatRule("An ask to a parked actor is refused at once, with the reason it was parked")]
    public class asking_a_parked_actor(FailureBudgetSpecHost app) : a_failure_budget(app)
    {
        [BobcatSpec]
        public async Task an_ask_to_a_parked_pump_is_refused()
        {
            GivenTheClockReads("09:00");
            await GivenPump(thePump);
            await GivenPumpFailures(5, thePump);
            await ThenPumpParked(thePump, "Parked after 5 failure(s)");

            await WhenPumpAsked(thePump, 20.5);

            ThenTheAskWasRefused(ActorAskRefusal.Parked);
            ThenToldWithin("4 seconds");
        }
    }

    [BobcatRule("The retry after a stale copy does not count as a failure")]
    public class a_retry_after_a_stale_copy(FailureBudgetSpecHost app) : a_failure_budget(app)
    {
        [BobcatSpec]
        public async Task a_reading_that_succeeds_on_its_retry_after_a_stale_copy_does_not_count()
        {
            GivenTheClockReads("09:00");
            await GivenPump(thePump);
            await GivenPumpFailures(4, thePump);
            await GivenReceived(new PumpReading(thePump, 20.0));
            await GivenPumpReadingOutsideTheMailbox(thePump, 20.5);

            await WhenReceived(new PumpReading(thePump, 21.0));

            ThenRetried();
            await ThenPumpReadings(thePump, "20, 20.5, 21");
            await ThenPumpNotParked(thePump);
        }
    }
}

[BobcatFeature("A failure budget is only for actor types that have one")]
[BobcatRule("No actor is parked unless its type has a failure budget")]
[Collection<SharedHost<ActorSpecHost>>]
public class no_failure_budget(ActorSpecHost app) : ActorSpec(app)
{
    private readonly Guid thePump = Guid.NewGuid();

    [BobcatSpec]
    public async Task a_pump_with_no_budget_is_never_parked()
    {
        await GivenPump(thePump);
        await GivenPumpFailures(8, thePump);

        await WhenReceived(new PumpReading(thePump, 20.5));

        await ThenPumpNotParked(thePump);
        await ThenPumpReadings(thePump, "20.5");
    }
}

/// <summary>
///     Pumps parked after 5 final failures within a minute, and a failed reminder tried again after 10 seconds
/// </summary>
public class FailureBudgetSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_failure_budget";

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors)
    {
        actors.ReminderRetryDelay = 10.Seconds();
        actors.ForActor<Pump>(x => x.ParkAfter(5, 1.Minutes()));
    }
}
