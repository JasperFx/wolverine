using Alba;
using IntegrationTests;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Polecat;
using PolecatTests.Dcb.ImpliedTags;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Http.Runtime;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Polecat;
using Wolverine.Tracking;

namespace PolecatTests.Http;

// GH-6575. HTTP error policies on Polecat: a lost DCB race is retried on a fresh session, the 409 answers once the
// retries are used up, a failed attempt's outbox sends nothing, and a request deferred to a message is finished by
// the message handler.
public class http_error_policies_on_polecat : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    private static readonly Type[] theEndpoints = [typeof(PolecatRetriedBookRoomEndpoint), typeof(PolecatBookRoomLaterEndpoint)];

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType(typeof(PolecatBookRoomLaterHandler))
                .IncludeType(typeof(PolecatRoomBookingConfirmedHandler));
            opts.Discovery.IncludeAssembly(typeof(http_error_policies_on_polecat).Assembly);
            opts.Policies.AutoApplyTransactions();
            opts.Policies.UseDurableLocalQueues();
        });

        builder.Services.AddPolecat(m =>
            {
                m.ConnectionString = Servers.SqlServerConnectionString;
                m.DatabaseSchemaName = "http_error_policies";
                m.Projections.Add<RoomScheduleProjection>(ProjectionLifecycle.Live);
            })
            .UseLightweightSessions()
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

        await ((DocumentStore)theHost.Services.GetRequiredService<IDocumentStore>()).Database
            .ApplyAllConfiguredChangesToDatabaseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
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

        var (tracked, _) = await post("/polecat/error-policies/rooms/book", new BookRoom(room, "Retried"),
            correlationId, 204);

        tracked.ConcurrentAppends.Count.ShouldBe(1);
        (await bookings(room)).ShouldBe(2);
        tracked.Sent.MessagesOf<PolecatRoomBookingConfirmed>().ShouldHaveSingleItem().Title.ShouldBe("Retried");
    }

    [Fact]
    public async Task once_the_retries_are_used_up_it_is_a_409_and_nothing_is_sent()
    {
        var room = await openRoom(5);
        var correlationId = Guid.NewGuid().ToString();
        using var armed = bookedElsewhere(correlationId, room, 2);

        var (tracked, _) = await post("/polecat/error-policies/rooms/book", new BookRoom(room, "Refused"),
            correlationId, 409);

        tracked.ConcurrentAppends.Count.ShouldBe(2);
        (await bookings(room)).ShouldBe(2);
        tracked.Sent.MessagesOf<PolecatRoomBookingConfirmed>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_request_is_deferred_to_a_durable_message()
    {
        var room = await openRoom(5);
        var correlationId = Guid.NewGuid().ToString();
        using var armed = bookedElsewhere(correlationId, room, 1);

        var (tracked, result) = await post("/polecat/error-policies/rooms/book-later",
            new PolecatBookRoomLater(room, "Deferred"), correlationId, 202);

        result.Context.Response.Headers.Location.ToString().ShouldBe("/polecat/error-policies/rooms/book-later");
        tracked.Executed.MessagesOf<PolecatBookRoomLater>().ShouldHaveSingleItem();
        (await bookings(room)).ShouldBe(2);
        tracked.Sent.MessagesOf<PolecatRoomBookingConfirmed>().ShouldHaveSingleItem().Title.ShouldBe("Deferred");
    }
}

public record PolecatRoomBookingConfirmed(Guid Room, string Title);

public static class PolecatRoomBookingConfirmedHandler
{
    public static void Handle(PolecatRoomBookingConfirmed message)
    {
    }
}

public static class PolecatRoomBooking
{
    public static EventTagQuery Boundary(RoomId room) => EventTagQuery.For(room).AndEventsOfType<RoomOpened, RoomBooked>();

    public static OutgoingMessages Decide(IEventBoundary<RoomAvailability> boundary, RoomId room, string title)
    {
        if (boundary.Aggregate is not { } availability || availability.Booked >= availability.Sessions)
        {
            throw new InvalidOperationException("The room has no free session");
        }

        boundary.AppendOne(new RoomBooked(room, title));
        return [new PolecatRoomBookingConfirmed(room.Value, title)];
    }
}

public static class PolecatRetriedBookRoomEndpoint
{
    public static EventTagQuery Load(BookRoom command) => PolecatRoomBooking.Boundary(command.Room);

    [RetryNow(typeof(DcbConcurrencyException), 0)]
    [WolverinePost("/polecat/error-policies/rooms/book")]
    [EmptyResponse]
    public static OutgoingMessages Post(BookRoom command, [DcbModel] IEventBoundary<RoomAvailability> boundary)
        => PolecatRoomBooking.Decide(boundary, command.Room, command.Title);
}

public record PolecatBookRoomLater(RoomId Room, string Title);

[WolverineIgnore]
public static class PolecatBookRoomLaterEndpoint
{
    public static EventTagQuery Load(PolecatBookRoomLater command) => PolecatRoomBooking.Boundary(command.Room);

    // No retry: a lost race goes straight to the message handler
    [DeferToMessageOn(typeof(DcbConcurrencyException))]
    [WolverinePost("/polecat/error-policies/rooms/book-later")]
    [EmptyResponse]
    public static OutgoingMessages Post(PolecatBookRoomLater command, [DcbModel] IEventBoundary<RoomAvailability> boundary)
        => PolecatRoomBooking.Decide(boundary, command.Room, command.Title);
}

public static class PolecatBookRoomLaterHandler
{
    public static EventTagQuery Load(PolecatBookRoomLater command) => PolecatRoomBooking.Boundary(command.Room);

    public static OutgoingMessages Handle(PolecatBookRoomLater command, [DcbModel] IEventBoundary<RoomAvailability> boundary)
        => PolecatRoomBooking.Decide(boundary, command.Room, command.Title);
}
