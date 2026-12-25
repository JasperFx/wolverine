using Alba;
using IntegrationTests;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;

namespace MartenTests.Dcb.ImpliedTags;

// GH-6574: [ReadDcbModel] reads a DCB model with AggregateByTagsAsync (and the matching events with QueryByTagsAsync)
// for a GET endpoint or a query handler: no boundary opened for writing, no transaction, and a 404 when no event
// matches. Mirrored in PolecatTests and FisherTests.
/// <summary>
/// The host <see cref="read_dcb_model_6574" /> shares across its tests: one per class rather than one per test. Every
/// test opens rooms of its own, and the one counted handler is zeroed by the test that counts it.
/// </summary>
public class ReadDcbModelHost : IAsyncLifetime
{
    public IAlbaHost TheHost { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType(typeof(RoomAvailabilityQueryHandler))
                .IncludeType(typeof(MaybeRoomAvailabilityQueryHandler))
                .IncludeType(typeof(RoomHistoryQueryHandler));
        });

        builder.Services.AddMarten(m =>
            {
                m.Connection(Servers.PostgresConnectionString);
                m.DatabaseSchemaName = "read_dcb_model";
                m.DisableNpgsqlLogging = true;

                // No RegisterTagType<RoomId>(): discovered from the projection's identity
                m.Projections.Add<RoomScheduleProjection>(ProjectionLifecycle.Live);
            })
            .UseLightweightSessions()
            .IntegrateWithWolverine();

        builder.Services.AddWolverineHttp();

        TheHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not a GH-6574 endpoint",
                    type => type != typeof(MartenRoomAvailabilityEndpoint) && type != typeof(MartenRoomHistoryEndpoint)));
        }));

        await TheHost.Services.GetRequiredService<IDocumentStore>().Storage.ApplyAllConfiguredChangesToDatabaseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await TheHost.DisposeAsync();
    }
}

public class read_dcb_model_6574(ReadDcbModelHost fixture) : IClassFixture<ReadDcbModelHost>
{
    private readonly IAlbaHost theHost = fixture.TheHost;

    private IDocumentStore theStore => theHost.Services.GetRequiredService<IDocumentStore>();

    private async Task<RoomId> openRoom(int sessions, int bookings)
    {
        var room = new RoomId(Guid.NewGuid());
        await using var session = theStore.LightweightSession();
        session.Events.Append(Guid.NewGuid(), new RoomOpened(room, sessions));
        for (var i = 0; i < bookings; i++)
        {
            session.Events.Append(Guid.NewGuid(), new RoomBooked(room, "Session " + i));
        }

        await session.SaveChangesAsync();
        return room;
    }

    [Fact]
    public async Task a_query_handler_reads_the_model()
    {
        var room = await openRoom(3, 2);

        var view = await theHost.MessageBus().InvokeAsync<RoomAvailabilityView>(new GetRoomAvailability(room),
            TestContext.Current.CancellationToken);

        view.ShouldBe(new RoomAvailabilityView(3, 2, 1));
    }

    [Fact]
    public async Task a_query_handler_with_a_required_model_stops_when_nothing_matches()
    {
        RoomAvailabilityQueryHandler.Handled = 0;

        await theHost.InvokeMessageAndWaitAsync(new GetRoomAvailability(new RoomId(Guid.NewGuid())));

        RoomAvailabilityQueryHandler.Handled.ShouldBe(0);
    }

    [Fact]
    public async Task a_nullable_model_is_handed_over_as_null_when_nothing_matches()
    {
        var view = await theHost.MessageBus().InvokeAsync<RoomAvailabilityView>(
            new GetMaybeRoomAvailability(new RoomId(Guid.NewGuid())), TestContext.Current.CancellationToken);

        view.ShouldBe(new RoomAvailabilityView(0, 0, 0));
    }

    [Fact]
    public async Task a_query_handler_takes_the_matching_events()
    {
        var room = await openRoom(3, 2);

        var history = await theHost.MessageBus().InvokeAsync<RoomHistory>(new GetRoomHistory(room),
            TestContext.Current.CancellationToken);

        history.ShouldBe(new RoomHistory(3, 1));
    }

    [Fact]
    public void a_query_handler_opens_no_transaction_and_no_boundary()
    {
        var chain = theHost.Services.GetRequiredService<HandlerGraph>().ChainFor<GetRoomAvailability>()!;

        chain.IsTransactional.ShouldBeFalse();
        chain.Middleware.ShouldNotContain(x => x.GetType().Name == "LoadBoundaryFrame");
    }

    [Fact]
    public async Task a_get_endpoint_reads_the_model()
    {
        var room = await openRoom(4, 1);

        var result = await theHost.Scenario(x =>
        {
            x.Get.Url($"/marten/rooms/{room.Value}/availability");
            x.StatusCodeShouldBeOk();
        });

        (await result.ReadAsJsonAsync<RoomAvailabilityView>()).ShouldBe(new RoomAvailabilityView(4, 1, 3));
    }

    [Fact]
    public async Task a_get_endpoint_is_a_404_when_nothing_matches()
    {
        await theHost.Scenario(x =>
        {
            x.Get.Url($"/marten/rooms/{Guid.NewGuid()}/availability");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task a_get_endpoint_takes_the_model_and_the_events()
    {
        var room = await openRoom(2, 2);

        var result = await theHost.Scenario(x => x.Get.Url($"/marten/rooms/{room.Value}/history"));

        (await result.ReadAsJsonAsync<RoomHistory>()).ShouldBe(new RoomHistory(3, 0));
    }

    [Fact]
    public async Task the_generated_code_reads_without_a_boundary_or_a_transaction()
    {
        var room = await openRoom(1, 0);
        await theHost.Scenario(x => x.Get.Url($"/marten/rooms/{room.Value}/history"));

        var chain = endpointFor("/marten/rooms/{roomId}/history").Metadata.GetMetadata<HttpChain>().ShouldNotBeNull();

        chain.IsTransactional.ShouldBeFalse();

        var code = chain.SourceCode.ShouldNotBeNull();
        // GH-6729: the model and the events are two reads, so they share one batched query
        code.Split("CreateBatchQuery()").Length.ShouldBe(2);
        code.ShouldContain("AggregateByTags<");
        code.ShouldContain("QueryByTags(");
        code.ShouldNotContain("AggregateByTagsAsync<");
        code.ShouldNotContain("QueryByTagsAsync(");
        code.ShouldNotContain("FetchForWritingByTags");
        code.ShouldNotContain("SaveChangesAsync");
    }

    [Fact]
    public void open_api_describes_the_model_response_and_the_404()
    {
        var produces = metadataFor("/marten/rooms/{roomId}/availability");

        produces.ShouldContain(x => x.StatusCode == 200 && x.Type == typeof(RoomAvailabilityView));
        produces.ShouldContain(x => x.StatusCode == 404);
    }

    [Fact]
    public void open_api_describes_the_response_of_an_endpoint_reading_the_events()
    {
        var produces = metadataFor("/marten/rooms/{roomId}/history");

        produces.ShouldContain(x => x.StatusCode == 200 && x.Type == typeof(RoomHistory));
    }

    private IProducesResponseTypeMetadata[] metadataFor(string pattern)
    {
        return endpointFor(pattern).Metadata.OfType<IProducesResponseTypeMetadata>().ToArray();
    }

    private RouteEndpoint endpointFor(string pattern)
    {
        return theHost.Services.GetServices<EndpointDataSource>()
            .SelectMany(x => x.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(x => x.RoutePattern.RawText == pattern);
    }
}

public record RoomAvailabilityView(int Sessions, int Booked, int Free);

public record RoomHistory(int Events, int Free);

public record GetRoomAvailability(RoomId Room);

public record GetMaybeRoomAvailability(RoomId Room);

public record GetRoomHistory(RoomId Room);

#region sample_read_dcb_model_query_handler

public static class RoomAvailabilityQueryHandler
{
    public static int Handled;

    public static EventTagQuery Load(GetRoomAvailability query)
        => EventTagQuery.For(query.Room).AndEventsOfType<RoomOpened, RoomBooked>();

    // A synchronous pure function of the model. No match stops the handler, as a required [ReadModel] does
    public static RoomAvailabilityView Handle(GetRoomAvailability query, [ReadDcbModel] RoomAvailability room)
    {
        Handled++;
        return new RoomAvailabilityView(room.Sessions, room.Booked, room.Sessions - room.Booked);
    }
}

#endregion

public static class MaybeRoomAvailabilityQueryHandler
{
    public static EventTagQuery Load(GetMaybeRoomAvailability query)
        => EventTagQuery.For(query.Room).AndEventsOfType<RoomOpened, RoomBooked>();

    // Nullable, so not required: the handler decides what no match means
    public static RoomAvailabilityView Handle(GetMaybeRoomAvailability query, [ReadDcbModel] RoomAvailability? room)
        => room is null
            ? new RoomAvailabilityView(0, 0, 0)
            : new RoomAvailabilityView(room.Sessions, room.Booked, room.Sessions - room.Booked);
}

public static class RoomHistoryQueryHandler
{
    public static EventTagQuery Load(GetRoomHistory query)
        => EventTagQuery.For(query.Room).AndEventsOfType<RoomOpened, RoomBooked>();

    // The matching events themselves, beside the model
    public static RoomHistory Handle(GetRoomHistory query, [ReadDcbModel] IReadOnlyList<IEvent> events,
        [ReadDcbModel] RoomAvailability? room)
        => new(events.Count, room is null ? 0 : room.Sessions - room.Booked);
}

#region sample_read_dcb_model_get_endpoint

public static class MartenRoomAvailabilityEndpoint
{
    public static EventTagQuery Load(Guid roomId)
        => EventTagQuery.For(new RoomId(roomId)).AndEventsOfType<RoomOpened, RoomBooked>();

    // No session, no async: the read happens before this runs, and no match is a 404
    [WolverineGet("/marten/rooms/{roomId}/availability")]
    public static RoomAvailabilityView Get(Guid roomId, [ReadDcbModel] RoomAvailability room)
        => new(room.Sessions, room.Booked, room.Sessions - room.Booked);
}

#endregion

public static class MartenRoomHistoryEndpoint
{
    public static EventTagQuery Load(Guid roomId)
        => EventTagQuery.For(new RoomId(roomId)).AndEventsOfType<RoomOpened, RoomBooked>();

    [WolverineGet("/marten/rooms/{roomId}/history")]
    public static RoomHistory Get(Guid roomId, [ReadDcbModel] IReadOnlyList<IEvent> events,
        [ReadDcbModel] RoomAvailability? room)
        => new(events.Count, room is null ? 0 : room.Sessions - room.Booked);
}
