using System.Collections.Concurrent;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http.Tests.ErrorPolicies.Marten;
using Wolverine.Marten;
using Wolverine.Persistence.EventSourcing;

namespace Wolverine.Http.Tests.CommitFailures;

// GH-6551. Endpoints and handlers with OnCommitFailed methods, over the hall seats DCB and the tally stream of the
// GH-6575 tests. Every endpoint is a synchronous pure function: the asynchronous work is in Before, the compensation
// in OnCommitFailed

public record HoldReply(string AuthorizationId);

/// <summary>A card hold, as a payment gateway would place and void it</summary>
public class FakeGateway
{
    private int _next;

    public ConcurrentQueue<string> Authorized { get; } = new();
    public ConcurrentQueue<string> Voided { get; } = new();

    public Task<HoldReply> AuthorizeAsync(string guest)
    {
        var id = $"{guest}-hold-{Interlocked.Increment(ref _next)}";
        Authorized.Enqueue(id);
        return Task.FromResult(new HoldReply(id));
    }

    public Task VoidAsync(string authorizationId)
    {
        Voided.Enqueue(authorizationId);
        return Task.CompletedTask;
    }
}

/// <summary>Which OnCommitFailed methods ran, in order</summary>
public static class CommitFailureLog
{
    public static readonly ConcurrentQueue<string> Calls = new();

    public static string[] For(string guest) => Calls.Where(x => x.EndsWith(":" + guest)).Select(x => x.Split(':')[0]).ToArray();
}

/// <summary>Cascaded by an OnCommitFailed method, so it can be watched leaving</summary>
public record HoldVoided(string AuthorizationId);

public static class HoldVoidedHandler
{
    public static void Handle(HoldVoided message)
    {
    }
}

public record ReserveHallSeat(HallId Hall, string Guest);

// [WolverineIgnore]: an endpoint with its own OnCommitFailed needs a transaction, so only the host built for it maps it
[WolverineIgnore]
public static class ReserveHallSeatEndpoint
{
    public static EventTagQuery Load(ReserveHallSeat command) => HallBooking.Boundary(command.Hall);

    public static Task<HoldReply> BeforeAsync(ReserveHallSeat command, FakeGateway gateway)
        => gateway.AuthorizeAsync(command.Guest);

    [WolverinePost("/commit-failures/halls/reserve")]
    [EmptyResponse]
    public static OutgoingMessages Post(ReserveHallSeat command, [DcbModel] IEventBoundary<HallAvailability> boundary,
        HoldReply hold)
        => HallBooking.Decide(boundary, command.Hall, command.Guest);

    // The hold from Before is still in scope: void it, answer the guest, and tell the world the hold was voided
    public static async Task<(ProblemDetails, HoldVoided)> OnCommitFailedAsync(DcbConcurrencyException e,
        HoldReply hold, FakeGateway gateway, ReserveHallSeat command)
    {
        CommitFailureLog.Calls.Enqueue("endpoint:" + command.Guest);
        await gateway.VoidAsync(hold.AuthorizationId);
        return (new ProblemDetails { Status = 409, Title = "The seat was taken", Detail = hold.AuthorizationId },
            new HoldVoided(hold.AuthorizationId));
    }
}

public record ReserveHallSeatWithRetry(HallId Hall, string Guest);

// [WolverineIgnore]: an endpoint with its own OnCommitFailed needs a transaction, so only the host built for it maps it
[WolverineIgnore]
public static class ReserveHallSeatWithRetryEndpoint
{
    public static EventTagQuery Load(ReserveHallSeatWithRetry command) => HallBooking.Boundary(command.Hall);

    public static Task<HoldReply> BeforeAsync(ReserveHallSeatWithRetry command, FakeGateway gateway)
        => gateway.AuthorizeAsync(command.Guest);

    // One retry. OnCommitFailed runs once, when the retry has lost too
    [RetryNow(typeof(DcbConcurrencyException), 0)]
    [WolverinePost("/commit-failures/halls/reserve-with-retry")]
    [EmptyResponse]
    public static OutgoingMessages Post(ReserveHallSeatWithRetry command,
        [DcbModel] IEventBoundary<HallAvailability> boundary, HoldReply hold)
        => HallBooking.Decide(boundary, command.Hall, command.Guest);

    public static async Task<ProblemDetails> OnCommitFailedAsync(DcbConcurrencyException e, HoldReply hold,
        FakeGateway gateway, ReserveHallSeatWithRetry command)
    {
        CommitFailureLog.Calls.Enqueue("endpoint:" + command.Guest);
        await gateway.VoidAsync(hold.AuthorizationId);
        return new ProblemDetails { Status = 409, Title = "The seat was taken", Detail = hold.AuthorizationId };
    }
}

public record ReserveHallSeatQuietly(HallId Hall, string Guest);

// [WolverineIgnore]: an endpoint with its own OnCommitFailed needs a transaction, so only the host built for it maps it
[WolverineIgnore]
public static class ReserveHallSeatQuietlyEndpoint
{
    public static EventTagQuery Load(ReserveHallSeatQuietly command) => HallBooking.Boundary(command.Hall);

    public static Task<HoldReply> BeforeAsync(ReserveHallSeatQuietly command, FakeGateway gateway)
        => gateway.AuthorizeAsync(command.Guest);

    [WolverinePost("/commit-failures/halls/reserve-quietly")]
    [EmptyResponse]
    public static OutgoingMessages Post(ReserveHallSeatQuietly command,
        [DcbModel] IEventBoundary<HallAvailability> boundary, HoldReply hold)
        => HallBooking.Decide(boundary, command.Hall, command.Guest);

    // Compensates and answers nothing, so the conflict mapping's 409 still answers
    public static Task OnCommitFailedAsync(DcbConcurrencyException e, HoldReply hold, FakeGateway gateway,
        ReserveHallSeatQuietly command)
    {
        CommitFailureLog.Calls.Enqueue("endpoint:" + command.Guest);
        return gateway.VoidAsync(hold.AuthorizationId);
    }
}

public record ReserveHallSeatEverywhere(HallId Hall, string Guest);

// [WolverineIgnore]: an endpoint with its own OnCommitFailed needs a transaction, so only the host built for it maps it
[WolverineIgnore]
public static class ReserveHallSeatEverywhereEndpoint
{
    public static EventTagQuery Load(ReserveHallSeatEverywhere command) => HallBooking.Boundary(command.Hall);

    [WolverinePost("/commit-failures/halls/reserve-everywhere")]
    [EmptyResponse]
    public static OutgoingMessages Post(ReserveHallSeatEverywhere command,
        [DcbModel] IEventBoundary<HallAvailability> boundary)
        => HallBooking.Decide(boundary, command.Hall, command.Guest);

    // Within one type, the most specific method runs, as an overload would
    public static void OnCommitFailed(DcbConcurrencyException e, ReserveHallSeatEverywhere command)
        => CommitFailureLog.Calls.Enqueue("endpoint-dcb:" + command.Guest);

    public static void OnCommitFailed(ConcurrencyException e, ReserveHallSeatEverywhere command)
        => CommitFailureLog.Calls.Enqueue("endpoint-any:" + command.Guest);
}

public record ReserveHallSeatAnywhere(HallId Hall, string Guest);

// [WolverineIgnore]: an endpoint with its own OnCommitFailed needs a transaction, so only the host built for it maps it
[WolverineIgnore]
public static class ReserveHallSeatAnywhereEndpoint
{
    public static EventTagQuery Load(ReserveHallSeatAnywhere command) => HallBooking.Boundary(command.Hall);

    // Nothing of its own: the global middleware answers
    [WolverinePost("/commit-failures/halls/reserve-anywhere")]
    [EmptyResponse]
    public static OutgoingMessages Post(ReserveHallSeatAnywhere command,
        [DcbModel] IEventBoundary<HallAvailability> boundary)
        => HallBooking.Decide(boundary, command.Hall, command.Guest);
}

#region sample_on_commit_failed_global_middleware

/// <summary>
///     Applied to every endpoint: a lost DCB race is a 422 with the event that won it, and a GuestCompensated cascade
/// </summary>
public static class DcbConflictsAreUnprocessable
{
    [ProducesResponseType(typeof(ProblemDetails), 422, "application/problem+json")]
    public static ProblemDetails OnCommitFailed(DcbConcurrencyException e, HttpContext context)
    {
        CommitFailureLog.Calls.Enqueue("global:" + context.Request.Headers["x-guest"]);
        return new ProblemDetails { Status = 422, Title = "Somebody else got there first" };
    }
}

#endregion

public record CarefulTallyConflict(Guid TallyId, string Reason);

public record IncrementTallyCarefully(Guid TallyId);

// [WolverineIgnore]: an endpoint with its own OnCommitFailed needs a transaction, so only the host built for it maps it
[WolverineIgnore]
public static class IncrementTallyCarefullyEndpoint
{
    [WolverinePost("/commit-failures/tallies/increment")]
    [EmptyResponse]
    public static TallyIncremented Post(IncrementTallyCarefully command, [WriteAggregate] Tally tally) => new();

    // A typed result, which describes itself to OpenAPI
    public static Conflict<CarefulTallyConflict> OnCommitFailed(ConcurrencyException e, IncrementTallyCarefully command)
        => TypedResults.Conflict(new CarefulTallyConflict(command.TallyId, "Somebody else counted first"));
}

// A message handler with the same shape, for the message side

public record ReserveHallSeatByMessage(HallId Hall, string Guest);

public static class ReserveHallSeatByMessageHandler
{
    public static EventTagQuery Load(ReserveHallSeatByMessage command) => HallBooking.Boundary(command.Hall);

    public static Task<HoldReply> BeforeAsync(ReserveHallSeatByMessage command, FakeGateway gateway)
        => gateway.AuthorizeAsync(command.Guest);

    public static OutgoingMessages Handle(ReserveHallSeatByMessage command,
        [DcbModel] IEventBoundary<HallAvailability> boundary, HoldReply hold)
        => HallBooking.Decide(boundary, command.Hall, command.Guest);

    // Runs once, on the final attempt: void the hold, and say so. The message is then complete
    public static async Task<HoldVoided> OnCommitFailedAsync(DcbConcurrencyException e, HoldReply hold,
        FakeGateway gateway, ReserveHallSeatByMessage command)
    {
        CommitFailureLog.Calls.Enqueue("handler:" + command.Guest);
        await gateway.VoidAsync(hold.AuthorizationId);
        return new HoldVoided(hold.AuthorizationId);
    }
}

public record ReserveHallSeatByMessageWithRetry(HallId Hall, string Guest);

public static class ReserveHallSeatByMessageWithRetryHandler
{
    public static EventTagQuery Load(ReserveHallSeatByMessageWithRetry command) => HallBooking.Boundary(command.Hall);

    public static Task<HoldReply> BeforeAsync(ReserveHallSeatByMessageWithRetry command, FakeGateway gateway)
        => gateway.AuthorizeAsync(command.Guest);

    [RetryNow(typeof(DcbConcurrencyException), 0)]
    public static OutgoingMessages Handle(ReserveHallSeatByMessageWithRetry command,
        [DcbModel] IEventBoundary<HallAvailability> boundary, HoldReply hold)
        => HallBooking.Decide(boundary, command.Hall, command.Guest);

    public static async Task<HoldVoided> OnCommitFailedAsync(DcbConcurrencyException e, HoldReply hold,
        FakeGateway gateway, ReserveHallSeatByMessageWithRetry command)
    {
        CommitFailureLog.Calls.Enqueue("handler:" + command.Guest);
        await gateway.VoidAsync(hold.AuthorizationId);
        return new HoldVoided(hold.AuthorizationId);
    }
}

// [WolverineIgnore]: refused at startup on purpose, so only the host that tests that maps it
[WolverineIgnore]
public static class OnCommitFailedWithoutATransactionEndpoint
{
    [WolverinePost("/commit-failures/no-transaction")]
    public static string Post(HoldReply hold) => hold.AuthorizationId;

    public static void OnCommitFailed(Exception e)
    {
    }
}

// The shape the HotelManagement sample's Book Room takes with OnCommitFailed (GH-6551's acceptance check): the gateway
// call is asynchronous middleware that can refuse, the endpoint is a synchronous pure function returning a
// CreationResponse, and OnCommitFailed voids the hold

public record BookHallLikeAHotel(HallId Hall, string Guest, bool CardDeclined = false);

public record HallStayPrice(decimal HoldAmount);

public record HallBookingConfirmation(string AuthorizationId, decimal HoldAmount);

[WolverineIgnore]
public static class BookHallLikeAHotelEndpoint
{
    public static EventTagQuery Load(BookHallLikeAHotel command) => HallBooking.Boundary(command.Hall);

    public static ProblemDetails Validate(BookHallLikeAHotel command, IEventBoundary<HallAvailability> boundary)
        => boundary.Aggregate is { } hall && hall.Booked < hall.Seats
            ? WolverineContinue.NoProblems
            : new ProblemDetails { Status = 409, Title = "room-unavailable" };

    public static async Task<(HallStayPrice, HoldReply, ProblemDetails)> BeforeAsync(BookHallLikeAHotel command,
        IEventBoundary<HallAvailability> boundary, FakeGateway gateway)
    {
        var price = new HallStayPrice(75m);
        var hold = await gateway.AuthorizeAsync(command.Guest);
        return (price, hold,
            command.CardDeclined
                ? new ProblemDetails { Status = 402, Title = "card-declined" }
                : WolverineContinue.NoProblems);
    }

    [WolverinePost("/commit-failures/halls/book-like-a-hotel")]
    public static CreationResponse<HallBookingConfirmation> Post(BookHallLikeAHotel command,
        [DcbModel] IEventBoundary<HallAvailability> boundary, HallStayPrice price, HoldReply hold)
    {
        boundary.AppendOne(new HallSeatBooked(command.Hall, command.Guest));
        return new CreationResponse<HallBookingConfirmation>($"/halls/{command.Hall.Value}/bookings/{hold.AuthorizationId}",
            new HallBookingConfirmation(hold.AuthorizationId, price.HoldAmount));
    }

    public static async Task<ProblemDetails> OnCommitFailedAsync(DcbConcurrencyException e, HoldReply hold,
        FakeGateway gateway)
    {
        await gateway.VoidAsync(hold.AuthorizationId);
        return new ProblemDetails { Status = 409, Title = "room-unavailable" };
    }
}

// GH-7035. The hotel shape again, answering 202 with an AcceptResponse, so a failed commit's answer can be checked for
// the Location the AcceptResponse set before the commit

public record HoldHallLikeAHotel(HallId Hall, string Guest);

[WolverineIgnore]
public static class HoldHallLikeAHotelEndpoint
{
    public static EventTagQuery Load(HoldHallLikeAHotel command) => HallBooking.Boundary(command.Hall);

    public static Task<HoldReply> BeforeAsync(HoldHallLikeAHotel command, FakeGateway gateway)
        => gateway.AuthorizeAsync(command.Guest);

    [WolverinePost("/commit-failures/halls/hold-like-a-hotel")]
    public static AcceptResponse Post(HoldHallLikeAHotel command,
        [DcbModel] IEventBoundary<HallAvailability> boundary, HoldReply hold)
    {
        boundary.AppendOne(new HallSeatBooked(command.Hall, command.Guest));
        return new AcceptResponse($"/halls/{command.Hall.Value}/holds/{hold.AuthorizationId}");
    }

    public static async Task<ProblemDetails> OnCommitFailedAsync(DcbConcurrencyException e, HoldReply hold,
        FakeGateway gateway)
    {
        await gateway.VoidAsync(hold.AuthorizationId);
        return new ProblemDetails { Status = 409, Title = "room-unavailable" };
    }
}

// A handler with no OnCommitFailed of its own: the global message middleware compensates, with a side effect

public record ReserveHallSeatByMessageGlobally(HallId Hall, string Guest);

public static class ReserveHallSeatByMessageGloballyHandler
{
    public static EventTagQuery Load(ReserveHallSeatByMessageGlobally command) => HallBooking.Boundary(command.Hall);

    public static OutgoingMessages Handle(ReserveHallSeatByMessageGlobally command,
        [DcbModel] IEventBoundary<HallAvailability> boundary)
        => HallBooking.Decide(boundary, command.Hall, command.Guest);
}

public class RecordCompensation(string guest) : ISideEffect
{
    public void Execute() => CommitFailureLog.Calls.Enqueue("side-effect:" + guest);
}

public static class GlobalMessageCompensation
{
    public static RecordCompensation OnCommitFailed(DcbConcurrencyException e, ReserveHallSeatByMessageGlobally command)
    {
        CommitFailureLog.Calls.Enqueue("global:" + command.Guest);
        return new RecordCompensation(command.Guest);
    }
}

public record ReserveHallSeatPolitely(HallId Hall, string Guest);

// Its own method decides not to answer, with NoProblems, and the global middleware answers instead. Both return a
// ProblemDetails in the same catch clause
[WolverineIgnore]
public static class ReserveHallSeatPolitelyEndpoint
{
    public static EventTagQuery Load(ReserveHallSeatPolitely command) => HallBooking.Boundary(command.Hall);

    [WolverinePost("/commit-failures/halls/reserve-politely")]
    [EmptyResponse]
    public static OutgoingMessages Post(ReserveHallSeatPolitely command,
        [DcbModel] IEventBoundary<HallAvailability> boundary)
        => HallBooking.Decide(boundary, command.Hall, command.Guest);

    public static ProblemDetails OnCommitFailed(DcbConcurrencyException e, ReserveHallSeatPolitely command)
    {
        CommitFailureLog.Calls.Enqueue("endpoint:" + command.Guest);
        return WolverineContinue.NoProblems;
    }
}

// GH-6571. A GET that changes nothing: AutoApplyTransactions() leaves it out of the transaction even though it takes
// the session, so a global OnCommitFailed middleware has no commit to catch on it
[WolverineIgnore]
public static class ReadHallSeatsEndpoint
{
    [WolverineGet("/commit-failures/halls/{id}/seats")]
    public static string Get(Guid id, global::Marten.IDocumentSession session) => id.ToString();
}
