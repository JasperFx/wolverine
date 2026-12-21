using Alba;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Resources;
using Marten;
using Marten.Events;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Marten;
using Xunit;

namespace Wolverine.Http.Tests.Marten.MiddlewareStop6865;

/// <summary>
///     GH-6865. A middleware that resolves which stream an endpoint writes, and answers 404 when it can't. The endpoint
///     takes the stream with <c>[WriteAggregate]</c> and a <c>FromMethod</c> that reads what the middleware returned,
///     which is null on the stop path. A batched query (here the <c>[DeduplicatedWithResponse]</c> claim lookup and the
///     stream load) used to pull the <c>FromMethod</c> call ahead of the middleware's stop check, so the request
///     answered 500 with a NullReferenceException instead of the middleware's 404.
/// </summary>
public class middleware_stop_before_batched_aggregate_load_6865 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.EnableDeduplicatedResponses = true;
            opts.Durability.DeduplicationWindow = 1.Hours();

            opts.Discovery.DisableConventionalDiscovery();
            opts.Policies.AutoApplyTransactions();
            opts.Discovery.IncludeAssembly(typeof(middleware_stop_before_batched_aggregate_load_6865).Assembly);
        });

        builder.Services.AddMarten(m =>
        {
            m.Connection(Servers.PostgresConnectionString);
            m.DatabaseSchemaName = "http_middleware_stop_6865";
            m.DisableNpgsqlLogging = true;
        }).IntegrateWithWolverine().UseLightweightSessions();

        builder.Services.AddWolverineHttp();

        // Set up, never reset: a reset clears resources other hosts in this test run share
        builder.Services.AddResourceSetupOnStartup();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                // [WolverineIgnore]d so no other host scanning this assembly tries to compile them
                q.Includes.WithCondition("The GH-6865 endpoints", isTheseEndpoints);
                q.Excludes.WithCondition("Not the GH-6865 endpoints", type => !isTheseEndpoints(type));
            })));
    }

    private static bool isTheseEndpoints(Type type)
        => type == typeof(ReportThingEndpoint6865) || type == typeof(ReportThingByResultEndpoint6865);

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    [Theory]
    [InlineData("report")]
    [InlineData("report-claimed")]
    [InlineData("report-plain")]
    public async Task a_missing_lookup_answers_the_middlewares_404(string action)
    {
        var result = await theHost.Scenario(x =>
        {
            x.Post.Json(new ReportThing6865("missing")).ToUrl($"/gh-6865/things/{Guid.NewGuid()}/{action}");
            x.WithRequestHeader("Idempotency-Key", Guid.NewGuid().ToString());
            x.StatusCodeShouldBe(404);
        });

        var details = await result.ReadAsJsonAsync<ProblemDetails>();
        details.ShouldNotBeNull().Detail.ShouldBe("No such lookup");
    }

    [Fact]
    public async Task a_missing_lookup_answers_the_middlewares_iresult()
    {
        await theHost.Scenario(x =>
        {
            x.Post.Json(new ReportThing6865("missing")).ToUrl($"/gh-6865/things/{Guid.NewGuid()}/report-result");
            x.WithRequestHeader("Idempotency-Key", Guid.NewGuid().ToString());
            x.StatusCodeShouldBe(404);
        });
    }

    [Theory]
    [InlineData("report")]
    [InlineData("report-claimed")]
    [InlineData("report-plain")]
    [InlineData("report-result")]
    public async Task an_existing_lookup_writes_to_the_stream_it_resolves(string action)
    {
        var lookup = new Lookup6865 { Id = Guid.NewGuid(), StreamId = Guid.NewGuid() };
        await using (var session = theHost.DocumentStore().LightweightSession())
        {
            session.Store(lookup);
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var result = await theHost.Scenario(x =>
        {
            x.Post.Json(new ReportThing6865("first")).ToUrl($"/gh-6865/things/{lookup.Id}/{action}");
            x.WithRequestHeader("Idempotency-Key", Guid.NewGuid().ToString());
            x.StatusCodeShouldBe(200);
        });

        var report = await result.ReadAsJsonAsync<ThingReport6865>();
        report.ShouldNotBeNull().StreamId.ShouldBe(lookup.StreamId);

        await using var query = theHost.DocumentStore().QuerySession();
        var events = await query.Events.FetchStreamAsync(lookup.StreamId, token: TestContext.Current.CancellationToken);
        events.Select(x => x.Data).OfType<ThingReported6865>().Single().Note.ShouldBe("first");
    }

    [Fact]
    public async Task a_repeat_of_the_same_key_replays_the_first_response()
    {
        var lookup = new Lookup6865 { Id = Guid.NewGuid(), StreamId = Guid.NewGuid() };
        await using (var session = theHost.DocumentStore().LightweightSession())
        {
            session.Store(lookup);
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var key = Guid.NewGuid().ToString();
        for (var i = 0; i < 2; i++)
        {
            await theHost.Scenario(x =>
            {
                x.Post.Json(new ReportThing6865("once")).ToUrl($"/gh-6865/things/{lookup.Id}/report");
                x.WithRequestHeader("Idempotency-Key", key);
                x.StatusCodeShouldBe(200);
            });
        }

        await using var query = theHost.DocumentStore().QuerySession();
        var events = await query.Events.FetchStreamAsync(lookup.StreamId, token: TestContext.Current.CancellationToken);
        events.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("/gh-6865/things/{id}/report", "WriteProblems(")]
    [InlineData("/gh-6865/things/{id}/report-claimed", "WriteProblems(")]
    [InlineData("/gh-6865/things/{id}/report-plain", "WriteProblems(")]
    [InlineData("/gh-6865/things/{id}/report-result", ".ExecuteAsync(")]
    public async Task the_stop_is_checked_before_anything_reads_what_the_middleware_returned(string route,
        string stop)
    {
        // Run once so the chain is compiled
        await theHost.Scenario(x =>
        {
            x.Post.Json(new ReportThing6865("compile")).ToUrl(route.Replace("{id}", Guid.NewGuid().ToString()));
            x.WithRequestHeader("Idempotency-Key", Guid.NewGuid().ToString());
            x.StatusCodeShouldBe(404);
        });

        var source = theHost.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!.Chains
            .Single(x => x.RoutePattern!.RawText == route.Replace("{id}", "{id:guid}")).SourceCode.ShouldNotBeNull();

        var validate = source.IndexOf(".Validate(", StringComparison.Ordinal);
        var streamId = source.IndexOf(".StreamIdOf(", StringComparison.Ordinal);
        validate.ShouldBeGreaterThan(-1);
        streamId.ShouldBeGreaterThan(validate);

        var check = source.IndexOf(stop, validate, StringComparison.Ordinal);
        check.ShouldBeGreaterThan(validate);
        check.ShouldBeLessThan(streamId);
    }

    [Fact]
    public async Task the_issue_shape_still_batches_the_claim_and_the_stream_load()
    {
        await theHost.Scenario(x =>
        {
            x.Post.Json(new ReportThing6865("compile")).ToUrl($"/gh-6865/things/{Guid.NewGuid()}/report");
            x.WithRequestHeader("Idempotency-Key", Guid.NewGuid().ToString());
            x.StatusCodeShouldBe(404);
        });

        var source = theHost.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!.Chains
            .Single(x => x.RoutePattern!.RawText == "/gh-6865/things/{id:guid}/report").SourceCode.ShouldNotBeNull();

        source.ShouldContain(".CreateBatchQuery()");
        source.IndexOf(".StreamIdOf(", StringComparison.Ordinal)
            .ShouldBeLessThan(source.IndexOf(".CreateBatchQuery()", StringComparison.Ordinal));
    }
}

public sealed record ResolvedStream6865(Guid StreamId);

public class Lookup6865
{
    public Guid Id { get; set; }
    public Guid StreamId { get; set; }
}

public class Thing6865
{
    public Guid Id { get; set; }
    public int Reports { get; set; }

    public void Apply(ThingReported6865 _) => Reports++;
}

public record ThingReported6865(string Note);

public record ReportThing6865(string Note);

public record ThingReport6865(Guid StreamId, string Note);

public static class LookupMiddleware6865
{
    public static Task<Lookup6865?> LoadAsync(Guid id, IDocumentSession session, CancellationToken ct)
        => session.LoadAsync<Lookup6865>(id, ct);

    public static (ProblemDetails, ResolvedStream6865?) Validate(Lookup6865? lookup)
        => lookup is null
            ? (new ProblemDetails { Status = 404, Detail = "No such lookup" }, null)
            : (WolverineContinue.NoProblems, new ResolvedStream6865(lookup.StreamId));
}

public static class LookupByResultMiddleware6865
{
    public static Task<Lookup6865?> LoadAsync(Guid id, IDocumentSession session, CancellationToken ct)
        => session.LoadAsync<Lookup6865>(id, ct);

    public static (IResult, ResolvedStream6865?) Validate(Lookup6865? lookup)
        => lookup is null
            ? (Results.NotFound(), null)
            : (WolverineContinue.Result(), new ResolvedStream6865(lookup.StreamId));
}

[WolverineIgnore]
[Middleware(typeof(LookupMiddleware6865))]
public static class ReportThingEndpoint6865
{
    public static Guid StreamIdOf(ResolvedStream6865 resolved) => resolved.StreamId;

    // The shape in the issue: the claim lookup and the stream load go out in one batched query
    [DeduplicatedWithResponse(DeduplicationScope.Endpoint, ClaimInTransaction = true)]
    [WolverinePost("/gh-6865/things/{id:guid}/report")]
    public static ThingReport6865 Post(ReportThing6865 command,
        [WriteAggregate(FromMethod = nameof(StreamIdOf), LoadStyle = Wolverine.Marten.ConcurrencyStyle.Exclusive, Required = false)]
        IEventStream<Thing6865> stream)
        => report(command, stream);

    // Claim and release: the claim is not part of the batch
    [DeduplicatedWithResponse(DeduplicationScope.Endpoint, ClaimInTransaction = false)]
    [WolverinePost("/gh-6865/things/{id:guid}/report-claimed")]
    public static ThingReport6865 PostClaimed(ReportThing6865 command,
        [WriteAggregate(FromMethod = nameof(StreamIdOf), LoadStyle = Wolverine.Marten.ConcurrencyStyle.Exclusive, Required = false)]
        IEventStream<Thing6865> stream)
        => report(command, stream);

    [WolverinePost("/gh-6865/things/{id:guid}/report-plain")]
    public static ThingReport6865 PostPlain(ReportThing6865 command,
        [WriteAggregate(FromMethod = nameof(StreamIdOf), LoadStyle = Wolverine.Marten.ConcurrencyStyle.Exclusive, Required = false)]
        IEventStream<Thing6865> stream)
        => report(command, stream);

    internal static ThingReport6865 report(ReportThing6865 command, IEventStream<Thing6865> stream)
    {
        stream.AppendOne(new ThingReported6865(command.Note));
        return new ThingReport6865(stream.Id, command.Note);
    }
}

[WolverineIgnore]
[Middleware(typeof(LookupByResultMiddleware6865))]
public static class ReportThingByResultEndpoint6865
{
    public static Guid StreamIdOf(ResolvedStream6865 resolved) => resolved.StreamId;

    [DeduplicatedWithResponse(DeduplicationScope.Endpoint, ClaimInTransaction = true)]
    [WolverinePost("/gh-6865/things/{id:guid}/report-result")]
    public static ThingReport6865 Post(ReportThing6865 command,
        [WriteAggregate(FromMethod = nameof(StreamIdOf), LoadStyle = Wolverine.Marten.ConcurrencyStyle.Exclusive, Required = false)]
        IEventStream<Thing6865> stream)
        => ReportThingEndpoint6865.report(command, stream);
}
