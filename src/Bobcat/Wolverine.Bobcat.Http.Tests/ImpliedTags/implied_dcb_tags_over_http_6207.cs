using Alba;
using IntegrationTests;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events.Aggregation;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Http;
using Wolverine.Http.Runtime;
using Wolverine.Marten;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Tracking;

namespace Wolverine.Bobcat.Http.Tests.ImpliedTags;

// GH-6207: a DCB endpoint over a tag type Marten only discovered from a projection identity, with events tagged by
// [DcbTag] members alone -- no RegisterTagType, no WithTag. A concurrent, implicitly tagged append inside the
// boundary is a 409. Here rather than in Wolverine.Http.Tests, where most hosts map every endpoint in the assembly
// with no event store behind them. The handler side, and the Polecat and Fisher mirrors, are in MartenTests,
// PolecatTests and FisherTests under Dcb/ImpliedTags.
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

        builder.Services.AddMarten(m =>
            {
                m.Connection(Servers.PostgresConnectionString);
                m.DatabaseSchemaName = "implied_dcb_tags_http";
                m.DisableNpgsqlLogging = true;

                // No RegisterTagType<HttpRoomId>(): discovered from the projection's identity
                m.Projections.Add<HttpRoomScheduleProjection>(ProjectionLifecycle.Live);
            })
            .UseLightweightSessions()
            .IntegrateWithWolverine();

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            // The endpoint's event store session carries the request's correlation id
            opts.ApplyCorrelationIdHeaderToAllEndpoints = true;
            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not the GH-6207 endpoint", type => type != typeof(HttpBookRoomEndpoint)));
        }));

        await theHost.Services.GetRequiredService<IDocumentStore>().Storage.ApplyAllConfiguredChangesToDatabaseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    private IDocumentStore theStore => theHost.Services.GetRequiredService<IDocumentStore>();

    private async Task openRoom(HttpRoomId room, int sessions)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(Guid.NewGuid(), new HttpRoomOpened(room, sessions));
        await session.SaveChangesAsync();
    }

    [Fact]
    public async Task a_dcb_endpoint_decides_over_a_discovered_tag_type()
    {
        var room = new HttpRoomId(Guid.NewGuid());
        await openRoom(room, 1);

        await theHost.Scenario(x =>
        {
            x.Post.Json(new HttpBookRoom(room, "Event Modeling 101")).ToUrl("/marten/rooms/book");
            x.StatusCodeShouldBe(204);
        });

        await using var session = theStore.QuerySession();
        var booked = await session.Events.QueryByTagsAsync(EventTagQuery.For(room).AndEventsOfType<HttpRoomBooked>(),
            TestContext.Current.CancellationToken);
        booked.ShouldHaveSingleItem().Data.ShouldBe(new HttpRoomBooked(room, "Event Modeling 101"));
    }

    [Fact]
    public async Task a_concurrent_implicitly_tagged_append_inside_the_boundary_is_a_409()
    {
        var room = new HttpRoomId(Guid.NewGuid());
        await openRoom(room, 5);

        // Lands between the endpoint's read and its write, tagged by its [DcbTag] member alone
        var correlationId = Guid.NewGuid().ToString();
        using var armed = ConcurrentAppends.Arm(correlationId, async token =>
        {
            await using var concurrent = theStore.LightweightSession();
            concurrent.Events.Append(Guid.NewGuid(), new HttpRoomBooked(room, "Booked elsewhere"));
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
                    x.Post.Json(new HttpBookRoom(room, "Event Modeling 101")).ToUrl("/marten/rooms/book");
                    x.WithRequestHeader(RequestIdMiddleware.CorrelationIdHeaderKey, correlationId);
                    x.StatusCodeShouldBe(409);
                });
            }));

        tracked.ConcurrentAppends.ShouldHaveSingleItem();
        result.ShouldNotBeNull();
    }
}

#region sample_marten_implied_dcb_tags_http_endpoint

public readonly record struct HttpRoomId(Guid Value);

public record HttpRoomOpened([property: DcbTag] HttpRoomId Room, int Sessions);

public record HttpRoomBooked([property: DcbTag] HttpRoomId Room, string Title);

public class HttpRoomSchedule
{
    public HttpRoomId Id { get; set; }
    public int Sessions { get; set; }

    public void Apply(HttpRoomOpened e) => Sessions = e.Sessions;
}

// Its identity makes HttpRoomId a tag type, with no RegisterTagType
public partial class HttpRoomScheduleProjection : SingleStreamProjection<HttpRoomSchedule, HttpRoomId>;

[BoundaryAggregate]
public partial class HttpRoomAvailability
{
    public int Sessions { get; private set; }
    public int Booked { get; private set; }

    public void Apply(HttpRoomOpened e) => Sessions = e.Sessions;
    public void Apply(HttpRoomBooked e) => Booked++;
}

public record HttpBookRoom(HttpRoomId Room, string Title);

public static class HttpBookRoomEndpoint
{
    public static EventTagQuery Load(HttpBookRoom command)
        => EventTagQuery.For(command.Room).AndEventsOfType<HttpRoomOpened, HttpRoomBooked>();

    // The HttpRoomBooked it returns is tagged by its [DcbTag] member. A DcbConcurrencyException on the save
    // is a 409 ProblemDetails
    [WolverinePost("/marten/rooms/book")]
    [EmptyResponse]
    public static HttpRoomBooked Post(HttpBookRoom command, [DcbModel] HttpRoomAvailability? room)
        => room is not null && room.Booked < room.Sessions
            ? new HttpRoomBooked(command.Room, command.Title)
            : throw new InvalidOperationException("The room has no free session");
}

#endregion
