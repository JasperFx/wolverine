using Bobcat;
using Bobcat.Xunit;
using JasperFx.Core;
using JasperFx.Resources;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Transports;
using Wolverine.Configuration;

namespace ActorTests.Specs;

// GH-6942. A mailbox bound per actor type with an overflow policy, a control lane for Wolverine's own controls, the depth
// of each actor's mailbox, and back pressure that says which actors hold the most messages (decisions 5.1-5.3, 12/27):
// DeadLetter, Discard and Park only, no Defer in the first version; only Wolverine's own controls use the lane; no default
// bound until the perf rig (#6936) has numbers.
//
// From the Pending specifications (Planned/mailbox_bound_and_control_lane_6942.cs, now gone):
// - Defer was decided out of the first version (5.1)
// - the control lane is opt-in (ActorOptions.ControlLane) in this version, so a control stays ordered with the actor's
//   own messages unless an application turns the lane on
// - the two-node specification is in TwoNodes/several_actors_on_two_nodes.cs
// - CHANGED 12/29 (Jeremy): Wolverine's own controls get past a full mailbox whether or not the control lane is on.
//   Until then only the lane kept them out of the limit's way, and with it off a control was dead-lettered, discarded
//   or the cause of a parking like any message. With the lane off a control still waits its turn in the mailbox: it is
//   only never turned away, and it is not counted against the limit
[BobcatFeature("Mailbox limits")]
[Collection<HostOf<mailbox_limits, ActorSpecHost>>]
public abstract class mailbox_limits(ActorSpecHost app) : ActorSpec(app), IAsyncDisposable
{
    private readonly Guid thePump = Guid.NewGuid();
    private readonly Guid pumpA = Guid.NewGuid();
    private readonly Guid pumpB = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatRule("A mailbox has no limit unless one is set")]
    public class no_limit_by_default(ActorSpecHost app) : mailbox_limits(app)
    {
        [BobcatSpec]
        public async Task a_mailbox_with_no_limit_takes_every_message()
        {
            await GivenPump(thePump);
            await GivenPumpBusy(thePump, 1.0);

            await GivenPumpReadingsWaiting("2, 3, 4, 5, 6, 7, 8, 9, 10, 11", thePump);

            await ThenPumpQueue(10, thePump);
            await ThenNoPumpReadingDeadLettered();
        }
    }

    [BobcatRule("The depth of one actor's mailbox can be seen")]
    public class the_depth_of_a_mailbox(ActorSpecHost app) : mailbox_limits(app)
    {
        [BobcatSpec]
        public async Task the_registry_says_how_many_messages_wait_in_an_actors_mailbox()
        {
            await GivenPump(thePump);
            await GivenPumpBusy(thePump, 1.0);
            await GivenPumpReadingsWaiting("2, 3, 4, 5, 6, 7, 8", thePump);

            await WhenPumpLookedUp(thePump);

            ThenSnapshotDepth(7);
        }

        [BobcatSpec]
        public async Task the_deepest_mailboxes_are_reported_deepest_first()
        {
            Label(typeof(Pump), pumpA, "pump A");
            Label(typeof(Pump), pumpB, "pump B");
            await GivenPump(pumpA);
            await GivenPump(pumpB);
            await GivenPumpBusy(pumpA, 1.0);
            await GivenPumpBusy(pumpB, 1.0);
            await GivenPumpReadingsWaiting("2, 3", pumpB);
            await GivenPumpReadingsWaiting("2, 3, 4, 5, 6", pumpA);

            await WhenDeepestAskedFor(2);

            ThenDeepest("pump A with 5, pump B with 2");
        }
    }
}

/// <summary>Pumps whose mailboxes hold at most 3 messages, and dead-letter what arrives beyond that</summary>
public class DeadLetteringMailboxSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_mailbox_dead_letter";

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors) =>
        actors.ForActor<Pump>(x => x.MailboxLimit(3, ActorMailboxOverflow.DeadLetter));
}

/// <summary>Pumps whose mailboxes hold at most 3 messages, and discard what arrives beyond that</summary>
public class DiscardingMailboxSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_mailbox_discard";

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors) =>
        actors.ForActor<Pump>(x => x.MailboxLimit(3, ActorMailboxOverflow.Discard));
}

/// <summary>Pumps whose mailboxes hold at most 3 messages, and are parked when one more arrives</summary>
public class ParkingMailboxSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_mailbox_park";

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors) =>
        actors.ForActor<Pump>(x => x.MailboxLimit(3, ActorMailboxOverflow.Park));
}

[BobcatFeature("Mailbox limits: dead-letter what does not fit")]
[BobcatRule("A message that arrives at a full mailbox is dead-lettered with the reason, when that is the policy")]
public class a_full_mailbox_dead_letters(DeadLetteringMailboxSpecHost app)
    : ActorSpec(app), IClassFixture<DeadLetteringMailboxSpecHost>, IAsyncDisposable
{
    private readonly Guid thePump = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatSpec]
    public async Task a_reading_that_does_not_fit_is_dead_lettered()
    {
        DeadLettersFailTheAct = false;
        await GivenPump(thePump);
        await GivenPumpBusy(thePump, 20.0);
        await GivenPumpReadingsWaiting("20.5, 21, 21.5", thePump);

        await WhenPumpReadingArrives(22.0, thePump);
        await WhenPumpLetThrough(thePump);

        await ThenDeadLetteredForAFullMailbox(22.0);
        await ThenPumpReadings(thePump, "20, 20.5, 21, 21.5");
    }
}

[BobcatFeature("Mailbox limits: discard what does not fit")]
[BobcatRule("A message that arrives at a full mailbox is dropped, logged and counted, when that is the policy")]
public class a_full_mailbox_discards(DiscardingMailboxSpecHost app)
    : ActorSpec(app), IClassFixture<DiscardingMailboxSpecHost>, IAsyncDisposable
{
    private readonly Guid thePump = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatSpec]
    public async Task a_reading_that_does_not_fit_is_discarded()
    {
        await GivenPump(thePump);
        await GivenPumpBusy(thePump, 20.0);
        await GivenPumpReadingsWaiting("20.5, 21, 21.5", thePump);

        await WhenPumpReadingArrives(22.0, thePump);
        await WhenPumpLetThrough(thePump);

        await ThenPumpReadings(thePump, "20, 20.5, 21, 21.5");
        await ThenNoPumpReadingDeadLettered();
    }
}

[BobcatFeature("Mailbox limits: park the actor when its mailbox is full")]
[BobcatRule("A full mailbox parks its actor, when that is the policy")]
public class a_full_mailbox_parks(ParkingMailboxSpecHost app)
    : ActorSpec(app), IClassFixture<ParkingMailboxSpecHost>, IAsyncDisposable
{
    private readonly Guid thePump = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatSpec]
    public async Task a_reading_that_does_not_fit_parks_the_pump_and_is_held()
    {
        await GivenPump(thePump);
        await GivenPumpBusy(thePump, 20.0);
        await GivenPumpReadingsWaiting("20.5, 21, 21.5", thePump);

        await WhenPumpReadingArrives(22.0, thePump);
        await WhenPumpLetThrough(thePump);

        await ThenPumpParked(thePump, "its mailbox was full");
        await ThenPumpQueue(4, thePump);
        await ThenPumpReadings(thePump, "20");
    }

    [BobcatSpec]
    public async Task a_parked_pump_handles_what_it_held_in_order_once_resumed()
    {
        await GivenPump(thePump);
        await GivenPumpBusy(thePump, 20.0);
        await GivenPumpReadingsWaiting("20.5, 21, 21.5", thePump);
        await WhenPumpReadingArrives(22.0, thePump);
        await WhenPumpLetThrough(thePump);

        await WhenResumed(typeof(Pump), thePump);

        await ThenPumpReadings(thePump, "20, 20.5, 21, 21.5, 22");
        await ThenRegisteredAs(typeof(Pump), thePump, ActorStatus.Active);
    }
}

/// <summary>
///     Pumps whose mailboxes hold at most 3 messages and dead-letter what arrives beyond that, in an application of its
///     own so that nothing but these specifications is in its dead letter queue. The control lane is off, as it is by
///     default
/// </summary>
public class ControlsAtAFullMailboxSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_mailbox_controls";

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors) =>
        actors.ForActor<Pump>(x => x.MailboxLimit(3, ActorMailboxOverflow.DeadLetter));
}

// Decided 12/29. Before it, a control got past a full mailbox only with the control lane on
[BobcatFeature("Mailbox limits: Wolverine's own controls")]
[BobcatRule("Wolverine's own controls always get past a full mailbox, with the control lane on or off: they are never turned away, and they take no room from the actor's messages")]
public class controls_get_past_a_full_mailbox(ControlsAtAFullMailboxSpecHost app)
    : ActorSpec(app), IClassFixture<ControlsAtAFullMailboxSpecHost>, IAsyncLifetime
{
    private readonly Guid thePump = Guid.NewGuid();

    // Each specification reads the application's dead letter queue, so each one starts with it empty
    public async ValueTask InitializeAsync() => await App.Host.ResetResourceState();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatSpec]
    public async Task a_stop_is_taken_in_at_a_full_mailbox_and_handled_in_its_turn()
    {
        await GivenPump(thePump);
        await GivenPumpBusy(thePump, 20.0);
        await GivenPumpReadingsWaiting("20.5, 21, 21.5", thePump);

        await WhenPumpStopAsked(thePump);

        await ThenPumpQueue(4, thePump);
        await ThenNoControlDeadLettered();

        await WhenPumpLetThrough(thePump);

        await ThenPumpCompleted(thePump);
        await ThenNoPumpReadingDeadLettered();
    }

    [BobcatSpec]
    public async Task a_passivation_is_taken_in_at_a_full_mailbox_and_handled_in_its_turn()
    {
        await GivenPump(thePump);
        await GivenPumpBusy(thePump, 20.0);
        await GivenPumpReadingsWaiting("20.5, 21, 21.5", thePump);

        await WhenPumpPassivationAsked(thePump);

        await ThenPumpQueue(4, thePump);
        await ThenNoControlDeadLettered();

        await WhenPumpLetThrough(thePump);

        await ThenPumpReadings(thePump, "20, 20.5, 21, 21.5");
        await ThenNoLongerInMemory(typeof(Pump), thePump);
        await ThenRegisteredAs(typeof(Pump), thePump, ActorStatus.Passivated);
    }

    [BobcatSpec]
    public async Task a_reminder_control_is_taken_in_at_a_full_mailbox_and_handled_in_its_turn()
    {
        await GivenPump(thePump);
        await GivenPumpBusy(thePump, 20.0);
        await GivenPumpReadingsWaiting("20.5, 21, 21.5", thePump);

        await WhenPumpReminderCancelAsked("self-test", thePump);

        await ThenPumpQueue(4, thePump);
        await ThenNoControlDeadLettered();

        await WhenPumpLetThrough(thePump);

        await ThenPumpReadings(thePump, "20, 20.5, 21, 21.5");
        await ThenPumpReminderGone(thePump, "self-test");
    }

    [BobcatSpec]
    public async Task a_control_that_waits_in_the_mailbox_takes_no_room_from_the_messages()
    {
        await GivenPump(thePump);
        await GivenPumpBusy(thePump, 20.0);
        await GivenPumpReadingsWaiting("20.5, 21", thePump);
        await GivenPumpPassivationAsked(thePump);

        // Three things wait in a mailbox that holds three messages, and one of them is a control
        await WhenPumpReadingArrives(21.5, thePump);

        await ThenPumpQueue(4, thePump);
        await ThenNoPumpReadingDeadLettered();

        await WhenPumpLetThrough(thePump);

        await ThenPumpReadings(thePump, "20, 20.5, 21, 21.5");
    }

    [BobcatSpec]
    public async Task a_message_that_arrives_behind_the_control_is_still_turned_away()
    {
        DeadLettersFailTheAct = false;
        await GivenPump(thePump);
        await GivenPumpBusy(thePump, 20.0);
        await GivenPumpReadingsWaiting("20.5, 21, 21.5", thePump);
        await GivenPumpPassivationAsked(thePump);

        await WhenPumpReadingArrives(22.0, thePump);
        await WhenPumpLetThrough(thePump);

        await ThenDeadLetteredForAFullMailbox(22.0);
        await ThenPumpReadings(thePump, "20, 20.5, 21, 21.5");
    }
}

/// <summary>An application with the control lane turned on</summary>
public class ControlLaneSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_control_lane";

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors) => actors.ControlLane = true;
}

[BobcatFeature("The control lane")]
[Collection<HostOf<the_control_lane, ControlLaneSpecHost>>]
public abstract class the_control_lane(ControlLaneSpecHost app) : ActorSpec(app), IAsyncDisposable
{
    private readonly Guid thePump = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatRule("With the control lane, a paused actor can be stopped, and its reminders changed, without resuming it")]
    public class controlling_a_paused_actor(ControlLaneSpecHost app) : the_control_lane(app)
    {
        [BobcatSpec]
        public async Task a_paused_pump_can_be_stopped()
        {
            await GivenPump(thePump);
            await GivenPaused(typeof(Pump), thePump, "The pump is being serviced");
            await GivenPumpReadingsWaiting("20.5, 21", thePump);

            await WhenPumpStoppedWithoutResume(thePump);

            await ThenPumpCompleted(thePump);
        }

        [BobcatSpec]
        public async Task a_paused_pumps_reminder_can_be_cancelled()
        {
            await GivenPump(thePump);
            await GivenPaused(typeof(Pump), thePump, "The pump is being serviced");
            await GivenPumpReadingsWaiting("20.5", thePump);

            await WhenPumpReminderCancelledWithoutResume(thePump, "self-test");

            await SpecAssert.EventuallyAsync("self-test reminder",
                async () => (await theRegistry.RemindersAsync(UriOf(typeof(Pump), thePump))).Any(x => x.Name == "self-test"),
                false, timeout: Timeout);
            await ThenHolding(typeof(Pump), thePump, 1);
        }
    }

    [BobcatRule("Passivating a paused actor still waits for it to be resumed")]
    public class passivating_a_paused_actor(ControlLaneSpecHost app) : the_control_lane(app)
    {
        [BobcatSpec]
        public async Task passivating_a_paused_pump_waits_for_the_resume()
        {
            await GivenPump(thePump);
            await GivenPaused(typeof(Pump), thePump, "The pump is being serviced");

            await WhenPumpPassivationAsked(thePump);
            await Task.Delay(500.Milliseconds());

            ThenInMemory(typeof(Pump), thePump);
        }
    }

    [BobcatRule("A control message waits for the message that is running, not for the backlog")]
    public class ahead_of_the_backlog(ControlLaneSpecHost app) : the_control_lane(app)
    {
        [BobcatSpec]
        public async Task a_stop_is_handled_ahead_of_a_hundred_waiting_messages()
        {
            await GivenPump(thePump);
            await GivenPumpBusy(thePump, 20.0);
            await GivenMorePumpReadingsWaiting(100, thePump);
            await GivenPumpStopAsked(thePump);

            await WhenPumpLetThroughWithoutWaiting(thePump);

            await ThenPumpCompleted(thePump);
            ThenPumpTook(thePump, 1);
        }
    }
}

/// <summary>
///     Pumps whose mailboxes hold at most 10 messages, on slots whose listener stops taking in messages at 100 waiting
/// </summary>
public class FloodedPumpSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_flooded";

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors) =>
        actors.ForActor<Pump>(x => x.MailboxLimit(10));

    protected override void Configure(WolverineOptions opts) =>
        opts.Policies.Add(new LambdaEndpointPolicy<Endpoint>((e, _) =>
        {
            if (e.Uri.Scheme != "local" && e.IsListener) e.BufferingLimits = new BufferingLimits(100, 50);
        }));
}

// Without a limit the same flood stops the whole slot: "One hot actor and its slot"
[BobcatFeature("Mailbox limits: a flooded actor and its slot")]
[BobcatRule("A flooded actor with a mailbox limit does not stop the other actors in its slot")]
public class a_flooded_actor_with_a_mailbox_limit : ActorSpec, IClassFixture<FloodedPumpSpecHost>, IAsyncDisposable
{
    private readonly Guid pumpA = Guid.NewGuid();
    private readonly Guid pumpB;

    public a_flooded_actor_with_a_mailbox_limit(FloodedPumpSpecHost app) : base(app)
    {
        pumpB = IdInTheSameSlotAs(typeof(Pump), pumpA);
    }

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatSpec]
    public async Task a_flooded_actor_with_a_limit_does_not_pause_its_slots_listener()
    {
        await GivenPump(pumpA);
        await GivenPump(pumpB);
        await GivenPumpBusy(pumpA, 1.0);
        await GivenPumpFloodedInWaves(300, 50, pumpA);

        await WhenReceived(new PumpReading(pumpB, 20.5));

        await ThenPumpReadings(pumpB, "20.5");
        await ThenPumpQueue(10, pumpA);
        ThenPumpsListenerNeverPaused(pumpA);
    }
}
