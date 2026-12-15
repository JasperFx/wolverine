using Alba;
using IntegrationTests;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Fisher;
using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;
using Wolverine.Http;
using Wolverine.Fisher;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Tracking;

namespace FisherTests.Dcb.ImpliedTags;

// GH-6573: a pure [DcbModel] handler can tag an event at decision time by returning it already wrapped and tagged
// (new RoomClosed(...).AsEvent().WithTag(room)), a sequence of such events, or null for "nothing to append". The
// returned IEvent goes through IEventBoundary.AppendOne, which keeps the tags the event carries instead of inferring
// them. Neither event type below has a property of a tag type, so an append that lost the explicit tag would fail
// rather than land untagged. The Fisher port of MartenTests.Dcb.ImpliedTags.dcb_explicitly_tagged_events_6573.
public class dcb_explicitly_tagged_events_6573 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;
    private FisherTestDatabase theDatabase = null!;

    public async ValueTask InitializeAsync()
    {
        theDatabase = Servers.CreateDatabase("dcb_explicit_tags");

        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType(typeof(CloseRoomHandler))
                .IncludeType(typeof(ServiceRoomHandler));
        });

        builder.Services.AddFisher(m =>
            {
                m.Connection(theDatabase.ConnectionString);
                m.AutoCreateSchemaObjects = AutoCreate.All;

                // No RegisterTagType<RoomId>(): discovered from the projection's identity
                m.Projections.Add<RoomScheduleProjection>(ProjectionLifecycle.Live);
            })
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine();

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not a GH-6573 endpoint", type => type != typeof(FisherCloseRoomEndpoint)));
        }));
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
        theDatabase.Dispose();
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

    private async Task<IReadOnlyList<IEvent>> taggedWith(RoomId room)
    {
        await using var session = theStore.LightweightSession();
        return await session.Events.QueryByTagsAsync(EventTagQuery.For(room), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_handler_returning_an_explicitly_tagged_event_appends_it_with_that_tag()
    {
        var room = await openRoom();

        await theHost.InvokeMessageAndWaitAsync(new CloseRoom(room, "Burst pipe", Close: true));

        var events = await taggedWith(room);
        events.Select(x => x.Data).OfType<RoomClosed>().ShouldHaveSingleItem().ShouldBe(new RoomClosed("Burst pipe"));
    }

    [Fact]
    public async Task a_handler_returning_a_null_tagged_event_appends_nothing()
    {
        var room = await openRoom();

        await theHost.InvokeMessageAndWaitAsync(new CloseRoom(room, "Burst pipe", Close: false));

        (await taggedWith(room)).Select(x => x.Data).OfType<RoomClosed>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_handler_returning_a_sequence_of_tagged_events_appends_each_with_its_tag()
    {
        var room = await openRoom();

        await theHost.InvokeMessageAndWaitAsync(new ServiceRoom(room, ["Vacuumed", "Restocked"]));

        var notes = (await taggedWith(room)).Select(x => x.Data).OfType<RoomServiced>().Select(x => x.Note).ToList();
        notes.ShouldBe(["Vacuumed", "Restocked"]);
    }

    [Fact]
    public async Task a_handler_returning_an_empty_sequence_appends_nothing()
    {
        var room = await openRoom();

        await theHost.InvokeMessageAndWaitAsync(new ServiceRoom(room, []));

        (await taggedWith(room)).Select(x => x.Data).OfType<RoomServiced>().ShouldBeEmpty();
    }

    [Fact]
    public async Task an_endpoint_returning_an_explicitly_tagged_event_appends_it_with_that_tag()
    {
        var room = await openRoom();

        await theHost.Scenario(x =>
        {
            x.Post.Json(new CloseRoom(room, "Lost key", Close: true)).ToUrl("/fisher/rooms/close");
            x.StatusCodeShouldBe(204);
        });

        (await taggedWith(room)).Select(x => x.Data).OfType<RoomClosed>().ShouldHaveSingleItem()
            .ShouldBe(new RoomClosed("Lost key"));
    }

    [Fact]
    public async Task an_endpoint_returning_a_null_tagged_event_appends_nothing()
    {
        var room = await openRoom();

        await theHost.Scenario(x =>
        {
            x.Post.Json(new CloseRoom(room, "Lost key", Close: false)).ToUrl("/fisher/rooms/close");
            x.StatusCodeShouldBe(204);
        });

        (await taggedWith(room)).Select(x => x.Data).OfType<RoomClosed>().ShouldBeEmpty();
    }
}


// Neither event names the room: the tag is decided by the handler, not read off the event
public record RoomClosed(string Reason);

public record RoomServiced(string Note);

public record CloseRoom(RoomId Room, string Reason, bool Close);

public static class CloseRoomHandler
{
    public static EventTagQuery Load(CloseRoom command)
        => EventTagQuery.For(command.Room).AndEventsOfType<RoomOpened, RoomBooked>();

    // A pure function: return the event already tagged, or null to append nothing
    public static IEvent? Handle(CloseRoom command, [DcbModel] RoomAvailability? room)
        => command.Close ? new RoomClosed(command.Reason).AsEvent().WithTag(command.Room) : null;
}

public record ServiceRoom(RoomId Room, string[] Notes);

public static class ServiceRoomHandler
{
    public static EventTagQuery Load(ServiceRoom command)
        => EventTagQuery.For(command.Room).AndEventsOfType<RoomOpened, RoomBooked>();

    // Or several, each with its own tags
    public static IEnumerable<IEvent> Handle(ServiceRoom command, [DcbModel] RoomAvailability? room)
        => command.Notes.Select(note => new RoomServiced(note).AsEvent().WithTag(command.Room));
}

public static class FisherCloseRoomEndpoint
{
    public static EventTagQuery Load(CloseRoom command)
        => EventTagQuery.For(command.Room).AndEventsOfType<RoomOpened, RoomBooked>();

    [WolverinePost("/fisher/rooms/close")]
    [EmptyResponse]
    public static IEvent? Post(CloseRoom command, [DcbModel] RoomAvailability? room)
        => command.Close ? new RoomClosed(command.Reason).AsEvent().WithTag(command.Room) : null;
}
