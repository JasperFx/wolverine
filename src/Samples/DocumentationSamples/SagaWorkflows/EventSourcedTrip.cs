using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Persistence.Sagas;

namespace SagaWorkflows.TripBooking;

// The same trip as an event-sourced saga, on the same messages: run it with Workflows:Sagas set to EventSourced. The undo
// stack lives in the saga's stream as Wolverine's own events (wolverine_saga_undo_pushed, _sent, _completed, ...), so the
// stream's history shows every push and every cancellation. Start is static and has no saga to call PushUndo on, so it
// returns PushedUndo(...) among its events.
// Each Compensate method returns its undo sequence in a tuple with whatever else it has to say: an event for the stream,
// a message to send, or both. The unwind is the same as returning the undo sequence alone.

public record TripStarted(Guid TripId, string CustomerId, CarRequest Car, HotelRequest Hotel);

// The event the trip appends when it starts to unwind, and the message it sends the traveller
public record TripUnwindStarted(string Reason);

public record NotifyTraveller([property: SagaIdentity] Guid TripId, string Reason);

#region sample_compensate_returns_an_event_with_the_undo_sequence
public class EventSourcedTrip : EventSourcedSaga
{
    public Guid Id { get; set; }
    public string CustomerId { get; set; } = "";
    public CarRequest Car { get; set; } = null!;
    public HotelRequest Hotel { get; set; } = null!;

    public static (TripStarted, SagaUndoPushed, OutgoingMessages) Start(BookTrip command)
        => (new TripStarted(command.TripId, command.CustomerId, command.Car, command.Hotel),
            PushedUndo(new CancelFlight(command.TripId, command.CustomerId), "flight", confirmedBy: typeof(FlightCancelled)),
            [new BookFlight(command.TripId, command.CustomerId, command.Flight)]);

    public OutgoingMessages Handle(FlightBooked booked)
    {
        PushUndo(new CancelCar(Id, CustomerId), "car", confirmedBy: typeof(CarCancelled));
        return [new BookCar(Id, CustomerId, Car)];
    }

    public OutgoingMessages Handle(CarBooked booked)
    {
        PushUndo(new CancelHotel(Id, CustomerId), "hotel", confirmedBy: typeof(HotelCancelled));
        return [new BookHotel(Id, CustomerId, Hotel)];
    }

    public (SagaCompleted, OutgoingMessages) Handle(HotelBooked booked) => (new SagaCompleted(), [new TripBooked(Id)]);

    // A refusal: the event, then the unwind. The trip stays open, Compensated
    [Compensates(typeof(BookFlight), typeof(BookCar), typeof(BookHotel))]
    public (TripUnwindStarted, UndoSequence) Compensate(object failed, RemoteFailure<BookingRefusedException> refused)
        => (new TripUnwindStarted("A provider refused a booking"), UndoSequentially());

    // No cars: the unwind first this time, and the trip closes once the last cancellation is confirmed
    public (UndoSequence, TripUnwindStarted) Compensate(BookCar failed, RemoteFailure<NoCarsException> noCars)
        => (UndoSequentially(completeWhenDone: true), new TripUnwindStarted("No cars"));

    // No rooms: the event, the unwind, and a message for the traveller
    public (TripUnwindStarted, UndoSequence, OutgoingMessages) Compensate(BookHotel failed,
        RemoteFailure<NoRoomsException> noRooms)
        => (new TripUnwindStarted("No rooms"), UndoSequentially(completeWhenDone: true),
            [new NotifyTraveller(Id, "No rooms")]);

    public void Apply(TripStarted e)
    {
        Id = e.TripId;
        CustomerId = e.CustomerId;
        Car = e.Car;
        Hotel = e.Hotel;
    }
}
#endregion
