using Bobcat;
using Bobcat.Xunit;
using JasperFx.Core;
using Wolverine;
using Wolverine.Actors;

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
// - the two-node, flooding and metric specifications stay Pending below
[BobcatFeature("Mailbox limits")]
public class mailbox_limits(ActorSpecHost app) : ActorSpec(app), IClassFixture<ActorSpecHost>, IAsyncDisposable
{
    private readonly Guid thePump = Guid.NewGuid();
    private readonly Guid pumpA = Guid.NewGuid();
    private readonly Guid pumpB = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatSpec(Rule = "A mailbox has no limit unless one is set")]
    public async Task a_mailbox_with_no_limit_takes_every_message()
    {
        await GivenPump(thePump);
        await GivenPumpBusy(thePump, 1.0);

        await GivenPumpReadingsWaiting("2, 3, 4, 5, 6, 7, 8, 9, 10, 11", thePump);

        await ThenPumpQueue(10, thePump);
        await ThenNoPumpReadingDeadLettered();
    }

    [BobcatSpec(Rule = "The depth of one actor's mailbox can be seen")]
    public async Task the_registry_says_how_many_messages_wait_in_an_actors_mailbox()
    {
        await GivenPump(thePump);
        await GivenPumpBusy(thePump, 1.0);
        await GivenPumpReadingsWaiting("2, 3, 4, 5, 6, 7, 8", thePump);

        await WhenPumpLookedUp(thePump);

        ThenSnapshotDepth(7);
    }

    [BobcatSpec(Rule = "The depth of one actor's mailbox can be seen")]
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

    [BobcatSpec(Pending = true, Rule = "The depth of one actor's mailbox can be seen")]
    public void the_deepest_mailboxes_across_two_nodes()
    {
        // Given two nodes that share the slots between them
        // And pump A on the first node has 900 messages waiting, pump B on the second node has 400
        // When the 2 deepest mailboxes are asked for on the first node
        // Then the answer is pump A with 900 and pump B with 400, in that order
    }

    [BobcatSpec(Pending = true, Rule = "A flooded actor with a mailbox limit does not stop the other actors in its slot")]
    public void a_flooded_actor_with_a_limit_does_not_pause_its_slots_listener()
    {
        // Given pumps whose mailboxes hold at most 500 messages, in a slot whose listener is paused at 1,000 in flight
        // And pump A is slow, and is sent 5,000 readings
        // When pump B, in the same slot, receives a reading
        // Then pump B handles it as promptly as it does when the slot is quiet, and the listener was never paused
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
public class a_full_mailbox_dead_letters(DeadLetteringMailboxSpecHost app)
    : ActorSpec(app), IClassFixture<DeadLetteringMailboxSpecHost>, IAsyncDisposable
{
    private readonly Guid thePump = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatSpec(Rule = "A message that arrives at a full mailbox is dead-lettered with the reason, when that is the policy")]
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
public class a_full_mailbox_discards(DiscardingMailboxSpecHost app)
    : ActorSpec(app), IClassFixture<DiscardingMailboxSpecHost>, IAsyncDisposable
{
    private readonly Guid thePump = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatSpec(Rule = "A message that arrives at a full mailbox is dropped, logged and counted, when that is the policy")]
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
public class a_full_mailbox_parks(ParkingMailboxSpecHost app)
    : ActorSpec(app), IClassFixture<ParkingMailboxSpecHost>, IAsyncDisposable
{
    private readonly Guid thePump = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatSpec(Rule = "A full mailbox parks its actor, when that is the policy")]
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

    [BobcatSpec(Rule = "A full mailbox parks its actor, when that is the policy")]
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

/// <summary>An application with the control lane turned on</summary>
public class ControlLaneSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_control_lane";

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors) => actors.ControlLane = true;
}

[BobcatFeature("The control lane")]
public class the_control_lane(ControlLaneSpecHost app) : ActorSpec(app), IClassFixture<ControlLaneSpecHost>, IAsyncDisposable
{
    private readonly Guid thePump = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatSpec(Rule = "With the control lane, a paused actor can be stopped, and its reminders changed, without resuming it")]
    public async Task a_paused_pump_can_be_stopped()
    {
        await GivenPump(thePump);
        await GivenPaused(typeof(Pump), thePump, "The pump is being serviced");
        await GivenPumpReadingsWaiting("20.5, 21", thePump);

        await WhenPumpStoppedWithoutResume(thePump);

        await ThenPumpCompleted(thePump);
    }

    [BobcatSpec(Rule = "With the control lane, a paused actor can be stopped, and its reminders changed, without resuming it")]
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

    [BobcatSpec(Rule = "Passivating a paused actor still waits for it to be resumed")]
    public async Task passivating_a_paused_pump_waits_for_the_resume()
    {
        await GivenPump(thePump);
        await GivenPaused(typeof(Pump), thePump, "The pump is being serviced");

        await WhenPumpPassivationAsked(thePump);
        await Task.Delay(500.Milliseconds());

        ThenInMemory(typeof(Pump), thePump);
    }

    [BobcatSpec(Pending = true, Rule = "A control message waits for the message that is running, not for the backlog")]
    public void a_stop_is_handled_ahead_of_a_thousand_waiting_messages()
    {
        // Given a pump in the middle of a reading, with 1,000 more readings waiting in its mailbox
        // When the pump is stopped through the registry
        // Then the pump finishes the reading it was handling, and the stop is handled next
    }
}
