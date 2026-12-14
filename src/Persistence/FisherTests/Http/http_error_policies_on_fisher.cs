using Alba;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Fisher;
using JasperFx;
using FisherTests.Dcb.ImpliedTags;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Http.Runtime;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Fisher;
using Wolverine.Tracking;

namespace FisherTests.Http;

// GH-6575. HTTP error policies on Fisher: a lost DCB race is retried on a fresh session, the 409 answers once the
// retries are used up, a failed attempt's outbox sends nothing, and a request deferred to a message is finished by
// the message handler.
public class http_error_policies_on_fisher : IAsyncLifetime
{
    private FisherTestDatabase theDatabase = null!;
    private IAlbaHost theHost = null!;

    private static readonly Type[] theEndpoints = [typeof(FisherRetriedBookRoomEndpoint), typeof(FisherBookRoomLaterEndpoint)];

    public async ValueTask InitializeAsync()
    {
        theDatabase = Servers.CreateDatabase("http_error_policies");

        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType(typeof(FisherBookRoomLaterHandler))
                .IncludeType(typeof(FisherRoomBookingConfirmedHandler));
            opts.Discovery.IncludeAssembly(typeof(http_error_policies_on_fisher).Assembly);
            opts.Policies.AutoApplyTransactions();
            opts.Policies.UseDurableLocalQueues();
        });

        builder.Services.AddFisher(m =>
            {
                m.Connection(theDatabase.ConnectionString);
                m.AutoCreateSchemaObjects = AutoCreate.All;
                m.Projections.Add<RoomScheduleProjection>(ProjectionLifecycle.Live);
            })
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine();

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.ApplyCorrelationIdHeaderToAllEndpoints = true;
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Includes.WithCondition("A GH-6575 endpoint", type => theEndpoints.Contains(type));
                q.Excludes.WithCondition("Not a GH-6575 endpoint", type => !theEndpoints.Contains(type));
            });
        }));
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
        theDatabase.Dispose();
    }

    private IDocumentStore theStore => theHost.Services.GetRequiredService<IDocumentStore>();

    private async Task<RoomId> openRoom(int sessions)
    {
        var room = new RoomId(Guid.NewGuid());
        await using var session = theStore.LightweightSession();
        session.Events.Append(Guid.NewGuid(), new RoomOpened(room, sessions));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return room;
    }

    private async Task<int> bookings(RoomId room)
    {
        await using var session = theStore.QuerySession();
        var booked = await session.Events.QueryByTagsAsync(EventTagQuery.For(room).AndEventsOfType<RoomBooked>(),
            TestContext.Current.CancellationToken);
        return booked.Count;
    }

    private IDisposable bookedElsewhere(string correlationId, RoomId room, int times)
    {
        var arms = new List<IDisposable>();
        var remaining = times;

        Func<CancellationToken, Task> fire = null!;
        fire = async token =>
        {
            await using var concurrent = theStore.LightweightSession();
            concurrent.Events.Append(Guid.NewGuid(), new RoomBooked(room, "Booked elsewhere"));
            await concurrent.SaveChangesAsync(token);

            if (--remaining > 0)
            {
                lock (arms) arms.Add(ConcurrentAppends.Arm(correlationId, fire));
            }
        };

        arms.Add(ConcurrentAppends.Arm(correlationId, fire));
        return new Disarm(arms);
    }

    private sealed class Disarm(List<IDisposable> arms) : IDisposable
    {
        public void Dispose()
        {
            lock (arms)
            {
                foreach (var arm in arms) arm.Dispose();
            }
        }
    }

    private async Task<(ITrackedSession, IScenarioResult)> post(string url, object body, string correlationId,
        int status)
    {
        IScenarioResult? result = null;
        var tracked = await theHost.TrackActivity()
            .Timeout(TimeSpan.FromSeconds(30))
            .WithCorrelationId(correlationId)
            .DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                result = await theHost.Scenario(x =>
                {
                    x.Post.Json(body).ToUrl(url);
                    x.WithRequestHeader(RequestIdMiddleware.CorrelationIdHeaderKey, correlationId);
                    x.StatusCodeShouldBe(status);
                });
            }));

        return (tracked, result!);
    }

    [Fact]
    public async Task a_lost_dcb_race_is_retried()
    {
        var room = await openRoom(5);
        var correlationId = Guid.NewGuid().ToString();
        using var armed = bookedElsewhere(correlationId, room, 1);

        var (tracked, _) = await post("/fisher/error-policies/rooms/book", new BookRoom(room, "Retried"),
            correlationId, 204);

        tracked.ConcurrentAppends.Count.ShouldBe(1);
        (await bookings(room)).ShouldBe(2);
        tracked.Sent.MessagesOf<FisherRoomBookingConfirmed>().ShouldHaveSingleItem().Title.ShouldBe("Retried");
    }

    [Fact]
    public async Task once_the_retries_are_used_up_it_is_a_409_and_nothing_is_sent()
    {
        var room = await openRoom(5);
        var correlationId = Guid.NewGuid().ToString();
        using var armed = bookedElsewhere(correlationId, room, 2);

        var (tracked, _) = await post("/fisher/error-policies/rooms/book", new BookRoom(room, "Refused"),
            correlationId, 409);

        tracked.ConcurrentAppends.Count.ShouldBe(2);
        (await bookings(room)).ShouldBe(2);
        tracked.Sent.MessagesOf<FisherRoomBookingConfirmed>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_request_is_deferred_to_a_durable_message()
    {
        var room = await openRoom(5);
        var correlationId = Guid.NewGuid().ToString();
        using var armed = bookedElsewhere(correlationId, room, 1);

        var (tracked, result) = await post("/fisher/error-policies/rooms/book-later",
            new FisherBookRoomLater(room, "Deferred"), correlationId, 202);

        result.Context.Response.Headers.Location.ToString().ShouldBe("/fisher/error-policies/rooms/book-later");
        tracked.Executed.MessagesOf<FisherBookRoomLater>().ShouldHaveSingleItem();
        (await bookings(room)).ShouldBe(2);
        tracked.Sent.MessagesOf<FisherRoomBookingConfirmed>().ShouldHaveSingleItem().Title.ShouldBe("Deferred");
    }
}

public record FisherRoomBookingConfirmed(Guid Room, string Title);

public static class FisherRoomBookingConfirmedHandler
{
    public static void Handle(FisherRoomBookingConfirmed message)
    {
    }
}

public static class FisherRoomBooking
{
    public static EventTagQuery Boundary(RoomId room) => EventTagQuery.For(room).AndEventsOfType<RoomOpened, RoomBooked>();

    public static OutgoingMessages Decide(IEventBoundary<RoomAvailability> boundary, RoomId room, string title)
    {
        if (boundary.Aggregate is not { } availability || availability.Booked >= availability.Sessions)
        {
            throw new InvalidOperationException("The room has no free session");
        }

        boundary.AppendOne(new RoomBooked(room, title));
        return [new FisherRoomBookingConfirmed(room.Value, title)];
    }
}

public static class FisherRetriedBookRoomEndpoint
{
    public static EventTagQuery Load(BookRoom command) => FisherRoomBooking.Boundary(command.Room);

    [RetryNow(typeof(DcbConcurrencyException), 0)]
    [WolverinePost("/fisher/error-policies/rooms/book")]
    [EmptyResponse]
    public static OutgoingMessages Post(BookRoom command, [DcbModel] IEventBoundary<RoomAvailability> boundary)
        => FisherRoomBooking.Decide(boundary, command.Room, command.Title);
}

public record FisherBookRoomLater(RoomId Room, string Title);

[WolverineIgnore]
public static class FisherBookRoomLaterEndpoint
{
    public static EventTagQuery Load(FisherBookRoomLater command) => FisherRoomBooking.Boundary(command.Room);

    // No retry: a lost race goes straight to the message handler
    [DeferToMessageOn(typeof(DcbConcurrencyException))]
    [WolverinePost("/fisher/error-policies/rooms/book-later")]
    [EmptyResponse]
    public static OutgoingMessages Post(FisherBookRoomLater command, [DcbModel] IEventBoundary<RoomAvailability> boundary)
        => FisherRoomBooking.Decide(boundary, command.Room, command.Title);
}

public static class FisherBookRoomLaterHandler
{
    public static EventTagQuery Load(FisherBookRoomLater command) => FisherRoomBooking.Boundary(command.Room);

    public static OutgoingMessages Handle(FisherBookRoomLater command, [DcbModel] IEventBoundary<RoomAvailability> boundary)
        => FisherRoomBooking.Decide(boundary, command.Room, command.Title);
}
