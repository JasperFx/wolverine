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
public class event_sourced_actors(FlightSpecHost app) : FlightSpec(app), IClassFixture<FlightSpecHost>
{
    private readonly Guid theFlight = Guid.NewGuid();

    [BobcatSpec(Rule = "An event-sourced actor's state is its own event stream: the message that starts it starts the stream")]
    public async Task the_message_that_starts_the_actor_starts_its_stream()
    {
        await WhenReceived(new ScheduleFlight(theFlight, "Oslo"));

        ThenEvents(new FlightScheduled(theFlight, "Oslo"));
        await ThenIdentityIs(typeof(Flight), "flight", theFlight);
        await ThenRegisteredAs(typeof(Flight), theFlight, ActorStatus.Active);
    }

    [BobcatSpec(Rule = "Each message for an event-sourced actor appends the events its handler returns, and the state is built from them")]
    public async Task a_message_appends_the_events_its_handler_returns()
    {
        await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));
        await GivenReceived(new BoardPassenger(theFlight, "Ann"));

        await WhenReceived(new BoardPassenger(theFlight, "Cy"));

        ThenEvents(new PassengerBoarded(2, "Cy"));
        await ThenFlightIs(theFlight, "Oslo", "Ann, Cy");
    }

    // GH-7022
    [BobcatSpec(Rule = "An event-sourced actor's own Validate method checks a message against the actor's state before its handler runs")]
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
    [BobcatSpec(Rule = "An event-sourced actor's own Validate method checks a message against the actor's state before its handler runs")]
    public async Task validate_on_the_actor_lets_a_message_through_to_its_handler()
    {
        await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));

        await WhenReceived(new BoardPassenger(theFlight, "Ann"));

        ThenEvents(new PassengerBoarded(1, "Ann"));
        await ThenFlightIs(theFlight, "Oslo", "Ann");
    }

    // GH-7022
    [BobcatSpec(Rule = "An event-sourced actor's own Validate method is not called for the message that starts the actor: there is no state to check yet")]
    public async Task validate_on_the_actor_is_not_called_for_the_message_that_starts_it()
    {
        await WhenReceived(new ScheduleFlight(theFlight, "Oslo"));

        ThenEvents(new FlightScheduled(theFlight, "Oslo"));
        await ThenRegisteredAs(typeof(Flight), theFlight, ActorStatus.Active);
    }

    [BobcatSpec(Rule = "An event-sourced actor stays in memory between messages")]
    public async Task the_actor_stays_in_memory_between_messages()
    {
        await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));

        await WhenReceived(new BoardPassenger(theFlight, "Ann"));

        ThenInMemory(typeof(Flight), theFlight);
        ThenEvents(new PassengerBoarded(1, "Ann"));
    }

    // GH-7072. On Marten the actor used to leave memory after an event it has no Apply method for
    [BobcatSpec(Rule = "An event-sourced actor stays in memory between messages")]
    public async Task the_actor_stays_in_memory_after_an_event_it_has_no_apply_method_for()
    {
        await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));

        await WhenReceived(new DelayFlight(theFlight, 30));

        ThenEvents(new FlightDelayed(30));
        ThenInMemory(typeof(Flight), theFlight);
    }

    [BobcatSpec(Rule = "An event-sourced actor stays in memory between messages")]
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

    [BobcatSpec(Rule = "An event-sourced actor that is not in memory is loaded from its event stream by its next message")]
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

    [BobcatSpec(Rule = "An event appended to the actor's stream from outside the actor is never missed: the next message sees it")]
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

    [BobcatSpec(Rule = "An event-sourced actor gets the reminders its type declares, like any other actor")]
    public async Task a_declared_reminder_is_set_when_the_actor_starts()
    {
        GivenTheClockReads("09:00");

        await WhenReceived(new ScheduleFlight(theFlight, "Oslo"));

        await ThenReminderDueIn(typeof(Flight), theFlight, "status-check", "1 day");
    }

    [BobcatSpec(Rule = "A reminder is delivered to an event-sourced actor's own mailbox, and its handler appends events like any other")]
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

    [BobcatSpec(Rule = "An event-sourced actor that completes leaves the registry, and its reminders go with it")]
    public async Task a_completed_actor_leaves_the_registry()
    {
        await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));

        await WhenReceived(new LandFlight(theFlight));

        // Completing is an event of the stream too
        ThenEvents(typeof(FlightLanded), typeof(SagaCompleted));
        await ThenNotRegistered(typeof(Flight), theFlight);
        await ThenNoReminders(typeof(Flight), theFlight);
    }

    // GH-6941
    [BobcatSpec(Rule = "An event-sourced actor's state is its event stream, so a read of an actor's saved state refuses it")]
    public async Task reading_an_event_sourced_actors_saved_state_is_refused()
    {
        await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));

        var refusal = await WhenFlightStateRead(theFlight);

        ThenRefusedPointingToTheStream(refusal);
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
