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
// - "an ask from another node is answered by the owner" is in TwoNodes/actors_on_two_nodes.cs
// - the cycle across two nodes and "an ask against a stale copy is run once more" stay Pending below
// - "an inline invoke still runs outside the mailbox" is invoking_an_actors_message.cs, unchanged
[BobcatFeature("Asking an actor through its mailbox")]
[Collection<HostOf<ask_through_the_mailbox, AskSpecHost>>]
public abstract class ask_through_the_mailbox(AskSpecHost app) : ActorSpec(app), IAsyncDisposable
{
    private const string ACircleIsRefused =
        "An ask that would close a circle of waiting actors is refused before it is sent";

    private const string AFailedAskIsTheCallers =
        "A failed ask is the caller's to handle: it is not retried, and never dead-lettered";

    private readonly Guid theThermostat = Guid.NewGuid();
    private readonly Guid relayA = Guid.NewGuid();
    private readonly Guid relayB = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatRule("An ask waits its turn in the actor's mailbox and is answered from the actor's state")]
    public class an_ask_waits_its_turn(AskSpecHost app) : ask_through_the_mailbox(app)
    {
        [BobcatSpec]
        public async Task an_ask_is_answered_after_the_messages_ahead_of_it()
        {
            await GivenThermostat(theThermostat, "20.5");
            await GivenThermostatBusy(theThermostat, 21.0);
            await GivenReadingWaiting(21.5, theThermostat);

            await WhenAskedBehindTheMailbox(new WhatAreYourReadings(theThermostat), theThermostat);

            ThenAnsweredWithReadings("20.5, 21, 21.5");
        }

        [BobcatSpec]
        public async Task an_ask_that_changes_the_actor_is_saved_and_kept_in_memory()
        {
            await GivenThermostat(theThermostat, "20.5");

            await WhenAsked(new TakeTemperature(theThermostat, 21.0));

            ThenAnsweredWithReadings("20.5, 21");
            await ThenThermostatReadings(theThermostat, "20.5, 21");
            ThenInMemory(typeof(Thermostat), theThermostat);
        }
    }

    [BobcatRule("A handler's failure comes back to the caller as a failure, not as a timeout")]
    public class a_handlers_failure(AskSpecHost app) : ask_through_the_mailbox(app)
    {
        [BobcatSpec]
        public async Task a_handler_that_throws_is_reported_to_the_caller()
        {
            await GivenThermostat(theThermostat, "20.5");

            await WhenAskedWithTimeout(new TakeTemperature(theThermostat, -1.0), "5 seconds");

            ThenTheAskFailed("A thermostat cannot read -1");
            ThenToldWithin("4 seconds");
        }
    }

    [BobcatRule(AFailedAskIsTheCallers)]
    public class a_failed_ask(AskSpecHost app) : ask_through_the_mailbox(app)
    {
        [BobcatSpec]
        public async Task a_failed_ask_is_not_retried_and_never_dead_lettered()
        {
            // This application retries an InvalidOperationException three times, then dead-letters it
            await GivenThermostat(theThermostat, "20.5");

            await WhenAsked(new TakeTemperature(theThermostat, -1.0));

            ThenTheAskFailed("A thermostat cannot read -1");
            ThenTakeTemperatureRan(theThermostat, 1);
            await ThenNoTakeTemperatureDeadLettered();
        }
    }

    [BobcatRule("There is no ask without a timeout")]
    public class the_default_timeout(AskSpecHost app) : ask_through_the_mailbox(app)
    {
        [BobcatSpec]
        public async Task an_ask_with_no_timeout_of_its_own_gives_up_after_5_seconds()
        {
            await GivenThermostat(theThermostat, "20.5");
            await GivenThermostatBusy(theThermostat, 21.0);

            await WhenAsked(new WhatAreYourReadings(theThermostat));

            ThenTheAskTimedOut("5 seconds");
        }
    }

    [BobcatRule("An ask that has expired before its turn comes is thrown away, not run")]
    public class an_expired_ask(AskSpecHost app) : ask_through_the_mailbox(app)
    {
        [BobcatSpec]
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
    }

    [BobcatRule("An ask that is running is told to stop at the caller's deadline")]
    public class the_callers_deadline(AskSpecHost app) : ask_through_the_mailbox(app)
    {
        [BobcatSpec]
        public async Task a_running_ask_is_told_to_stop_when_the_callers_time_is_up()
        {
            await GivenThermostat(theThermostat, "20.5");

            await WhenAskedWithTimeout(new ThinkHardAboutIt(theThermostat), "1 second");

            ThenTheAskTimedOut("1 second");
            await ThenToldToStop(theThermostat);
        }
    }

    [BobcatRule("An ask to a paused actor is refused at once, and does not run after the actor is resumed")]
    public class asking_a_paused_actor(AskSpecHost app) : ask_through_the_mailbox(app)
    {
        [BobcatSpec]
        public async Task an_ask_to_a_paused_actor_is_refused_without_waiting()
        {
            await GivenThermostat(theThermostat, "20.5");
            await GivenPaused(typeof(Thermostat), theThermostat, "The sensor is being recalibrated");

            await WhenAskedWithTimeout(new TakeTemperature(theThermostat, 21.0), "5 seconds");

            ThenTheAskWasRefused(ActorAskRefusal.Paused);
            ThenToldWithin("4 seconds");
        }

        [BobcatSpec]
        public async Task a_refused_ask_does_not_run_after_the_resume()
        {
            await GivenThermostat(theThermostat, "20.5");
            await GivenPaused(typeof(Thermostat), theThermostat, "The sensor is being recalibrated");
            await WhenAskedWithTimeout(new TakeTemperature(theThermostat, 21.0), "5 seconds");

            await WhenResumed(typeof(Thermostat), theThermostat);

            await ThenThermostatReadings(theThermostat, "20.5");
            ThenTakeTemperatureRan(theThermostat, 0);
        }
    }

    [BobcatRule("A message no actor handles cannot be asked")]
    public class a_message_no_actor_handles(AskSpecHost app) : ask_through_the_mailbox(app)
    {
        [BobcatSpec]
        public async Task asking_with_a_message_no_actor_handles_is_refused()
        {
            await WhenAsked(new InstallThermostatOfAnotherKind(theThermostat));

            ThenTheAskWasRefused(ActorAskRefusal.UnknownActorType);
        }
    }

    [BobcatRule("An actor may ask another actor from inside its own handler")]
    public class asking_from_a_handler(AskSpecHost app) : ask_through_the_mailbox(app)
    {
        [BobcatSpec]
        public async Task an_actor_asks_another_actor_from_its_handler()
        {
            await WhenTheLineStarts(new PassAlong(relayA, [relayB]));

            await ThenRelayOutcomes(relayA, "answered");
            await ThenRelayOutcomes(relayB, "the end");
        }
    }

    [BobcatRule(ACircleIsRefused)]
    public class a_circle_of_waiting_actors(AskSpecHost app) : ask_through_the_mailbox(app)
    {
        [BobcatSpec]
        public async Task an_ask_back_to_an_actor_that_is_already_waiting_is_refused()
        {
            // A asks B, and B, to answer, asks A
            await WhenTheLineStarts(new PassAlong(relayA, [relayB, relayA]));

            await ThenRelayOutcomes(relayB, "refused: Cycle");
            await ThenRelayOutcomes(relayA, "answered");
        }

        [BobcatSpec]
        public async Task an_actor_asking_itself_is_refused()
        {
            await WhenTheLineStarts(new PassAlong(relayA, [relayA]));

            await ThenRelayOutcomes(relayA, "refused: Cycle");
        }
    }

    [BobcatRule("A chain of waiting actors longer than the maximum is refused before it is sent")]
    public class a_long_chain_of_waiting_actors(AskSpecHost app) : ask_through_the_mailbox(app)
    {
        [BobcatSpec]
        public async Task a_chain_of_waiting_actors_longer_than_eight_is_refused()
        {
            // Nine relays in a line: the eighth asking the ninth would make nine actors wait on one another
            var line = Enumerable.Range(0, 9).Select(_ => Guid.NewGuid()).ToArray();

            await WhenTheLineStarts(new PassAlong(line[0], line[1..]));

            await ThenRelayOutcomes(line[7], "refused: ChainTooLong");
            await ThenRelayOutcomes(line[6], "answered");
            await ThenRelayOutcomes(line[0], "answered");
        }
    }

    [BobcatRule("An actor waiting on an ask does not hold one of its slot's places")]
    public class the_slots_places(AskSpecHost app) : ask_through_the_mailbox(app)
    {
        [BobcatSpec]
        public async Task four_actors_asking_their_neighbours_all_complete_in_a_slot_that_runs_two_at_a_time()
        {
            // This application's slots run at most 2 actors at the same time, and all eight relays are in one slot
            var relays = relaysInOneSlot(8);

            // Each of the first four asks one of the last four, all at once
            for (var i = 0; i < 4; i++) await WhenSentWithoutWaiting(new PassAlong(relays[i], [relays[i + 4]]));

            for (var i = 0; i < 4; i++) await ThenRelayOutcomes(relays[i], "answered");
        }
    }

    [BobcatRule(ACircleIsRefused)]
    public class a_circle_across_nodes(AskSpecHost app) : ask_through_the_mailbox(app)
    {
        // Not built yet
        [BobcatSpec(Pending = true)]
        public void a_cycle_is_caught_when_the_actors_are_on_different_nodes()
        {
            // Given two nodes that share the slots between them
            // And a relay on the first node that asks a relay on the second node, which asks the first one back
            // When the first relay's message is handled
            // Then the second relay's ask is refused at once as a cycle, on the second node
        }
    }

    [BobcatRule(AFailedAskIsTheCallers)]
    public class a_failed_ask_planned(AskSpecHost app) : ask_through_the_mailbox(app)
    {
        [BobcatSpec(Pending = true)]
        public void an_ask_against_a_stale_copy_is_run_once_more_against_a_fresh_load()
        {
            // Given a thermostat held in memory with the reading 20.5
            // And something outside its mailbox has since saved the reading 21.0 to it
            // When a caller asks the thermostat for its readings
            // Then the ask is run once more against the thermostat loaded from storage, and answered with 20.5 and 21
        }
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
