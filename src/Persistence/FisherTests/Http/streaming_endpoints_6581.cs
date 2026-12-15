using Alba;
using IntegrationTests;
using JasperFx.Events.Projections;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Fisher;
using Fisher.AspNetCore;
using Fisher.Attributes;
using JasperFx;
using Shouldly;
using Wolverine;
using Wolverine.Http;
using Wolverine.Fisher;

namespace FisherTests.Http;

// GH-6581: Fisher.AspNetCore's StreamOne<T>, StreamMany<T> and StreamAggregate<T> as Wolverine.HTTP endpoint return
// values: the response, the 404, the ETag and 304, [ConditionalRequest], and the OpenAPI description. The twin of
// Wolverine.Http.Tests.Marten.streaming_endpoints and PolecatTests.Http.streaming_endpoints_6581.
public class streaming_endpoints_6581 : IAsyncLifetime
{
    private FisherTestDatabase theDatabase = null!;
    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theDatabase = Servers.CreateDatabase("streaming_endpoints");

        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddFisher(m =>
            {
                m.Connection(theDatabase.ConnectionString);
                m.AutoCreateSchemaObjects = AutoCreate.All;
                m.Projections.Snapshot<FiStreamedTally>(SnapshotLifecycle.Inline);
            })
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine();

        builder.Services.AddWolverineHttp();

        // What Swashbuckle, NSwag and Microsoft.AspNetCore.OpenApi read the responses from
        builder.Services.AddEndpointsApiExplorer();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not a GH-6581 endpoint",
                    type => type != typeof(FisherStreamingEndpoints) &&
                            type != typeof(FisherConditionalStreamingEndpoints)));
        }));
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
        theDatabase.Dispose();
    }

    private IDocumentStore theStore => theHost.Services.GetRequiredService<IDocumentStore>();

    private async Task<FiStreamedInvoice> storeInvoice(bool approved = false)
    {
        var invoice = new FiStreamedInvoice { Id = Guid.NewGuid(), Approved = approved };
        await using var session = theStore.LightweightSession();
        session.Store(invoice);
        await session.SaveChangesAsync();
        return invoice;
    }

    private async Task<Guid> startTally(int bumps)
    {
        var id = Guid.NewGuid();
        await using var session = theStore.LightweightSession();
        session.Events.StartStream<FiStreamedTally>(id, new FiTallyStarted());
        for (var i = 0; i < bumps; i++) session.Events.Append(id, new FiTallyBumped());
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
            x.Get.Url($"/fi-streaming/invoice/{invoice.Id}");
            x.StatusCodeShouldBe(200);
            x.ContentTypeShouldBe("application/json");
        });

        var body = await result.ReadAsJsonAsync<FiStreamedInvoice>();
        body!.Id.ShouldBe(invoice.Id);
        body.Approved.ShouldBeTrue();
        result.Context.Response.ContentLength.HasValue.ShouldBeTrue();
    }

    [Fact]
    public async Task stream_one_is_a_404_on_a_miss()
    {
        await theHost.Scenario(x =>
        {
            x.Get.Url($"/fi-streaming/invoice/{Guid.NewGuid()}");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task stream_one_honours_a_custom_status_and_content_type()
    {
        var invoice = await storeInvoice();

        await theHost.Scenario(x =>
        {
            x.Get.Url($"/fi-streaming/invoice/{invoice.Id}/custom");
            x.StatusCodeShouldBe(202);
            x.ContentTypeShouldBe("application/vnd.wolverine.invoice+json");
        });
    }

    [Fact]
    public async Task stream_one_writes_an_etag_and_answers_a_matching_if_none_match_with_a_304()
    {
        var invoice = await storeInvoice();

        var first = await theHost.Scenario(x => x.Get.Url($"/fi-streaming/invoice/{invoice.Id}"));
        var etag = first.Context.Response.Headers.ETag.ToString();
        etag.ShouldNotBeNullOrEmpty();

        var second = await theHost.Scenario(x =>
        {
            x.Get.Url($"/fi-streaming/invoice/{invoice.Id}");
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
            x.Get.Url($"/fi-streaming/invoice/{invoice.Id}/no-etag");
            x.StatusCodeShouldBe(200);
        });

        result.Context.Response.Headers.ContainsKey("ETag").ShouldBeFalse();
    }

    // Fisher 2.1 (fisher#769): a document type with no version is served without an ETag; Fisher 2.0 answered it with a 500
    [Fact]
    public async Task stream_one_serves_an_unversioned_document_without_an_etag()
    {
        var note = new FiUnversionedNote { Id = Guid.NewGuid(), Text = "hello" };
        await using (var session = theStore.LightweightSession())
        {
            session.Store(note);
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var result = await theHost.Scenario(x =>
        {
            x.Get.Url($"/fi-streaming/note/{note.Id}");
            x.StatusCodeShouldBe(200);
        });

        result.Context.Response.Headers.ContainsKey("ETag").ShouldBeFalse();
        (await result.ReadAsJsonAsync<FiUnversionedNote>())!.Text.ShouldBe("hello");
    }

    // ───────────────────────── StreamPaged<T> ─────────────────────────

    // Fisher 2.1 (fisher#769): the page is Marten's PagedResult<T> envelope, not a bare array, and the total is still
    // sent in x-total-count
    [Fact]
    public async Task stream_paged_writes_the_paged_envelope()
    {
        for (var i = 0; i < 3; i++) await storeInvoice(approved: true);

        var result = await theHost.Scenario(x =>
        {
            x.Get.Url("/fi-streaming/invoices/paged?pageNumber=1&pageSize=2");
            x.StatusCodeShouldBe(200);
            x.ContentTypeShouldBe("application/json");
        });

        var page = await result.ReadAsJsonAsync<PagedResult<FiStreamedInvoice>>();
        page!.PageNumber.ShouldBe(1);
        page.PageSize.ShouldBe(2);
        page.Items.Length.ShouldBe(2);
        page.TotalItemCount.ShouldBeGreaterThanOrEqualTo(3);
        result.Context.Response.Headers[StreamPaged<FiStreamedInvoice>.TotalCountHeader].ToString()
            .ShouldBe(page.TotalItemCount.ToString());
    }

    [Fact]
    public void stream_paged_is_described_as_the_paged_envelope()
    {
        metadataFor("/fi-streaming/invoices/paged")
            .ShouldContain(x => x.StatusCode == 200 && x.Type == typeof(PagedResult<FiStreamedInvoice>));

        apiDescriptionFor("/fi-streaming/invoices/paged").SupportedResponseTypes
            .ShouldContain(x => x.StatusCode == 200 && x.Type == typeof(PagedResult<FiStreamedInvoice>));
    }

    // ───────────────────────── StreamMany<T> ─────────────────────────

    [Fact]
    public async Task stream_many_writes_a_json_array()
    {
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++) ids.Add((await storeInvoice(approved: true)).Id);

        var result = await theHost.Scenario(x =>
        {
            x.Get.Url("/fi-streaming/invoices/approved");
            x.ContentTypeShouldBe("application/json");
        });

        var body = await result.ReadAsJsonAsync<List<FiStreamedInvoice>>();
        foreach (var id in ids) body!.ShouldContain(x => x.Id == id);
    }

    [Fact]
    public async Task stream_many_with_no_match_is_an_empty_array_not_a_404()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url("/fi-streaming/invoices/none");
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
            x.Get.Url($"/fi-streaming/tally/{id}");
            x.StatusCodeShouldBe(200);
        });

        var tally = await result.ReadAsJsonAsync<FiStreamedTally>();
        tally!.Id.ShouldBe(id);
        tally.Count.ShouldBe(2);
    }

    [Fact]
    public async Task stream_aggregate_is_a_404_for_an_unknown_stream()
    {
        await theHost.Scenario(x =>
        {
            x.Get.Url($"/fi-streaming/tally/{Guid.NewGuid()}");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task stream_aggregate_writes_the_stream_version_as_its_etag()
    {
        var id = await startTally(2);

        var first = await theHost.Scenario(x => x.Get.Url($"/fi-streaming/tally/{id}"));
        var etag = first.Context.Response.Headers.ETag.ToString();
        etag.ShouldBe("\"3\"");

        await theHost.Scenario(x =>
        {
            x.Get.Url($"/fi-streaming/tally/{id}");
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

        foreach (var url in new[] { $"/fi-streaming/conditional/invoice/{invoice.Id}", $"/fi-streaming/conditional/tally/{id}" })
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
    [InlineData("/fi-streaming/invoice/{id}", typeof(FiStreamedInvoice))]
    [InlineData("/fi-streaming/conditional/invoice/{id}", typeof(FiStreamedInvoice))]
    [InlineData("/fi-streaming/tally/{id}", typeof(FiStreamedTally))]
    [InlineData("/fi-streaming/conditional/tally/{id}", typeof(FiStreamedTally))]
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
        metadataFor("/fi-streaming/invoices/approved")
            .ShouldContain(x => x.StatusCode == 200 && x.Type == typeof(IReadOnlyList<FiStreamedInvoice>));

        apiDescriptionFor("/fi-streaming/invoices/approved").SupportedResponseTypes
            .ShouldContain(x => x.StatusCode == 200 && x.Type == typeof(IReadOnlyList<FiStreamedInvoice>));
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

// Fisher's StreamOne<T> takes its ETag from the document's version, which a type only has with optimistic concurrency
[UseOptimisticConcurrency]
public class FiStreamedInvoice
{
    public Guid Id { get; set; }
    public bool Approved { get; set; }
}

// No UseOptimisticConcurrency: a document with no version, which Fisher 2.1's StreamOne<T> serves without an ETag
public class FiUnversionedNote
{
    public Guid Id { get; set; }
    public string Text { get; set; } = "";
}

public class FiStreamedTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(FiTallyStarted e)
    {
    }

    public void Apply(FiTallyBumped e) => Count++;
}

public record FiTallyStarted;

public record FiTallyBumped;

public static class FisherStreamingEndpoints
{
    // One document, 404 on a miss, with an ETag and a 304 for a matching If-None-Match
    [WolverineGet("/fi-streaming/invoice/{id}")]
    public static StreamOne<FiStreamedInvoice> GetInvoice(Guid id, IQuerySession session)
        => new(session.Query<FiStreamedInvoice>().Where(x => x.Id == id));

    // A JSON array, never a 404
    [WolverineGet("/fi-streaming/invoices/approved")]
    public static StreamMany<FiStreamedInvoice> GetApproved(IQuerySession session)
        => new(session.Query<FiStreamedInvoice>().Where(x => x.Approved));

    // An event sourced aggregate's latest state, 404 for an unknown stream, the stream version as its ETag
    [WolverineGet("/fi-streaming/tally/{id}")]
    public static StreamAggregate<FiStreamedTally> GetTally(Guid id, IQuerySession session)
        => new(session, id);

    [WolverineGet("/fi-streaming/invoice/{id}/no-etag")]
    public static StreamOne<FiStreamedInvoice> GetInvoiceWithoutETag(Guid id, IQuerySession session)
        => new(session.Query<FiStreamedInvoice>().Where(x => x.Id == id)) { EmitETag = false };

    [WolverineGet("/fi-streaming/invoice/{id}/custom")]
    public static StreamOne<FiStreamedInvoice> GetInvoiceAccepted(Guid id, IQuerySession session)
        => new(session.Query<FiStreamedInvoice>().Where(x => x.Id == id))
        {
            OnFoundStatus = StatusCodes.Status202Accepted,
            ContentType = "application/vnd.wolverine.invoice+json"
        };

    [WolverineGet("/fi-streaming/note/{id}")]
    public static StreamOne<FiUnversionedNote> GetNote(Guid id, IQuerySession session)
        => new(session.Query<FiUnversionedNote>().Where(x => x.Id == id));

    [WolverineGet("/fi-streaming/invoices/paged")]
    public static StreamPaged<FiStreamedInvoice> GetPaged(int pageNumber, int pageSize, IQuerySession session)
        => new(session.Query<FiStreamedInvoice>().Where(x => x.Approved).OrderBy(x => x.Id), pageNumber, pageSize);

    [WolverineGet("/fi-streaming/invoices/none")]
    public static StreamMany<FiStreamedInvoice> GetNone(IQuerySession session)
        => new(session.Query<FiStreamedInvoice>().Where(x => x.Id == Guid.Empty));
}

// [ConditionalRequest] on endpoints whose streaming result already answers conditional requests itself
[ConditionalRequest]
public static class FisherConditionalStreamingEndpoints
{
    [WolverineGet("/fi-streaming/conditional/invoice/{id}")]
    public static StreamOne<FiStreamedInvoice> GetInvoice(Guid id, IQuerySession session)
        => new(session.Query<FiStreamedInvoice>().Where(x => x.Id == id));

    [WolverineGet("/fi-streaming/conditional/tally/{id}")]
    public static StreamAggregate<FiStreamedTally> GetTally(Guid id, IQuerySession session)
        => new(session, id);
}
