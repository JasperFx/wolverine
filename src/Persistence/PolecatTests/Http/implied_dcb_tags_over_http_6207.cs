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
using Wolverine.Http;
using Wolverine.Http.Runtime;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Polecat;
using Wolverine.Tracking;

namespace PolecatTests.Http;

// GH-6207: a DCB endpoint over a tag type Polecat only discovered from a projection identity, with events tagged by
// [DcbTag] members alone. A concurrent, implicitly tagged append inside the boundary is a 409.
public class implied_dcb_tags_over_http_6207 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeAssembly(typeof(implied_dcb_tags_over_http_6207).Assembly);
        });

        builder.Services.AddPolecat(m =>
            {
                m.ConnectionString = Servers.SqlServerConnectionString;
                m.DatabaseSchemaName = "implied_dcb_tags_http";

                // No RegisterTagType<RoomId>(): discovered from the projection's identity
                m.Projections.Add<RoomScheduleProjection>(ProjectionLifecycle.Live);
            })
            .UseLightweightSessions()
            .IntegrateWithWolverine();

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            // The endpoint's event store session carries the request's correlation id
            opts.ApplyCorrelationIdHeaderToAllEndpoints = true;
            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not the GH-6207 endpoint", type => type != typeof(PolecatBookRoomEndpoint)));
        }));

        await ((DocumentStore)theHost.Services.GetRequiredService<IDocumentStore>()).Database
            .ApplyAllConfiguredChangesToDatabaseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    private IDocumentStore theStore => theHost.Services.GetRequiredService<IDocumentStore>();

    private async Task openRoom(RoomId room, int sessions)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(Guid.NewGuid(), new RoomOpened(room, sessions));
        await session.SaveChangesAsync();
    }

    [Fact]
    public async Task a_dcb_endpoint_decides_over_a_discovered_tag_type()
    {
        var room = new RoomId(Guid.NewGuid());
        await openRoom(room, 1);

        await theHost.Scenario(x =>
        {
            x.Post.Json(new BookRoom(room, "Event Modeling 101")).ToUrl("/polecat/rooms/book");
            x.StatusCodeShouldBe(204);
        });

        await using var session = theStore.QuerySession();
        var booked = await session.Events.QueryByTagsAsync(EventTagQuery.For(room).AndEventsOfType<RoomBooked>(),
            TestContext.Current.CancellationToken);
        booked.ShouldHaveSingleItem().Data.ShouldBe(new RoomBooked(room, "Event Modeling 101"));
    }

    [Fact]
    public async Task a_concurrent_implicitly_tagged_append_inside_the_boundary_is_a_409()
    {
        var room = new RoomId(Guid.NewGuid());
        await openRoom(room, 5);

        // Lands between the endpoint's read and its write, tagged by its [DcbTag] member alone
        var correlationId = Guid.NewGuid().ToString();
        using var armed = ConcurrentAppends.Arm(correlationId, async token =>
        {
            await using var concurrent = theStore.LightweightSession();
            concurrent.Events.Append(Guid.NewGuid(), new RoomBooked(room, "Booked elsewhere"));
            await concurrent.SaveChangesAsync(token);
        });

        IScenarioResult? result = null;
        var tracked = await theHost.TrackActivity()
            .WithCorrelationId(correlationId)
            .DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                result = await theHost.Scenario(x =>
                {
                    x.Post.Json(new BookRoom(room, "Event Modeling 101")).ToUrl("/polecat/rooms/book");
                    x.WithRequestHeader(RequestIdMiddleware.CorrelationIdHeaderKey, correlationId);
                    x.StatusCodeShouldBe(409);
                });
            }));

        tracked.ConcurrentAppends.ShouldHaveSingleItem();
        result.ShouldNotBeNull();
    }
}

public static class PolecatBookRoomEndpoint
{
    public static EventTagQuery Load(BookRoom command)
        => EventTagQuery.For(command.Room).AndEventsOfType<RoomOpened, RoomBooked>();

    [WolverinePost("/polecat/rooms/book")]
    [EmptyResponse]
    public static RoomBooked Post(BookRoom command, [DcbModel] RoomAvailability? room)
        => room is not null && room.Booked < room.Sessions
            ? new RoomBooked(command.Room, command.Title)
            : throw new InvalidOperationException("The room has no free session");
}
