using Alba;
using IntegrationTests;
using JasperFx.Events.Projections;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Polecat;
using Polecat.AspNetCore;
using Shouldly;
using Wolverine;
using Wolverine.Http;
using Wolverine.Polecat;

namespace PolecatTests.Http;

/// <summary>
/// The host <see cref="streaming_endpoints_6581" /> shares across its tests: one per class rather than one per test. Every test stores documents of its own.
/// </summary>
public class StreamingEndpointsHost : IAsyncLifetime
{
    public IAlbaHost TheHost { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddPolecat(m =>
            {
                m.ConnectionString = Servers.SqlServerConnectionString;
                m.DatabaseSchemaName = "streaming_endpoints";
                m.Projections.Snapshot<PcStreamedTally>(SnapshotLifecycle.Inline);
            })
            .UseLightweightSessions()
            .IntegrateWithWolverine();

        builder.Services.AddWolverineHttp();

        // What Swashbuckle, NSwag and Microsoft.AspNetCore.OpenApi read the responses from
        builder.Services.AddEndpointsApiExplorer();

        TheHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not a GH-6581 endpoint",
                    type => type != typeof(PolecatStreamingEndpoints) &&
                            type != typeof(PolecatConditionalStreamingEndpoints)));
        }));

        await ((DocumentStore)TheHost.Services.GetRequiredService<IDocumentStore>()).Database
            .ApplyAllConfiguredChangesToDatabaseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await TheHost.DisposeAsync();
    }
}

// GH-6581: Polecat.AspNetCore's StreamOne<T>, StreamMany<T> and StreamAggregate<T> as Wolverine.HTTP endpoint return
// values: the response, the 404, the ETag and 304, [ConditionalRequest], and the OpenAPI description. The twin of
// Wolverine.Http.Tests.Marten.streaming_endpoints and FisherTests.Http.streaming_endpoints_6581.
public class streaming_endpoints_6581(StreamingEndpointsHost fixture) : IClassFixture<StreamingEndpointsHost>
{
    private readonly IAlbaHost theHost = fixture.TheHost;

    private IDocumentStore theStore => theHost.Services.GetRequiredService<IDocumentStore>();

    private async Task<PcStreamedInvoice> storeInvoice(bool approved = false)
    {
        var invoice = new PcStreamedInvoice { Id = Guid.NewGuid(), Approved = approved };
        await using var session = theStore.LightweightSession();
        session.Store(invoice);
        await session.SaveChangesAsync();
        return invoice;
    }

    private async Task<Guid> startTally(int bumps)
    {
        var id = Guid.NewGuid();
        await using var session = theStore.LightweightSession();
        session.Events.StartStream<PcStreamedTally>(id, new PcTallyStarted());
        for (var i = 0; i < bumps; i++) session.Events.Append(id, new PcTallyBumped());
        await session.SaveChangesAsync();
        return id;
    }

    // ───────────────────────── StreamOne<T> ─────────────────────────

    [Fact]
    public async Task stream_one_writes_the_document_as_json()
    {
        var invoice = await storeInvoice(approved: true);

        var result = await theHost.Scenario(x =>
        {
            x.Get.Url($"/pc-streaming/invoice/{invoice.Id}");
            x.StatusCodeShouldBe(200);
            x.ContentTypeShouldBe("application/json");
        });

        var body = await result.ReadAsJsonAsync<PcStreamedInvoice>();
        body!.Id.ShouldBe(invoice.Id);
        body.Approved.ShouldBeTrue();
        result.Context.Response.ContentLength.HasValue.ShouldBeTrue();
    }

    [Fact]
    public async Task stream_one_is_a_404_on_a_miss()
    {
        await theHost.Scenario(x =>
        {
            x.Get.Url($"/pc-streaming/invoice/{Guid.NewGuid()}");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task stream_one_honours_a_custom_status_and_content_type()
    {
        var invoice = await storeInvoice();

        await theHost.Scenario(x =>
        {
            x.Get.Url($"/pc-streaming/invoice/{invoice.Id}/custom");
            x.StatusCodeShouldBe(202);
            x.ContentTypeShouldBe("application/vnd.wolverine.invoice+json");
        });
    }

    [Fact]
    public async Task stream_one_writes_an_etag_and_answers_a_matching_if_none_match_with_a_304()
    {
        var invoice = await storeInvoice();

        var first = await theHost.Scenario(x => x.Get.Url($"/pc-streaming/invoice/{invoice.Id}"));
        var etag = first.Context.Response.Headers.ETag.ToString();
        etag.ShouldNotBeNullOrEmpty();

        var second = await theHost.Scenario(x =>
        {
            x.Get.Url($"/pc-streaming/invoice/{invoice.Id}");
            x.WithRequestHeader("If-None-Match", etag);
            x.StatusCodeShouldBe(304);
        });

        (await second.ReadAsTextAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task stream_one_without_an_etag()
    {
        var invoice = await storeInvoice();

        var result = await theHost.Scenario(x =>
        {
            x.Get.Url($"/pc-streaming/invoice/{invoice.Id}/no-etag");
            x.StatusCodeShouldBe(200);
        });

        result.Context.Response.Headers.ContainsKey("ETag").ShouldBeFalse();
    }

    // ───────────────────────── StreamMany<T> ─────────────────────────

    [Fact]
    public async Task stream_many_writes_a_json_array()
    {
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++) ids.Add((await storeInvoice(approved: true)).Id);

        var result = await theHost.Scenario(x =>
        {
            x.Get.Url("/pc-streaming/invoices/approved");
            x.ContentTypeShouldBe("application/json");
        });

        var body = await result.ReadAsJsonAsync<List<PcStreamedInvoice>>();
        foreach (var id in ids) body!.ShouldContain(x => x.Id == id);
    }

    [Fact]
    public async Task stream_many_with_no_match_is_an_empty_array_not_a_404()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url("/pc-streaming/invoices/none");
            x.StatusCodeShouldBe(200);
        });

        (await result.ReadAsTextAsync()).Trim().ShouldBe("[]");
    }

    // ───────────────────────── StreamAggregate<T> ─────────────────────────

    [Fact]
    public async Task stream_aggregate_writes_the_latest_aggregate()
    {
        var id = await startTally(2);

        var result = await theHost.Scenario(x =>
        {
            x.Get.Url($"/pc-streaming/tally/{id}");
            x.StatusCodeShouldBe(200);
        });

        var tally = await result.ReadAsJsonAsync<PcStreamedTally>();
        tally!.Id.ShouldBe(id);
        tally.Count.ShouldBe(2);
    }

    [Fact]
    public async Task stream_aggregate_is_a_404_for_an_unknown_stream()
    {
        await theHost.Scenario(x =>
        {
            x.Get.Url($"/pc-streaming/tally/{Guid.NewGuid()}");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task stream_aggregate_writes_the_stream_version_as_its_etag()
    {
        var id = await startTally(2);

        var first = await theHost.Scenario(x => x.Get.Url($"/pc-streaming/tally/{id}"));
        var etag = first.Context.Response.Headers.ETag.ToString();
        etag.ShouldBe("\"3\"");

        await theHost.Scenario(x =>
        {
            x.Get.Url($"/pc-streaming/tally/{id}");
            x.WithRequestHeader("If-None-Match", etag);
            x.StatusCodeShouldBe(304);
        });
    }

    // ───────────────────────── [ConditionalRequest] ─────────────────────────

    [Fact]
    public async Task conditional_request_leaves_the_etag_and_the_304_to_the_streaming_result()
    {
        var invoice = await storeInvoice();
        var id = await startTally(1);

        foreach (var url in new[] { $"/pc-streaming/conditional/invoice/{invoice.Id}", $"/pc-streaming/conditional/tally/{id}" })
        {
            var first = await theHost.Scenario(x => x.Get.Url(url));
            var etag = first.Context.Response.Headers.ETag.ToString();
            etag.ShouldNotBeNullOrEmpty();

            await theHost.Scenario(x =>
            {
                x.Get.Url(url);
                x.WithRequestHeader("If-None-Match", etag);
                x.StatusCodeShouldBe(304);
            });
        }
    }

    // ───────────────────────── OpenAPI ─────────────────────────

    [Theory]
    [InlineData("/pc-streaming/invoice/{id}", typeof(PcStreamedInvoice))]
    [InlineData("/pc-streaming/conditional/invoice/{id}", typeof(PcStreamedInvoice))]
    [InlineData("/pc-streaming/tally/{id}", typeof(PcStreamedTally))]
    [InlineData("/pc-streaming/conditional/tally/{id}", typeof(PcStreamedTally))]
    public void a_single_resource_is_described_with_its_type_a_304_and_a_404(string route, Type type)
    {
        var produces = metadataFor(route);
        produces.ShouldContain(x => x.StatusCode == 200 && x.Type == type && x.ContentTypes.Contains("application/json"));
        produces.Count(x => x.StatusCode == 304).ShouldBe(1);
        produces.ShouldContain(x => x.StatusCode == 404);

        var responses = apiDescriptionFor(route).SupportedResponseTypes;
        responses.ShouldContain(x => x.StatusCode == 200 && x.Type == type &&
                                     x.ApiResponseFormats.Any(f => f.MediaType == "application/json"));
        responses.ShouldContain(x => x.StatusCode == 304);
        responses.ShouldContain(x => x.StatusCode == 404);
    }

    [Fact]
    public void stream_many_is_described_as_a_list_of_the_document()
    {
        metadataFor("/pc-streaming/invoices/approved")
            .ShouldContain(x => x.StatusCode == 200 && x.Type == typeof(IReadOnlyList<PcStreamedInvoice>));

        apiDescriptionFor("/pc-streaming/invoices/approved").SupportedResponseTypes
            .ShouldContain(x => x.StatusCode == 200 && x.Type == typeof(IReadOnlyList<PcStreamedInvoice>));
    }

    // Polecat 6.2 (polecat#1228): the pagers describe their 200 as the envelope they write, not as object
    [Fact]
    public void the_pagers_are_described_as_their_page_envelopes()
    {
        metadataFor("/pc-streaming/invoices/paged")
            .ShouldContain(x => x.StatusCode == 200 && x.Type == typeof(PagedResult<PcStreamedInvoice>));
        apiDescriptionFor("/pc-streaming/invoices/paged").SupportedResponseTypes
            .ShouldContain(x => x.StatusCode == 200 && x.Type == typeof(PagedResult<PcStreamedInvoice>));

        metadataFor("/pc-streaming/invoices/by-cursor")
            .ShouldContain(x => x.StatusCode == 200 && x.Type == typeof(CursorPagedResult<PcStreamedInvoice>));
        apiDescriptionFor("/pc-streaming/invoices/by-cursor").SupportedResponseTypes
            .ShouldContain(x => x.StatusCode == 200 && x.Type == typeof(CursorPagedResult<PcStreamedInvoice>));
    }

    private IProducesResponseTypeMetadata[] metadataFor(string route)
    {
        return theHost.Services.GetServices<EndpointDataSource>()
            .SelectMany(x => x.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(x => x.RoutePattern.RawText == route)
            .Metadata.OfType<IProducesResponseTypeMetadata>()
            .ToArray();
    }

    private ApiDescription apiDescriptionFor(string route)
    {
        return theHost.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items.SelectMany(x => x.Items)
            .Single(x => "/" + x.RelativePath == route);
    }
}

public class PcStreamedInvoice
{
    public Guid Id { get; set; }
    public bool Approved { get; set; }
}

public class PcStreamedTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(PcTallyStarted e)
    {
    }

    public void Apply(PcTallyBumped e) => Count++;
}

public record PcTallyStarted;

public record PcTallyBumped;

public static class PolecatStreamingEndpoints
{
    // One document, 404 on a miss, with an ETag and a 304 for a matching If-None-Match
    [WolverineGet("/pc-streaming/invoice/{id}")]
    public static StreamOne<PcStreamedInvoice> GetInvoice(Guid id, IQuerySession session)
        => new(session.Query<PcStreamedInvoice>().Where(x => x.Id == id));

    // A JSON array, never a 404
    [WolverineGet("/pc-streaming/invoices/approved")]
    public static StreamMany<PcStreamedInvoice> GetApproved(IQuerySession session)
        => new(session.Query<PcStreamedInvoice>().Where(x => x.Approved));

    // An event sourced aggregate's latest state, 404 for an unknown stream, the stream version as its ETag
    [WolverineGet("/pc-streaming/tally/{id}")]
    public static StreamAggregate<PcStreamedTally> GetTally(Guid id, IQuerySession session)
        => new(session, id);

    [WolverineGet("/pc-streaming/invoice/{id}/no-etag")]
    public static StreamOne<PcStreamedInvoice> GetInvoiceWithoutETag(Guid id, IQuerySession session)
        => new(session.Query<PcStreamedInvoice>().Where(x => x.Id == id)) { EmitETag = false };

    [WolverineGet("/pc-streaming/invoice/{id}/custom")]
    public static StreamOne<PcStreamedInvoice> GetInvoiceAccepted(Guid id, IQuerySession session)
        => new(session.Query<PcStreamedInvoice>().Where(x => x.Id == id))
        {
            OnFoundStatus = StatusCodes.Status202Accepted,
            ContentType = "application/vnd.wolverine.invoice+json"
        };

    [WolverineGet("/pc-streaming/invoices/paged")]
    public static StreamPaged<PcStreamedInvoice> GetPaged(int pageNumber, int pageSize, IQuerySession session)
        => new(session.Query<PcStreamedInvoice>().OrderBy(x => x.Id), pageNumber, pageSize);

    [WolverineGet("/pc-streaming/invoices/by-cursor")]
    public static StreamPagedByCursor<PcStreamedInvoice> GetByCursor(string? cursor, int pageSize, IQuerySession session)
        => new(session.Query<PcStreamedInvoice>(), cursor, pageSize);

    [WolverineGet("/pc-streaming/invoices/none")]
    public static StreamMany<PcStreamedInvoice> GetNone(IQuerySession session)
        => new(session.Query<PcStreamedInvoice>().Where(x => x.Id == Guid.Empty));
}

// [ConditionalRequest] on endpoints whose streaming result already answers conditional requests itself
[ConditionalRequest]
public static class PolecatConditionalStreamingEndpoints
{
    [WolverineGet("/pc-streaming/conditional/invoice/{id}")]
    public static StreamOne<PcStreamedInvoice> GetInvoice(Guid id, IQuerySession session)
        => new(session.Query<PcStreamedInvoice>().Where(x => x.Id == id));

    [WolverineGet("/pc-streaming/conditional/tally/{id}")]
    public static StreamAggregate<PcStreamedTally> GetTally(Guid id, IQuerySession session)
        => new(session, id);
}
