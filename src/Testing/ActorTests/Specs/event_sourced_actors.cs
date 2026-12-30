using ActorTests.Specs.EventSourced;
using Bobcat;
using Bobcat.Xunit;
using JasperFx.Core;
using Wolverine.Actors;
using Wolverine.Bobcat;
using Wolverine;
using Microsoft.Extensions.DependencyInjection;

namespace ActorTests.Specs;

[BobcatFeature("Event-sourced actors")]
[Collection<HostOf<event_sourced_actors, FlightSpecHost>>]
public abstract class event_sourced_actors(FlightSpecHost app) : FlightSpec(app)
{
    private readonly Guid theFlight = Guid.NewGuid();

    [BobcatRule("An event-sourced actor's state is its own event stream: the message that starts it starts the stream")]
    public class starting_a_stream(FlightSpecHost app) : event_sourced_actors(app)
    {
        [BobcatSpec]
        public async Task the_message_that_starts_the_actor_starts_its_stream()
        {
            await WhenReceived(new ScheduleFlight(theFlight, "Oslo"));

            ThenEvents(new FlightScheduled(theFlight, "Oslo"));
            await ThenIdentityIs(typeof(Flight), "flight", theFlight);
            await ThenRegisteredAs(typeof(Flight), theFlight, ActorStatus.Active);
        }
    }

    [BobcatRule("Each message for an event-sourced actor appends the events its handler returns, and the state is built from them")]
    public class appending_events(FlightSpecHost app) : event_sourced_actors(app)
    {
        [BobcatSpec]
        public async Task a_message_appends_the_events_its_handler_returns()
        {
            await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));
            await GivenReceived(new BoardPassenger(theFlight, "Ann"));

            await WhenReceived(new BoardPassenger(theFlight, "Cy"));

            ThenEvents(new PassengerBoarded(2, "Cy"));
            await ThenFlightIs(theFlight, "Oslo", "Ann, Cy");
        }
    }

    [BobcatRule("An event-sourced actor's own Validate method checks a message against the actor's state before its handler runs")]
    public class validating_a_message(FlightSpecHost app) : event_sourced_actors(app)
    {
        // GH-7022
        [BobcatSpec]
        public async Task validate_on_the_actor_stops_a_message_before_its_handler_runs()
        {
            await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));
            await GivenReceived(new BoardPassenger(theFlight, "Ann"));
            await GivenReceived(new CloseBoarding(theFlight));

            await WhenReceived(new BoardPassenger(theFlight, "Cy"));

            ThenNoEvents();
            await ThenFlightIs(theFlight, "Oslo", "Ann");
        }

        // GH-7022
        [BobcatSpec]
        public async Task validate_on_the_actor_lets_a_message_through_to_its_handler()
        {
            await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));

            await WhenReceived(new BoardPassenger(theFlight, "Ann"));

            ThenEvents(new PassengerBoarded(1, "Ann"));
            await ThenFlightIs(theFlight, "Oslo", "Ann");
        }
    }

    [BobcatRule("An event-sourced actor's own Validate method is not called for the message that starts the actor: there is no state to check yet")]
    public class validating_the_first_message(FlightSpecHost app) : event_sourced_actors(app)
    {
        // GH-7022
        [BobcatSpec]
        public async Task validate_on_the_actor_is_not_called_for_the_message_that_starts_it()
        {
            await WhenReceived(new ScheduleFlight(theFlight, "Oslo"));

            ThenEvents(new FlightScheduled(theFlight, "Oslo"));
            await ThenRegisteredAs(typeof(Flight), theFlight, ActorStatus.Active);
        }
    }

    [BobcatRule("An event-sourced actor stays in memory between messages")]
    public class staying_in_memory(FlightSpecHost app) : event_sourced_actors(app)
    {
        [BobcatSpec]
        public async Task the_actor_stays_in_memory_between_messages()
        {
            await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));

            await WhenReceived(new BoardPassenger(theFlight, "Ann"));

            ThenInMemory(typeof(Flight), theFlight);
            ThenEvents(new PassengerBoarded(1, "Ann"));
        }

        // GH-7072. On Marten the actor used to leave memory after an event it has no Apply method for
        [BobcatSpec]
        public async Task the_actor_stays_in_memory_after_an_event_it_has_no_apply_method_for()
        {
            await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));

            await WhenReceived(new DelayFlight(theFlight, 30));

            ThenEvents(new FlightDelayed(30));
            ThenInMemory(typeof(Flight), theFlight);
        }

        [BobcatSpec]
        public async Task the_next_message_after_an_event_with_no_apply_method_sees_the_right_state()
        {
            await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));
            await GivenReceived(new BoardPassenger(theFlight, "Ann"));
            await GivenReceived(new DelayFlight(theFlight, 30));

            await WhenReceived(new BoardPassenger(theFlight, "Cy"));

            ThenEvents(new PassengerBoarded(2, "Cy"));
            await ThenFlightIs(theFlight, "Oslo", "Ann, Cy");
            ThenInMemory(typeof(Flight), theFlight);
        }
    }

    [BobcatRule("An event-sourced actor that is not in memory is loaded from its event stream by its next message")]
    public class loading_from_the_stream(FlightSpecHost app) : event_sourced_actors(app)
    {
        [BobcatSpec]
        public async Task an_actor_that_is_not_in_memory_is_loaded_from_its_stream()
        {
            await GivenEvents<Flight>(theFlight,
                new FlightScheduled(theFlight, "Oslo"),
                new PassengerBoarded(1, "Ann"));

            await WhenReceived(new BoardPassenger(theFlight, "Cy"));

            ThenEvents(new PassengerBoarded(2, "Cy"));
            await ThenFlightIs(theFlight, "Oslo", "Ann, Cy");
            ThenInMemory(typeof(Flight), theFlight);
            await ThenRegisteredAs(typeof(Flight), theFlight, ActorStatus.Active);
        }
    }

    [BobcatRule("An event appended to the actor's stream from outside the actor is never missed: the next message sees it")]
    public class events_from_outside(FlightSpecHost app) : event_sourced_actors(app)
    {
        [BobcatSpec]
        public async Task an_event_appended_from_outside_is_seen_by_the_next_message()
        {
            await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));
            await GivenReceived(new BoardPassenger(theFlight, "Ann"));
            await GivenAppendedFromOutside(new PassengerBoarded(2, "Bob"), theFlight);

            await WhenReceived(new BoardPassenger(theFlight, "Cy"));

            // The handler numbered its passenger from a state that already had Bob on board
            ThenEvents(new PassengerBoarded(3, "Cy"));
            await ThenFlightIs(theFlight, "Oslo", "Ann, Bob, Cy");
        }
    }

    [BobcatRule("An event-sourced actor gets the reminders its type declares, like any other actor")]
    public class declared_reminders(FlightSpecHost app) : event_sourced_actors(app)
    {
        [BobcatSpec]
        public async Task a_declared_reminder_is_set_when_the_actor_starts()
        {
            GivenTheClockReads("09:00");

            await WhenReceived(new ScheduleFlight(theFlight, "Oslo"));

            await ThenReminderDueIn(typeof(Flight), theFlight, "status-check", "1 day");
        }
    }

    [BobcatRule("A reminder is delivered to an event-sourced actor's own mailbox, and its handler appends events like any other")]
    public class a_due_reminder(FlightSpecHost app) : event_sourced_actors(app)
    {
        [BobcatSpec]
        public async Task a_reminder_that_comes_due_appends_its_events()
        {
            GivenTheClockReads("09:00");

            // Time passes after the act that set the reminder, so the flight is scheduled by a When
            await WhenReceived(new ScheduleFlight(theFlight, "Oslo"));
            await WhenTimePasses(25.Hours());

            ThenHandled<CheckFlightStatus>();
            await ThenStatusChecked(theFlight, 1);
            await ThenReminderDueIn(typeof(Flight), theFlight, "status-check", "23 hours");
        }
    }

    [BobcatRule("An event-sourced actor that completes leaves the registry, and its reminders go with it")]
    public class completing_the_actor(FlightSpecHost app) : event_sourced_actors(app)
    {
        [BobcatSpec]
        public async Task a_completed_actor_leaves_the_registry()
        {
            await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));

            await WhenReceived(new LandFlight(theFlight));

            // Completing is an event of the stream too
            ThenEvents(typeof(FlightLanded), typeof(SagaCompleted));
            await ThenNotRegistered(typeof(Flight), theFlight);
            await ThenNoReminders(typeof(Flight), theFlight);
        }
    }

    [BobcatRule("An event-sourced actor's state is its event stream, so a read of an actor's saved state refuses it")]
    public class reading_the_saved_state(FlightSpecHost app) : event_sourced_actors(app)
    {
        // GH-6941
        [BobcatSpec]
        public async Task reading_an_event_sourced_actors_saved_state_is_refused()
        {
            await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));

            var refusal = await WhenFlightStateRead(theFlight);

            ThenRefusedPointingToTheStream(refusal);
        }
    }

    [When("the flight {id}'s saved state is read")]
    public async Task<Exception?> WhenFlightStateRead(Guid id)
    {
        try
        {
            await App.Host.Services.GetRequiredService<IActorRegistry>().StateAsync<Flight>(id);
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    [Then("the read is refused, and the refusal says to read the flight's stream from the event store")]
    public void ThenRefusedPointingToTheStream(Exception? refusal)
    {
        SpecAssert.Check("refused with", refusal?.GetType().Name ?? "nothing", nameof(InvalidActorException));
        SpecAssert.Fact(refusal?.Message.Contains("event store") ?? false, "the refusal points to the event store");
    }
}

/// <summary>GH-6944. The application of <see cref="FlightSpecHost" />, whose slots keep at most three flights in memory</summary>
public class FlightLimitSpecHost : FlightSpecHost
{
    protected override string Schema => "actor_specs_flights_limit";

    protected override void ConfigureActors(ActorOptions actors) => actors.MaxLoadedActorsPerSlot = 3;
}

[BobcatFeature("A limit on the event-sourced actors a slot keeps in memory")]
[BobcatRule("Event-sourced actors count toward the limit, and the one that has been idle the longest is dropped")]
public class a_limit_on_loaded_flights : FlightSpec, IClassFixture<FlightLimitSpecHost>
{
    private readonly Guid flightA = Guid.NewGuid();
    private readonly Guid flightB;
    private readonly Guid flightC;
    private readonly Guid flightD;

    public a_limit_on_loaded_flights(FlightLimitSpecHost app) : base(app)
    {
        flightB = flightInTheSameSlotAs(flightA);
        flightC = flightInTheSameSlotAs(flightA);
        flightD = flightInTheSameSlotAs(flightA);
    }

    [BobcatSpec]
    public async Task event_sourced_actors_count_toward_the_limit()
    {
        await GivenFlightsBoardedAMinuteApart(flightA, flightB, flightC);
        ThenInMemory(typeof(Flight), flightA);
        await GivenReceived(new ScheduleFlight(flightD, "Oslo"));

        await WhenReceived(new BoardPassenger(flightD, "Bo"));

        await ThenFlightNoLongerInMemory(flightA);
        ThenInMemory(typeof(Flight), flightB);
        ThenInMemory(typeof(Flight), flightC);
        ThenInMemory(typeof(Flight), flightD);
    }
}
