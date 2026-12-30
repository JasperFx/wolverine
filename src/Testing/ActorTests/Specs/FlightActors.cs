using Bobcat;
using Bobcat.Engine;
using Bobcat.Runtime;
using Marten;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

// A namespace of its own: ActorSpecHost takes every actor in ActorTests.Specs as a document actor in the lightweight
// saga tables, and a flight is kept as an event stream in Marten
namespace ActorTests.Specs.EventSourced;

public record ScheduleFlight([property: SagaIdentity] Guid FlightId, string Destination);

public record BoardPassenger([property: SagaIdentity] Guid FlightId, string Name);

public record LandFlight([property: SagaIdentity] Guid FlightId);

public record CloseBoarding([property: SagaIdentity] Guid FlightId);

/// <summary>GH-7060. Announce the flight's gate</summary>
public record AnnounceGate([property: SagaIdentity] Guid FlightId, string Gate);

/// <summary>GH-7097. Print a boarding pass, which shows the gate the flight knows of</summary>
public record PrintBoardingPass([property: SagaIdentity] Guid FlightId, string Name);

/// <summary>GH-7072. Delay the flight</summary>
public record DelayFlight([property: SagaIdentity] Guid FlightId, int Minutes);

// A reminder's message is always for the actor whose reminder it is, so it needs no id of its own
public class CheckFlightStatus;

public record FlightScheduled(Guid FlightId, string Destination);

/// <summary>A passenger boarded. Number counts the passengers on board, this one included</summary>
public record PassengerBoarded(int Number, string Name);

/// <summary>The flight's status was checked. Number counts the checks, this one included</summary>
public record FlightStatusChecked(int Number);

public record FlightLanded;

/// <summary>GH-7072. The flight was delayed. The flight has no Apply method for it: nothing it keeps changes</summary>
public record FlightDelayed(int Minutes);

public record FlightBoardingClosed;

/// <summary>GH-7060. The flight's gate was announced. The flight's Apply method for it does nothing, on purpose</summary>
public record GateAnnounced(string Gate);

/// <summary>GH-7097. A boarding pass was printed. Gate is the gate the flight knew of, or "no gate"</summary>
public record BoardingPassPrinted(string Name, string Gate);

/// <summary>
///     One flight, kept as its own event stream. Every passenger is numbered from the passengers already on board,
///     and the flight's status is checked once a day until it lands
/// </summary>
// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("flight")]
[ActorReminder("status-check", typeof(CheckFlightStatus), IntervalSeconds = 86400)]
public class Flight : EventSourcedActor
{
    public Guid Id { get; set; }
    public string Destination { get; set; } = "";
    public List<string> Passengers { get; set; } = [];
    public int StatusChecks { get; set; }
    public bool BoardingIsClosed { get; set; }

    /// <summary>
    ///     GH-7060. A mistake on purpose: the gate is set by the handler, not by the Apply method of its event, so it is in
    ///     the copy held in memory (and in the inline snapshot written from it) but not in the flight rebuilt from its
    ///     events
    /// </summary>
    public string? Gate { get; set; }

    public static FlightScheduled Start(ScheduleFlight command) => new(command.FlightId, command.Destination);

    // GH-7022. Checks a message against the flight's own state, once the flight is loaded and before its handler runs.
    // A Validate method applies to every message of the actor, so it looks at which message it was given
    public HandlerContinuation Validate(Envelope envelope) =>
        envelope.Message is BoardPassenger && BoardingIsClosed ? HandlerContinuation.Stop : HandlerContinuation.Continue;

    // Decided from the flight's state, so the event says how many passengers the handler knew of
    public PassengerBoarded Handle(BoardPassenger command) => new(Passengers.Count + 1, command.Name);

    public FlightStatusChecked Handle(CheckFlightStatus reminder) => new(StatusChecks + 1);

    public FlightBoardingClosed Handle(CloseBoarding command) => new();

    public GateAnnounced Handle(AnnounceGate command)
    {
        Gate = command.Gate;
        return new GateAnnounced(command.Gate);
    }

    // GH-7097. Reads the member that no event records
    public BoardingPassPrinted Handle(PrintBoardingPass command) => new(command.Name, Gate ?? "no gate");

    public FlightDelayed Handle(DelayFlight command) => new(command.Minutes);

    public FlightLanded Handle(LandFlight command)
    {
        MarkCompleted();
        return new FlightLanded();
    }

    public void Apply(FlightScheduled e)
    {
        Id = e.FlightId;
        Destination = e.Destination;
    }

    public void Apply(PassengerBoarded e) => Passengers.Add(e.Name);

    public void Apply(FlightStatusChecked e) => StatusChecks++;

    public void Apply(FlightBoardingClosed e) => BoardingIsClosed = true;

    // GH-7060. The mistake: the handler set the gate, and this does not
    public void Apply(GateAnnounced e)
    {
    }

    public void Apply(BoardingPassPrinted e)
    {
    }

    public void Apply(FlightLanded e)
    {
    }
}

/// <summary>The application of the event-sourced actor specifications: flights, kept by Marten</summary>
public class FlightSpecHost : MartenActorSpecHost
{
    protected override string Schema => "actor_specs_flights";

    protected override Type[] ActorTypes => [typeof(Flight)];
}

/// <summary>The steps about a flight, in the words of its events</summary>
public abstract class FlightSpec(FlightSpecHost app) : MartenActorSpec(app)
{
    private async Task<Flight?> storedFlightAsync(Guid id)
    {
        // The snapshot Marten writes with the flight's events
        await using var session = theStore.QuerySession();
        return await session.LoadAsync<Flight>(id);
    }

    private ActorSlot slotOfFlight(Guid id)
    {
        var actors = theRuntime.ActorRuntime()!;
        return actors.SlotFor(actors.TypeFor(typeof(Flight))!, UriOf(typeof(Flight), id).ToString(), null);
    }

    protected Guid flightInTheSameSlotAs(Guid id)
    {
        var slot = slotOfFlight(id);
        while (true)
        {
            var candidate = Guid.NewGuid();
            if (slotOfFlight(candidate) == slot) return candidate;
        }
    }

    // A flight stays in memory from its second message on: the first one starts its stream
    [Given("the flights {ids}, all in one slot, each boarded a passenger, one minute apart, in that order")]
    public async Task GivenFlightsBoardedAMinuteApart(params Guid[] ids)
    {
        var clock = BobcatClock.Controllable();
        foreach (var id in ids)
        {
            await GivenReceived(new ScheduleFlight(id, "Oslo"));
            await GivenReceived(new BoardPassenger(id, "Ann"));
            clock.SetUtcNow(clock.GetUtcNow().AddMinutes(1));
        }
    }

    [Then("the flight {id} is no longer held in memory")]
    public Task ThenFlightNoLongerInMemory(Guid id) =>
        SpecAssert.EventuallyAsync("held in memory", () => isInMemory(typeof(Flight), id), false, timeout: Timeout);

    [Given("{appended} was appended to the stream of flight {id} from outside the actor")]
    public async Task GivenAppendedFromOutside(object appended, Guid id)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(id, appended);
        await session.SaveChangesAsync();
    }

    [Then("the flight {id} is bound for {destination} with {passengers} on board")]
    public async Task ThenFlightIs(Guid id, string destination, string passengers)
    {
        var flight = await storedFlightAsync(id);
        SpecAssert.Fact(flight != null, "the flight's state is stored");
        if (flight == null) return;

        SpecAssert.Check("destination", flight.Destination, destination);
        SpecAssert.Check("on board", string.Join(", ", flight.Passengers), passengers);
    }

    [Then("the flight {id} has had its status checked {times} time(s)")]
    public async Task ThenStatusChecked(Guid id, int times)
    {
        var flight = await storedFlightAsync(id);
        SpecAssert.Fact(flight != null, "the flight's state is stored");
        if (flight != null) SpecAssert.Check("status checks", flight.StatusChecks, times);
    }
}
