using Alba;
using IntegrationTests;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Tracking;

namespace MartenTests.Dcb.ImpliedTags;

// GH-6371: the DCB twin of GH-4309. A [DcbModel] handler or endpoint that sometimes has nothing to append says so by
// returning a null event. Before the fix the generated code passed that null straight into IEventBoundary.AppendOne,
// which throws ArgumentNullException. Mirrored in PolecatTests and FisherTests.
public class dcb_null_single_event_6371 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType(typeof(MaybeBookRoomHandler));
        });

        builder.Services.AddMarten(m =>
            {
                m.Connection(Servers.PostgresConnectionString);
                m.DatabaseSchemaName = "dcb_null_single_event";
                m.DisableNpgsqlLogging = true;

                // No RegisterTagType<RoomId>(): discovered from the projection's identity
                m.Projections.Add<RoomScheduleProjection>(ProjectionLifecycle.Live);
            })
            .UseLightweightSessions()
            .IntegrateWithWolverine();

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not the GH-6371 endpoint", type => type != typeof(MartenMaybeBookRoomEndpoint)));
        }));

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    private IDocumentStore theStore => theHost.Services.GetRequiredService<IDocumentStore>();

    private async Task<RoomId> openRoom()
    {
        var room = new RoomId(Guid.NewGuid());
        await using var session = theStore.LightweightSession();
        session.Events.Append(Guid.NewGuid(), new RoomOpened(room, 3));
        await session.SaveChangesAsync();
        return room;
    }

    private async Task<IReadOnlyList<RoomBooked>> bookingsFor(RoomId room)
    {
        await using var session = theStore.LightweightSession();
        var events = await session.Events.QueryByTagsAsync(EventTagQuery.For(room).AndEventsOfType<RoomBooked>(),
            TestContext.Current.CancellationToken);
        return events.Select(x => x.Data).OfType<RoomBooked>().ToList();
    }

    [Fact]
    public async Task a_handler_returning_a_null_event_appends_nothing_and_does_not_throw()
    {
        var room = await openRoom();

        await theHost.InvokeMessageAndWaitAsync(new MaybeBookRoom(room, "Event Modeling 101", Book: false));

        (await bookingsFor(room)).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_handler_returning_an_event_still_appends_it()
    {
        var room = await openRoom();

        await theHost.InvokeMessageAndWaitAsync(new MaybeBookRoom(room, "Event Modeling 101", Book: true));

        (await bookingsFor(room)).ShouldHaveSingleItem().ShouldBe(new RoomBooked(room, "Event Modeling 101"));
    }

    [Fact]
    public async Task an_endpoint_returning_a_null_event_appends_nothing_and_does_not_throw()
    {
        var room = await openRoom();

        await theHost.Scenario(x =>
        {
            x.Post.Json(new MaybeBookRoom(room, "Event Modeling 101", Book: false)).ToUrl("/marten/rooms/maybe-book");
            x.StatusCodeShouldBe(204);
        });

        (await bookingsFor(room)).ShouldBeEmpty();
    }

    [Fact]
    public async Task an_endpoint_returning_an_event_still_appends_it()
    {
        var room = await openRoom();

        await theHost.Scenario(x =>
        {
            x.Post.Json(new MaybeBookRoom(room, "Event Modeling 101", Book: true)).ToUrl("/marten/rooms/maybe-book");
            x.StatusCodeShouldBe(204);
        });

        (await bookingsFor(room)).ShouldHaveSingleItem().ShouldBe(new RoomBooked(room, "Event Modeling 101"));
    }
}

public record MaybeBookRoom(RoomId Room, string Title, bool Book);

public static class MaybeBookRoomHandler
{
    public static EventTagQuery Load(MaybeBookRoom command)
        => EventTagQuery.For(command.Room).AndEventsOfType<RoomOpened, RoomBooked>();

    // Null means "nothing to append"
    public static RoomBooked? Handle(MaybeBookRoom command, [DcbModel] RoomAvailability? room)
        => command.Book ? new RoomBooked(command.Room, command.Title) : null;
}

public static class MartenMaybeBookRoomEndpoint
{
    public static EventTagQuery Load(MaybeBookRoom command)
        => EventTagQuery.For(command.Room).AndEventsOfType<RoomOpened, RoomBooked>();

    // Null means "nothing to append"
    [WolverinePost("/marten/rooms/maybe-book")]
    [EmptyResponse]
    public static RoomBooked? Post(MaybeBookRoom command, [DcbModel] RoomAvailability? room)
        => command.Book ? new RoomBooked(command.Room, command.Title) : null;
}
