using Bobcat;
using Bobcat.Xunit;
using JasperFx.Core;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

[BobcatFeature("Pausing and resuming an actor")]
[Collection<HostOf<pausing_an_actor, ActorSpecHost>>]
public abstract class pausing_an_actor(ActorSpecHost app) : ActorSpec(app)
{
    // The clock is process-wide, so each specification fixes its own start
    private const string TheIncident = "The billing API is down, INC-4211";

    private readonly Guid theDevice = Guid.NewGuid();
    private readonly Guid theLedger = Guid.NewGuid();
    private readonly Guid aDeviceNobodyRegistered = Guid.NewGuid();

    [BobcatRule("A paused actor's registry row has the Paused status and the reason it was paused for")]
    public class the_registry_row_of_a_paused_actor(ActorSpecHost app) : pausing_an_actor(app)
    {
        [BobcatSpec]
        public async Task a_paused_actor_is_registered_as_paused_with_the_reason()
        {
            await GivenReceived(new RegisterDevice(theDevice));

            await WhenPaused(typeof(Device), theDevice, TheIncident);

            await ThenPausedBecause(typeof(Device), theDevice, TheIncident);
        }
    }

    [BobcatRule("While an actor is paused, messages for it keep arriving and wait in its mailbox")]
    public class messages_of_a_paused_actor(ActorSpecHost app) : pausing_an_actor(app)
    {
        [BobcatSpec]
        public async Task a_paused_actor_holds_its_messages()
        {
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenPaused(typeof(Device), theDevice, TheIncident);

            await WhenReadingsSent(theDevice, "20.5, 21, 21.5");

            await ThenHolding(typeof(Device), theDevice, 3);
            await ThenDeviceHandledNoReadings(theDevice);

            // GH-7068. And they stay there: none is handled while the actor is paused
            await ThenNeverCaused<DeviceReading>(TimeSpan.FromSeconds(1));
        }
    }

    [BobcatRule("A resumed actor handles the messages it held, in the order they came")]
    public class after_the_resume(ActorSpecHost app) : pausing_an_actor(app)
    {
        [BobcatSpec]
        public async Task a_resumed_actor_handles_what_it_held_in_order()
        {
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenPaused(typeof(Device), theDevice, TheIncident);
            await GivenReadingsWaiting(theDevice, "20.5, 21, 21.5");

            await WhenResumed(typeof(Device), theDevice);

            await ThenDeviceHandledReadings(theDevice, "20.5, 21, 21.5");
            await ThenHolding(typeof(Device), theDevice, 0);
            await ThenRegisteredAs(typeof(Device), theDevice, ActorStatus.Active);
        }
    }

    [BobcatRule("While an actor is paused, reminders that come due wait")]
    public class reminders_of_a_paused_actor(ActorSpecHost app) : pausing_an_actor(app)
    {
        [BobcatSpec]
        public async Task a_paused_actors_reminders_wait()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenPaused(typeof(Device), theDevice, TheIncident);

            // Its health check comes due five times
            await WhenElapsed("5 minutes");

            await ThenHealthChecks(theDevice, 0);
        }
    }

    [BobcatRule("A reminder that came due while its actor was paused fires once when the actor is resumed, not once for every occurrence it missed")]
    public class reminders_after_the_resume(ActorSpecHost app) : pausing_an_actor(app)
    {
        [BobcatSpec]
        public async Task a_reminder_that_came_due_while_paused_fires_once_on_resume()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenPaused(typeof(Device), theDevice, TheIncident);

            // Its health check comes due five times
            await GivenElapsed("5 minutes");
            await WhenResumed(typeof(Device), theDevice);

            await WhenSlotsLookForDueReminders();

            await ThenHealthChecks(theDevice, 1);
            await ThenReminderNextDueIn(typeof(Device), theDevice, "health-check", "1 minute");
        }
    }

    [BobcatRule("ResumeAsync() answers Refused for an actor that isn't paused")]
    public class resuming_an_actor_that_is_not_paused(ActorSpecHost app) : pausing_an_actor(app)
    {
        [BobcatSpec]
        public async Task resuming_an_actor_that_is_not_paused_is_refused()
        {
            await GivenReceived(new RegisterDevice(theDevice));

            await WhenResumeAsked(typeof(Device), theDevice);

            ThenRegistryAnswers(ActorControlOutcome.Refused);
        }
    }

    [BobcatRule("An actor type can opt out with Pausable = false, and PauseAsync() answers Refused for its actors")]
    public class a_type_that_opts_out(ActorSpecHost app) : pausing_an_actor(app)
    {
        [BobcatSpec]
        public async Task an_actor_whose_type_opts_out_cannot_be_paused()
        {
            await GivenReceived(new OpenLedger(theLedger));

            await WhenPauseAsked(typeof(Ledger), theLedger, TheIncident);

            ThenRegistryAnswers(ActorControlOutcome.Refused);
            await ThenRegisteredAs(typeof(Ledger), theLedger, ActorStatus.Active);
        }
    }

    [BobcatRule("PauseAsync() answers NotFound for an actor that isn't registered")]
    public class pausing_an_actor_that_is_not_there(ActorSpecHost app) : pausing_an_actor(app)
    {
        [BobcatSpec]
        public async Task pausing_an_actor_that_is_not_there_answers_not_found()
        {
            await WhenPauseAsked(typeof(Device), aDeviceNobodyRegistered, TheIncident);

            ThenRegistryAnswers(ActorControlOutcome.NotFound);
        }
    }

    [BobcatRule("The pause is recorded on the actor's registry row, so the slot's next owner holds the actor too")]
    public class the_slots_next_owner(ActorSpecHost app) : pausing_an_actor(app)
    {
        [BobcatSpec]
        public async Task the_pause_is_held_when_the_slot_stops_and_starts_again()
        {
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenPaused(typeof(Device), theDevice, TheIncident);
            await GivenSlotStopped(typeof(Device), theDevice);
            await GivenSlotStartedAgain(typeof(Device), theDevice);

            await WhenReadingsSent(theDevice, "20.5");

            await ThenHolding(typeof(Device), theDevice, 1);
            await ThenDeviceHandledNoReadings(theDevice);
            await ThenPausedBecause(typeof(Device), theDevice, TheIncident);
        }
    }

    [BobcatRule("When the slot moves, the messages a paused actor was holding go back to the inbox, and the actor handles them once it's resumed")]
    public class held_messages_when_the_slot_moves(ActorSpecHost app) : pausing_an_actor(app)
    {
        [BobcatSpec]
        public async Task a_message_held_when_the_slot_stopped_is_handled_after_the_resume()
        {
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenPaused(typeof(Device), theDevice, TheIncident);
            await GivenReadingsWaiting(theDevice, "20.5");
            await GivenSlotStopped(typeof(Device), theDevice);
            await GivenSlotStartedAgain(typeof(Device), theDevice);

            await WhenResumed(typeof(Device), theDevice);

            await ThenDeviceHandledReadings(theDevice, "20.5");
        }
    }
}

/// <summary>An application whose devices are dropped from memory once they have sat idle for a moment</summary>
public class ImpatientActorSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_pausing";

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors)
    {
        // Passivation runs on the real clock
        actors.PassivationPollingTime = 100.Milliseconds();
        actors.ForActor<Device>(x => x.IdleTimeout = 200.Milliseconds());
    }
}

[BobcatFeature("A paused actor stays in memory")]
[BobcatRule("A paused actor isn't passivated, however long it sits idle")]
public class a_paused_actor_stays_in_memory(ImpatientActorSpecHost app)
    : ActorSpec(app), IClassFixture<ImpatientActorSpecHost>
{
    private readonly Guid theDevice = Guid.NewGuid();
    private readonly Guid theOtherDevice = Guid.NewGuid();

    [BobcatSpec]
    public async Task a_paused_actor_is_not_dropped_from_memory_for_sitting_idle()
    {
        // Given devices are dropped from memory once they have sat idle for 200 milliseconds
        await GivenReceived(new RegisterDevice(theDevice));
        await GivenPaused(typeof(Device), theDevice, "The billing API is down, INC-4211");
        await GivenReceived(new RegisterDevice(theOtherDevice));

        // The device that was paused has sat idle for longer still
        await WhenIdleLongEnoughToBeDropped(typeof(Device), theOtherDevice);

        ThenInMemory(typeof(Device), theDevice);
        await ThenRegisteredAs(typeof(Device), theDevice, ActorStatus.Paused);
        await ThenRegisteredAs(typeof(Device), theOtherDevice, ActorStatus.Passivated);
    }
}
