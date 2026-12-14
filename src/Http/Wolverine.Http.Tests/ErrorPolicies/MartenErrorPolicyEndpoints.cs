using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;
using Wolverine.Attributes;
using Wolverine.Marten;
using Wolverine.Persistence.EventSourcing;

namespace Wolverine.Http.Tests.ErrorPolicies.Marten;

// GH-6575. A Dynamic Consistency Boundary over the seats of a hall, and a plain event stream, for the HTTP error
// policy tests against Marten

public record HallId(Guid Value);

public record HallOpened([property: DcbTag] HallId Hall, int Seats);

public record HallSeatBooked([property: DcbTag] HallId Hall, string Guest);

/// <summary>Cascaded from a successful booking, so the outbox can be watched</summary>
public record HallBookingConfirmed(Guid Hall, string Guest);

[BoundaryAggregate]
public partial class HallAvailability
{
    public int Seats { get; private set; }
    public int Booked { get; private set; }

    public void Apply(HallOpened e) => Seats = e.Seats;
    public void Apply(HallSeatBooked e) => Booked++;
}

public static class HallBooking
{
    public static EventTagQuery Boundary(HallId hall)
        => EventTagQuery.For(hall).AndEventsOfType<HallOpened, HallSeatBooked>();

    public static OutgoingMessages Decide(IEventBoundary<HallAvailability> boundary, HallId hall, string guest)
    {
        if (boundary.Aggregate is not { } availability || availability.Booked >= availability.Seats)
        {
            throw new InvalidOperationException("The hall is full");
        }

        boundary.AppendOne(new HallSeatBooked(hall, guest));
        return [new HallBookingConfirmed(hall.Value, guest)];
    }
}

public record BookHallSeat(HallId Hall, string Guest);

// [WolverineIgnore]: it needs its store at discovery, so only the host built for it maps it
[WolverineIgnore]
public static class BookHallSeatEndpoint
{
    public static EventTagQuery Load(BookHallSeat command) => HallBooking.Boundary(command.Hall);

    // Two retries on a lost DCB race; the 409 once they are used up
    [RetryNow(typeof(DcbConcurrencyException), 0, 0)]
    [WolverinePost("/error-policies/halls/book")]
    [EmptyResponse]
    public static OutgoingMessages Post(BookHallSeat command, [DcbModel] IEventBoundary<HallAvailability> boundary)
        => HallBooking.Decide(boundary, command.Hall, command.Guest);
}

public record BookHallSeatLater(HallId Hall, string Guest);

// [WolverineIgnore]: a deferral is checked at startup, so only the host with its message handler maps it
[WolverineIgnore]
public static class BookHallSeatLaterEndpoint
{
    public static EventTagQuery Load(BookHallSeatLater command) => HallBooking.Boundary(command.Hall);

    // One retry, then the request becomes a BookHallSeatLater message on a durable local queue, and the answer is a
    // 202 whose Location is the hall
    [RetryNow(typeof(DcbConcurrencyException), 0)]
    [DeferToMessageOn(typeof(DcbConcurrencyException), Location = "/error-policies/halls/{hallId}")]
    [WolverinePost("/error-policies/halls/{hallId}/book-later")]
    [EmptyResponse]
    public static OutgoingMessages Post(Guid hallId, BookHallSeatLater command,
        [DcbModel] IEventBoundary<HallAvailability> boundary)
        => HallBooking.Decide(boundary, command.Hall, command.Guest);
}

// The same decision as a message handler, whose own error policies take a deferred request from there
public static class BookHallSeatLaterHandler
{
    public static EventTagQuery Load(BookHallSeatLater command) => HallBooking.Boundary(command.Hall);

    public static OutgoingMessages Handle(BookHallSeatLater command, [DcbModel] IEventBoundary<HallAvailability> boundary)
        => HallBooking.Decide(boundary, command.Hall, command.Guest);
}


public static class HallBookingConfirmedHandler
{
    public static void Handle(HallBookingConfirmed message)
    {
    }
}

public record TallyStarted;

public record TallyIncremented;

public class Tally
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(TallyStarted _)
    {
    }

    public void Apply(TallyIncremented _) => Count++;
}

public record IncrementTally(Guid TallyId);

// [WolverineIgnore]: it needs its store at discovery, so only the host built for it maps it
[WolverineIgnore]
public static class IncrementTallyEndpoint
{
    // A plain optimistic concurrency failure on one stream: a JasperFx ConcurrencyException
    [RetryNow(typeof(ConcurrencyException), 0)]
    [WolverinePost("/error-policies/tallies/increment")]
    [EmptyResponse]
    public static TallyIncremented Post(IncrementTally command, [WriteAggregate] Tally tally) => new();
}
