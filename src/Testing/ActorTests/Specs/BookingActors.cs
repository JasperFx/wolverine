using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;

// A namespace of its own: ActorSpecHost takes every actor in ActorTests.Specs, and a booking needs the handler and
// the error policy that only BookingSpecHost has
namespace ActorTests.Specs.Faults;

public record StartBooking([property: SagaIdentity] Guid BookingId, string Seat);

public record ConfirmBooking([property: SagaIdentity] Guid BookingId);

// Sent by a booking, and handled by a plain handler, not by the actor
public record ReserveSeat(string Seat);

public class SeatUnavailableException(string seat) : Exception($"Seat {seat} is not available");

/// <summary>
///     One booking. Starting it asks for a seat to be reserved, and the booking is told when that request is
///     dead-lettered
/// </summary>
[WolverineIgnore]
[Actor("booking")]
public class Booking : Actor
{
    public Guid Id { get; set; }
    public bool Confirmed { get; set; }
    public int TimesTold { get; set; }
    public string? SeatThatFailed { get; set; }

    public static (Booking, ReserveSeat) Start(StartBooking command) =>
        (new Booking { Id = command.BookingId }, new ReserveSeat(command.Seat));

    public void Handle(ConfirmBooking command) => Confirmed = true;

    // Called with the fault of the ReserveSeat this booking sent, once it is dead-lettered
    public void Handle(Fault<ReserveSeat> fault)
    {
        TimesTold++;
        SeatThatFailed = fault.Message.Seat;
    }
}

/// <summary>Seats in row Z are never available</summary>
[WolverineIgnore]
public class ReserveSeatHandler
{
    public void Handle(ReserveSeat command)
    {
        if (command.Seat.StartsWith('Z')) throw new SeatUnavailableException(command.Seat);
    }
}

/// <summary>
///     The application of the fault specifications: the actors of <see cref="ActorSpecHost" />, a booking, the plain
///     handler of the message a booking sends, and no fault events turned on
/// </summary>
public class BookingSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_faults";

    protected override void Configure(WolverineOptions opts)
    {
        opts.Discovery.IncludeType<Booking>().IncludeType<ReserveSeatHandler>();
        opts.AddSagaType<Booking>();

        // Deliberately no opts.PublishFaultEvents(): the booking asks for the fault by handling Fault<ReserveSeat>
        opts.Policies.OnException<SeatUnavailableException>().MoveToErrorQueue();
    }
}
