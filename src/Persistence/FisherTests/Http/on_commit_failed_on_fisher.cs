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

// GH-6551. OnCommitFailed on Fisher, for an HTTP endpoint and a message handler: a lost DCB race fails the commit,
// the method compensates with what the chain created before the commit, and the failed unit of work's outbox sends
// nothing.
public class on_commit_failed_on_fisher : IAsyncLifetime
{
    private FisherTestDatabase theDatabase = null!;
    private IAlbaHost theHost = null!;

    private static readonly Type[] theEndpoints = [typeof(FisherCompensatedBookRoomEndpoint)];

    public async ValueTask InitializeAsync()
    {
        theDatabase = Servers.CreateDatabase("on_commit_failed");

        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType(typeof(FisherCompensatedBookRoomHandler))
                .IncludeType(typeof(FisherRoomBookingConfirmedHandler))
                .IncludeType(typeof(FisherRoomHoldReleasedHandler));
            opts.Discovery.IncludeAssembly(typeof(on_commit_failed_on_fisher).Assembly);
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
                q.Includes.WithCondition("A GH-6551 endpoint", type => theEndpoints.Contains(type));
                q.Excludes.WithCondition("Not a GH-6551 endpoint", type => !theEndpoints.Contains(type));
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
    public async Task an_endpoint_compensates_a_lost_dcb_race()
    {
        var room = await openRoom(5);
        var correlationId = Guid.NewGuid().ToString();
        using var armed = bookedElsewhere(correlationId, room, 1);

        var (tracked, result) = await post("/fisher/commit-failures/rooms/book",
            new FisherCompensatedBookRoom(room, "http"), correlationId, 409);

        (await result.ReadAsTextAsync()).ShouldContain("http-hold");
        tracked.Sent.MessagesOf<FisherRoomBookingConfirmed>().ShouldBeEmpty();
        tracked.Sent.MessagesOf<FisherRoomHoldReleased>().ShouldHaveSingleItem().Hold.ShouldBe("http-hold");
        (await bookings(room)).ShouldBe(1);
    }

    [Fact]
    public async Task a_message_handler_compensates_a_lost_dcb_race()
    {
        var room = await openRoom(5);
        var correlationId = Guid.NewGuid().ToString();
        using var armed = bookedElsewhere(correlationId, room, 1);

        var tracked = await theHost.TrackActivity()
            .Timeout(TimeSpan.FromSeconds(30))
            .WithCorrelationId(correlationId)
            .DoNotAssertOnExceptionsDetected()
            .InvokeMessageAndWaitAsync(new FisherCompensatedBookRoomMessage(room, "message"));

        tracked.Sent.MessagesOf<FisherRoomBookingConfirmed>().ShouldBeEmpty();
        tracked.Sent.MessagesOf<FisherRoomHoldReleased>().ShouldHaveSingleItem().Hold.ShouldBe("message-hold");
    }
}

public record FisherHold(string Id);

public record FisherRoomHoldReleased(string Hold);

public static class FisherRoomHoldReleasedHandler
{
    public static void Handle(FisherRoomHoldReleased message)
    {
    }
}

public record FisherCompensatedBookRoom(RoomId Room, string Title);

// [WolverineIgnore]: its own OnCommitFailed needs a transaction, so only the host built for it maps it
[WolverineIgnore]
public static class FisherCompensatedBookRoomEndpoint
{
    public static EventTagQuery Load(FisherCompensatedBookRoom command) => FisherRoomBooking.Boundary(command.Room);

    public static FisherHold Before(FisherCompensatedBookRoom command) => new(command.Title + "-hold");

    [WolverinePost("/fisher/commit-failures/rooms/book")]
    [EmptyResponse]
    public static OutgoingMessages Post(FisherCompensatedBookRoom command,
        [DcbModel] IEventBoundary<RoomAvailability> boundary, FisherHold hold)
        => FisherRoomBooking.Decide(boundary, command.Room, command.Title);

    public static (Microsoft.AspNetCore.Mvc.ProblemDetails, FisherRoomHoldReleased) OnCommitFailed(
        DcbConcurrencyException e, FisherHold hold)
        => (new Microsoft.AspNetCore.Mvc.ProblemDetails { Status = 409, Title = "Taken", Detail = hold.Id },
            new FisherRoomHoldReleased(hold.Id));
}

public record FisherCompensatedBookRoomMessage(RoomId Room, string Title);

public static class FisherCompensatedBookRoomHandler
{
    public static EventTagQuery Load(FisherCompensatedBookRoomMessage command) => FisherRoomBooking.Boundary(command.Room);

    public static FisherHold Before(FisherCompensatedBookRoomMessage command) => new(command.Title + "-hold");

    public static OutgoingMessages Handle(FisherCompensatedBookRoomMessage command,
        [DcbModel] IEventBoundary<RoomAvailability> boundary, FisherHold hold)
        => FisherRoomBooking.Decide(boundary, command.Room, command.Title);

    public static FisherRoomHoldReleased OnCommitFailed(DcbConcurrencyException e, FisherHold hold) => new(hold.Id);
}
