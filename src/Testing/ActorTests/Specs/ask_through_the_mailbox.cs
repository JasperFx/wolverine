using Bobcat;
using Bobcat.Xunit;
using JasperFx.Core;
using Wolverine;
using Wolverine.Actors;
using Wolverine.ErrorHandling;

namespace ActorTests.Specs;

// GH-6939. Asking an actor through its mailbox (decisions 2.1-2.5, 12/27): AskActorAsync<T>() is an IMessageBus /
// IMessageContext extension (name not final); a refused, failed or timed out ask is a typed exception derived from what
// a remote invoke throws; an ask to a paused actor is refused at once and not kept; an actor may ask from inside its own
// handler, with the whole breaker (the call chain refuses a cycle and a chain that is too long before anything is sent,
// and a waiting handler gives its slot's permit back); there is always a timeout. The generated HTTP and gRPC surface
// came later, in #7047: asking_an_actor_over_http.cs, and ActorTests/Grpc for gRPC.
//
// From the Pending specifications (Planned/ask_through_the_mailbox_6939.cs, now gone):
// - "an ask to a paused actor waits out its timeout" was decided against (2.3)
// - "IF DECIDED" was decided yes (2.4)
// - the two-node specifications and "an ask against a stale copy is run once more" stay Pending below
// - "an inline invoke still runs outside the mailbox" is invoking_an_actors_message.cs, unchanged
[BobcatFeature("Asking an actor through its mailbox")]
public class ask_through_the_mailbox(AskSpecHost app) : ActorSpec(app), IClassFixture<AskSpecHost>, IAsyncDisposable
{
    private readonly Guid theThermostat = Guid.NewGuid();
    private readonly Guid relayA = Guid.NewGuid();
    private readonly Guid relayB = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatSpec(Rule = "An ask waits its turn in the actor's mailbox and is answered from the actor's state")]
    public async Task an_ask_is_answered_after_the_messages_ahead_of_it()
    {
        await GivenThermostat(theThermostat, "20.5");
        await GivenThermostatBusy(theThermostat, 21.0);
        await GivenReadingWaiting(21.5, theThermostat);

        await WhenAskedBehindTheMailbox(new WhatAreYourReadings(theThermostat), theThermostat);

        ThenAnsweredWithReadings("20.5, 21, 21.5");
    }

    [BobcatSpec(Rule = "An ask waits its turn in the actor's mailbox and is answered from the actor's state")]
    public async Task an_ask_that_changes_the_actor_is_saved_and_kept_in_memory()
    {
        await GivenThermostat(theThermostat, "20.5");

        await WhenAsked(new TakeTemperature(theThermostat, 21.0));

        ThenAnsweredWithReadings("20.5, 21");
        await ThenThermostatReadings(theThermostat, "20.5, 21");
        ThenInMemory(typeof(Thermostat), theThermostat);
    }

    [BobcatSpec(Rule = "A handler's failure comes back to the caller as a failure, not as a timeout")]
    public async Task a_handler_that_throws_is_reported_to_the_caller()
    {
        await GivenThermostat(theThermostat, "20.5");

        await WhenAskedWithTimeout(new TakeTemperature(theThermostat, -1.0), "5 seconds");

        ThenTheAskFailed("A thermostat cannot read -1");
        ThenToldWithin("4 seconds");
    }

    [BobcatSpec(Rule = "A failed ask is the caller's to handle: it is not retried, and never dead-lettered")]
    public async Task a_failed_ask_is_not_retried_and_never_dead_lettered()
    {
        // This application retries an InvalidOperationException three times, then dead-letters it
        await GivenThermostat(theThermostat, "20.5");

        await WhenAsked(new TakeTemperature(theThermostat, -1.0));

        ThenTheAskFailed("A thermostat cannot read -1");
        ThenTakeTemperatureRan(theThermostat, 1);
        await ThenNoTakeTemperatureDeadLettered();
    }

    [BobcatSpec(Rule = "There is no ask without a timeout")]
    public async Task an_ask_with_no_timeout_of_its_own_gives_up_after_5_seconds()
    {
        await GivenThermostat(theThermostat, "20.5");
        await GivenThermostatBusy(theThermostat, 21.0);

        await WhenAsked(new WhatAreYourReadings(theThermostat));

        ThenTheAskTimedOut("5 seconds");
    }

    [BobcatSpec(Rule = "An ask that has expired before its turn comes is thrown away, not run")]
    public async Task an_expired_ask_is_not_run()
    {
        await GivenThermostat(theThermostat, "20.5");
        await GivenThermostatBusy(theThermostat, 21.0);
        await WhenAskedWithTimeout(new TakeTemperature(theThermostat, 22.0), "1 second");
        ThenTheAskTimedOut("1 second");

        await WhenCallersTimePassed("1 second");
        await WhenThermostatLetThrough(theThermostat);

        await ThenThermostatReadings(theThermostat, "20.5, 21");
        ThenTakeTemperatureRan(theThermostat, 0);
    }

    [BobcatSpec(Rule = "An ask that is running is told to stop at the caller's deadline")]
    public async Task a_running_ask_is_told_to_stop_when_the_callers_time_is_up()
    {
        await GivenThermostat(theThermostat, "20.5");

        await WhenAskedWithTimeout(new ThinkHardAboutIt(theThermostat), "1 second");

        ThenTheAskTimedOut("1 second");
        await ThenToldToStop(theThermostat);
    }

    [BobcatSpec(Rule = "An ask to a paused actor is refused at once, and does not run after the actor is resumed")]
    public async Task an_ask_to_a_paused_actor_is_refused_without_waiting()
    {
        await GivenThermostat(theThermostat, "20.5");
        await GivenPaused(typeof(Thermostat), theThermostat, "The sensor is being recalibrated");

        await WhenAskedWithTimeout(new TakeTemperature(theThermostat, 21.0), "5 seconds");

        ThenTheAskWasRefused(ActorAskRefusal.Paused);
        ThenToldWithin("4 seconds");
    }

    [BobcatSpec(Rule = "An ask to a paused actor is refused at once, and does not run after the actor is resumed")]
    public async Task a_refused_ask_does_not_run_after_the_resume()
    {
        await GivenThermostat(theThermostat, "20.5");
        await GivenPaused(typeof(Thermostat), theThermostat, "The sensor is being recalibrated");
        await WhenAskedWithTimeout(new TakeTemperature(theThermostat, 21.0), "5 seconds");

        await WhenResumed(typeof(Thermostat), theThermostat);

        await ThenThermostatReadings(theThermostat, "20.5");
        ThenTakeTemperatureRan(theThermostat, 0);
    }

    [BobcatSpec(Rule = "A message no actor handles cannot be asked")]
    public async Task asking_with_a_message_no_actor_handles_is_refused()
    {
        await WhenAsked(new InstallThermostatOfAnotherKind(theThermostat));

        ThenTheAskWasRefused(ActorAskRefusal.UnknownActorType);
    }

    [BobcatSpec(Rule = "An actor may ask another actor from inside its own handler")]
    public async Task an_actor_asks_another_actor_from_its_handler()
    {
        await WhenTheLineStarts(new PassAlong(relayA, [relayB]));

        await ThenRelayOutcomes(relayA, "answered");
        await ThenRelayOutcomes(relayB, "the end");
    }

    [BobcatSpec(Rule = "An ask that would close a circle of waiting actors is refused before it is sent")]
    public async Task an_ask_back_to_an_actor_that_is_already_waiting_is_refused()
    {
        // A asks B, and B, to answer, asks A
        await WhenTheLineStarts(new PassAlong(relayA, [relayB, relayA]));

        await ThenRelayOutcomes(relayB, "refused: Cycle");
        await ThenRelayOutcomes(relayA, "answered");
    }

    [BobcatSpec(Rule = "An ask that would close a circle of waiting actors is refused before it is sent")]
    public async Task an_actor_asking_itself_is_refused()
    {
        await WhenTheLineStarts(new PassAlong(relayA, [relayA]));

        await ThenRelayOutcomes(relayA, "refused: Cycle");
    }

    [BobcatSpec(Rule = "A chain of waiting actors longer than the maximum is refused before it is sent")]
    public async Task a_chain_of_waiting_actors_longer_than_eight_is_refused()
    {
        // Nine relays in a line: the eighth asking the ninth would make nine actors wait on one another
        var line = Enumerable.Range(0, 9).Select(_ => Guid.NewGuid()).ToArray();

        await WhenTheLineStarts(new PassAlong(line[0], line[1..]));

        await ThenRelayOutcomes(line[7], "refused: ChainTooLong");
        await ThenRelayOutcomes(line[6], "answered");
        await ThenRelayOutcomes(line[0], "answered");
    }

    [BobcatSpec(Rule = "An actor waiting on an ask does not hold one of its slot's places")]
    public async Task four_actors_asking_their_neighbours_all_complete_in_a_slot_that_runs_two_at_a_time()
    {
        // This application's slots run at most 2 actors at the same time, and all eight relays are in one slot
        var relays = relaysInOneSlot(8);

        // Each of the first four asks one of the last four, all at once
        for (var i = 0; i < 4; i++) await WhenSentWithoutWaiting(new PassAlong(relays[i], [relays[i + 4]]));

        for (var i = 0; i < 4; i++) await ThenRelayOutcomes(relays[i], "answered");
    }

    // Not built yet
    [BobcatSpec(Pending = true, Rule = "An ask reaches the actor on whichever node owns its slot, and the answer comes back to the caller")]
    public void an_ask_from_another_node_is_answered_by_the_owner()
    {
        // Given two nodes that share the slots between them
        // And a thermostat with the reading 20.5 whose slot the second node owns
        // When a caller on the first node asks the thermostat for its readings
        // Then the caller on the first node is answered with the reading 20.5
    }

    [BobcatSpec(Pending = true, Rule = "An ask that would close a circle of waiting actors is refused before it is sent")]
    public void a_cycle_is_caught_when_the_actors_are_on_different_nodes()
    {
        // Given two nodes that share the slots between them
        // And a relay on the first node that asks a relay on the second node, which asks the first one back
        // When the first relay's message is handled
        // Then the second relay's ask is refused at once as a cycle, on the second node
    }

    [BobcatSpec(Pending = true, Rule = "A failed ask is the caller's to handle: it is not retried, and never dead-lettered")]
    public void an_ask_against_a_stale_copy_is_run_once_more_against_a_fresh_load()
    {
        // Given a thermostat held in memory with the reading 20.5
        // And something outside its mailbox has since saved the reading 21.0 to it
        // When a caller asks the thermostat for its readings
        // Then the ask is run once more against the thermostat loaded from storage, and answered with 20.5 and 21
    }
}

/// <summary>A message no actor handles</summary>
public record InstallThermostatOfAnotherKind(Guid ThermostatId);

/// <summary>
///     The application the ask specifications run against: slots that run at most two actors at the same time, and an
///     error policy that retries an InvalidOperationException three times and then dead-letters it
/// </summary>
public class AskSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_asks";

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors)
    {
        actors.MaxConcurrentActorsPerSlot = 2;
    }

    protected override void Configure(WolverineOptions opts)
    {
        opts.Policies.OnException<InvalidOperationException>().RetryTimes(3);
    }
}
