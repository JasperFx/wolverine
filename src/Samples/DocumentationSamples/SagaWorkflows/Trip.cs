using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using JasperFx;
using Wolverine;
using Wolverine.Persistence.Sagas;

namespace SagaWorkflows.TripBooking;

// Rebuilt from Restate's trip booking saga (restatedev/examples, typescript/patterns-use-cases/src/sagas): book a
// flight, a car and a hotel in turn. A refusal (Restate's TerminalError) undoes the bookings in reverse order, each
// cancellation finished before the next starts. Restate registers each cancellation BEFORE its booking, because a
// booking that failed may still have gone through on the other side. Any other failure is retried and never compensated.
// Every message carries the trip id as its saga identity, so the same messages serve the document saga (Trip) and the
// event-sourced one (EventSourcedTrip).

public record FlightRequest(string FlightId, string PassengerName);
public record CarRequest(string PickupLocation, DateOnly RentalDate);
public record HotelRequest(DateOnly Arrival, DateOnly Departure);

public record BookTrip([property: SagaIdentity] Guid TripId, string CustomerId, FlightRequest Flight, CarRequest Car,
    HotelRequest Hotel);

public record BookFlight([property: SagaIdentity] Guid TripId, string CustomerId, FlightRequest Flight);
public record BookCar([property: SagaIdentity] Guid TripId, string CustomerId, CarRequest Car);
public record BookHotel([property: SagaIdentity] Guid TripId, string CustomerId, HotelRequest Hotel);

public record FlightBooked([property: SagaIdentity] Guid TripId);
public record CarBooked([property: SagaIdentity] Guid TripId);
public record HotelBooked([property: SagaIdentity] Guid TripId);

// The undo steps, and the replies a provider sends when it has cancelled
public record CancelFlight([property: SagaIdentity] Guid TripId, string CustomerId);
public record CancelCar([property: SagaIdentity] Guid TripId, string CustomerId);
public record CancelHotel([property: SagaIdentity] Guid TripId, string CustomerId);

public record FlightCancelled([property: SagaIdentity] Guid TripId);
public record CarCancelled([property: SagaIdentity] Guid TripId);
public record HotelCancelled([property: SagaIdentity] Guid TripId);

public record TripBooked([property: SagaIdentity] Guid TripId);

// What the trip tells the traveller when it starts to unwind
public record TripCancelled([property: SagaIdentity] Guid TripId, string Reason);

public enum Booking
{
    Flight,
    Car,
    Hotel
}

// The undo stack does the work Restate's list of compensations does. Each booking pushes its cancellation first, so a
// booking whose outcome is unknown is cancelled too, and the provider's reply confirms the cancellation. A refusal
// unwinds the stack one cancellation at a time. The hand-written state machine this sample started with (an Attempted
// list, three Handle(XCancelled) methods and an undoNext(), see EVALUATION.md) is gone.
// Kept for a week after it finishes, so "what happened to trip X?" can still be answered.
#region sample_undo_stack_trip
[RetainWhenCompleted(Days = 7)]
public class Trip : CompensatingSaga, IRevisioned
{
    public Guid Id { get; set; }
    public string CustomerId { get; set; } = "";
    public CarRequest Car { get; set; } = null!;
    public HotelRequest Hotel { get; set; } = null!;

    public static (Trip, BookFlight) Start(BookTrip command)
    {
        var trip = new Trip { Id = command.TripId, CustomerId = command.CustomerId, Car = command.Car, Hotel = command.Hotel };
        trip.PushUndo(new CancelFlight(trip.Id, trip.CustomerId), "flight", confirmedBy: typeof(FlightCancelled));
        return (trip, new BookFlight(trip.Id, trip.CustomerId, command.Flight));
    }

    public BookCar Handle(FlightBooked booked)
    {
        PushUndo(new CancelCar(Id, CustomerId), "car", confirmedBy: typeof(CarCancelled));
        return new BookCar(Id, CustomerId, Car);
    }

    public BookHotel Handle(CarBooked booked)
    {
        PushUndo(new CancelHotel(Id, CustomerId), "hotel", confirmedBy: typeof(HotelCancelled));
        return new BookHotel(Id, CustomerId, Hotel);
    }

    // TripBooked is what the trip says when it's finished, so the catch-all below doesn't cover it
    [CompletesSaga]
    public TripBooked Handle(HotelBooked booked)
    {
        MarkCompleted();
        return new TripBooked(Id);
    }

    // A refusal, wherever the provider runs: tell the traveller why, then cancel everything, newest first, each one
    // confirmed before the next, and close the trip once the last cancellation is confirmed. An outage matches nothing
    // here, so that booking is dead lettered after its retries and the trip waits until someone replays it
    public (TripCancelled, UndoSequence) Compensate(object failed, RemoteFailure<BookingRefusedException> refused)
        => (new TripCancelled(Id, refused.Message), UndoSequentially(completeWhenDone: true));

    // No rooms: give the car back too, all at once, but keep the flight
    public OutgoingMessages Compensate(BookHotel failed, RemoteFailure<NoRoomsException> noRooms) => UndoMessagesSince("car");
}
#endregion
