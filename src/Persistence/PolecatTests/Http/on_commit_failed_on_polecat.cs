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

// GH-6551. OnCommitFailed on Polecat, for an HTTP endpoint and a message handler: a lost DCB race fails the commit,
// the method compensates with what the chain created before the commit, and the failed unit of work's outbox sends
// nothing.
public class on_commit_failed_on_polecat : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    private static readonly Type[] theEndpoints = [typeof(PolecatCompensatedBookRoomEndpoint)];

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType(typeof(PolecatCompensatedBookRoomHandler))
                .IncludeType(typeof(PolecatRoomBookingConfirmedHandler))
                .IncludeType(typeof(PolecatRoomHoldReleasedHandler));
            opts.Discovery.IncludeAssembly(typeof(on_commit_failed_on_polecat).Assembly);
            opts.Policies.AutoApplyTransactions();
            opts.Policies.UseDurableLocalQueues();
        });

        builder.Services.AddPolecat(m =>
            {
                m.ConnectionString = Servers.SqlServerConnectionString;
                m.DatabaseSchemaName = "on_commit_failed";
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
                q.Includes.WithCondition("A GH-6551 endpoint", type => theEndpoints.Contains(type));
                q.Excludes.WithCondition("Not a GH-6551 endpoint", type => !theEndpoints.Contains(type));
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
    public async Task an_endpoint_compensates_a_lost_dcb_race()
    {
        var room = await openRoom(5);
        var correlationId = Guid.NewGuid().ToString();
        using var armed = bookedElsewhere(correlationId, room, 1);

        var (tracked, result) = await post("/polecat/commit-failures/rooms/book",
            new PolecatCompensatedBookRoom(room, "http"), correlationId, 409);

        (await result.ReadAsTextAsync()).ShouldContain("http-hold");
        tracked.Sent.MessagesOf<PolecatRoomBookingConfirmed>().ShouldBeEmpty();
        tracked.Sent.MessagesOf<PolecatRoomHoldReleased>().ShouldHaveSingleItem().Hold.ShouldBe("http-hold");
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
            .InvokeMessageAndWaitAsync(new PolecatCompensatedBookRoomMessage(room, "message"));

        tracked.Sent.MessagesOf<PolecatRoomBookingConfirmed>().ShouldBeEmpty();
        tracked.Sent.MessagesOf<PolecatRoomHoldReleased>().ShouldHaveSingleItem().Hold.ShouldBe("message-hold");
    }
}

public record PolecatHold(string Id);

public record PolecatRoomHoldReleased(string Hold);

public static class PolecatRoomHoldReleasedHandler
{
    public static void Handle(PolecatRoomHoldReleased message)
    {
    }
}

public record PolecatCompensatedBookRoom(RoomId Room, string Title);

// [WolverineIgnore]: its own OnCommitFailed needs a transaction, so only the host built for it maps it
[WolverineIgnore]
public static class PolecatCompensatedBookRoomEndpoint
{
    public static EventTagQuery Load(PolecatCompensatedBookRoom command) => PolecatRoomBooking.Boundary(command.Room);

    public static PolecatHold Before(PolecatCompensatedBookRoom command) => new(command.Title + "-hold");

    [WolverinePost("/polecat/commit-failures/rooms/book")]
    [EmptyResponse]
    public static OutgoingMessages Post(PolecatCompensatedBookRoom command,
        [DcbModel] IEventBoundary<RoomAvailability> boundary, PolecatHold hold)
        => PolecatRoomBooking.Decide(boundary, command.Room, command.Title);

    public static (Microsoft.AspNetCore.Mvc.ProblemDetails, PolecatRoomHoldReleased) OnCommitFailed(
        DcbConcurrencyException e, PolecatHold hold)
        => (new Microsoft.AspNetCore.Mvc.ProblemDetails { Status = 409, Title = "Taken", Detail = hold.Id },
            new PolecatRoomHoldReleased(hold.Id));
}

public record PolecatCompensatedBookRoomMessage(RoomId Room, string Title);

public static class PolecatCompensatedBookRoomHandler
{
    public static EventTagQuery Load(PolecatCompensatedBookRoomMessage command) => PolecatRoomBooking.Boundary(command.Room);

    public static PolecatHold Before(PolecatCompensatedBookRoomMessage command) => new(command.Title + "-hold");

    public static OutgoingMessages Handle(PolecatCompensatedBookRoomMessage command,
        [DcbModel] IEventBoundary<RoomAvailability> boundary, PolecatHold hold)
        => PolecatRoomBooking.Decide(boundary, command.Room, command.Title);

    public static PolecatRoomHoldReleased OnCommitFailed(DcbConcurrencyException e, PolecatHold hold) => new(hold.Id);
}
