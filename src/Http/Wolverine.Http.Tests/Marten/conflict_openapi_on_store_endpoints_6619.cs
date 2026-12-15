using Alba;
using IntegrationTests;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Shouldly;
using Swashbuckle.AspNetCore.Swagger;
using Wolverine.Http.Runtime;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Wolverine.Http.Tests.Marten;

/// <summary>
/// GH-6619. A concurrency failure from any endpoint answers 409, so the OpenAPI description lists the 409
/// ProblemDetails on every endpoint that can write to a store, not only on the ones the conflict mapping's filter puts
/// its middleware on. A GET that only reads lists none, and neither does anything once the 409 is turned off.
/// <c>AutoApplyTransactions()</c> is deliberately off, so the endpoint that saves its own session is not transactional.
/// </summary>
public class conflict_openapi_on_store_endpoints_6619
{
    private const string ProblemJson = "application/problem+json";

    private static async Task<IAlbaHost> startHostAsync(Action<WolverineHttpOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(StoreConflict6619Endpoints).Assembly;
            opts.Discovery.DisableConventionalDiscovery();

            opts.Services.AddMarten(m =>
            {
                m.Connection(Servers.PostgresConnectionString);
                m.DatabaseSchemaName = "gh6619";
                m.DisableNpgsqlLogging = true;
            }).IntegrateWithWolverine();
        });

        builder.Services.AddWolverineHttp();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(x =>
            x.SwaggerDoc("default", new OpenApiInfo { Title = "GH-6619", Version = "default" }));

        return await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            configure?.Invoke(opts);

            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the GH-6619 store endpoints", type => type != typeof(StoreConflict6619Endpoints));
                q.Includes.WithCondition("The GH-6619 store endpoints", type => type == typeof(StoreConflict6619Endpoints));
            });
        }));
    }

    private static HttpChain chainFor(IAlbaHost host, string method, string route)
        => host.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!.ChainFor(method, route)!;

    private static int conflictsDescribed(IAlbaHost host, string method, string route)
    {
        var metadata = chainFor(host, method, route).BuildEndpoint(RouteWarmup.Lazy).Metadata;
        return metadata.OfType<IProducesResponseTypeMetadata>().Count(x => x.StatusCode == 409)
               + metadata.OfType<ProducesResponseTypeAttribute>().Count(x => x.StatusCode == 409);
    }

    private static IDictionary<string, IOpenApiResponse> responsesFor(IAlbaHost host, HttpMethod method, string route)
    {
        var document = host.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("default");
        document.Paths.TryGetValue(route, out var item).ShouldBeTrue($"No path {route} in the OpenAPI document");
        return item!.Operations![method].Responses!;
    }

    private static void shouldListTheConflict(IAlbaHost host, HttpMethod method, string route)
    {
        var responses = responsesFor(host, method, route);
        responses.ContainsKey("409").ShouldBeTrue($"{method} {route} can answer 409, so the document must say so");
        (responses["409"].Content?.ContainsKey(ProblemJson) ?? false)
            .ShouldBeTrue($"the 409 of {method} {route} carries a problem body, so the document must say so");
    }

    [Fact]
    public async Task a_non_transactional_endpoint_that_saves_its_own_session_lists_the_409()
    {
        await using var host = await startHostAsync();

        // Outside the filter: not transactional (no AutoApplyTransactions) and not relaying through the bus
        var chain = chainFor(host, "POST", "/store-6619/save-it-myself");
        chain.IsTransactional.ShouldBeFalse();
        ConflictMapping.IsTransactionalOrRelaysToHandlers(chain).ShouldBeFalse();

        shouldListTheConflict(host, HttpMethod.Post, "/store-6619/save-it-myself");
        conflictsDescribed(host, "POST", "/store-6619/save-it-myself").ShouldBe(1);
    }

    [Fact]
    public async Task a_marten_aggregate_endpoint_lists_the_409()
    {
        await using var host = await startHostAsync();

        shouldListTheConflict(host, HttpMethod.Post, "/store-6619/counters/{id}");
        conflictsDescribed(host, "POST", "/store-6619/counters/{id}").ShouldBe(1);
    }

    [Fact]
    public async Task a_read_only_get_lists_no_409()
    {
        await using var host = await startHostAsync();

        responsesFor(host, HttpMethod.Get, "/store-6619/widgets/{id}").ContainsKey("409").ShouldBeFalse();
        responsesFor(host, HttpMethod.Get, "/store-6619/query-session").ContainsKey("409").ShouldBeFalse();
    }

    [Fact]
    public async Task a_get_that_stores_through_a_side_effect_lists_the_409()
    {
        await using var host = await startHostAsync();

        shouldListTheConflict(host, HttpMethod.Get, "/store-6619/widgets/{id}/touch");
    }

    [Fact]
    public async Task a_409_the_endpoint_declares_itself_is_listed_once()
    {
        await using var host = await startHostAsync();

        conflictsDescribed(host, "POST", "/store-6619/declares-409").ShouldBe(1);
    }

    [Fact]
    public async Task confining_the_409_to_the_filter_lists_it_only_there()
    {
        await using var host = await startHostAsync(opts => opts.AnswerConcurrencyFailuresOnEveryEndpoint = false);

        responsesFor(host, HttpMethod.Post, "/store-6619/save-it-myself").ContainsKey("409").ShouldBeFalse();

        // The aggregate endpoint is transactional, so the filter still covers it
        shouldListTheConflict(host, HttpMethod.Post, "/store-6619/counters/{id}");
    }

    [Fact]
    public async Task opting_out_of_the_conflict_mapping_lists_no_409_anywhere()
    {
        await using var host = await startHostAsync(opts => opts.DoNotMapConcurrencyFailuresToConflict());

        responsesFor(host, HttpMethod.Post, "/store-6619/save-it-myself").ContainsKey("409").ShouldBeFalse();
        responsesFor(host, HttpMethod.Post, "/store-6619/counters/{id}").ContainsKey("409").ShouldBeFalse();
    }

    [Fact]
    public async Task the_endpoint_that_saves_its_own_session_answers_a_stale_write_with_409()
    {
        await using var host = await startHostAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var id = Guid.NewGuid();

        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream<Counter6619>(id, new Counted6619());
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        // Expects the stream at version 5, but it is at 1
        var result = await host.Scenario(x =>
        {
            x.Post.Url($"/store-6619/save-it-myself?id={id}");
            x.StatusCodeShouldBe(409);
            x.ContentTypeShouldBe(ProblemJson);
        });

        (await result.ReadAsJsonAsync<ProblemDetails>())!.Title.ShouldBe("Conflict");
    }
}

public class Widget6619
{
    public Guid Id { get; set; }
    public int Touches { get; set; }
}

public class Counter6619
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(Counted6619 _) => Count++;
}

public record Counted6619;

public static class StoreConflict6619Endpoints
{
    // Not transactional: the endpoint commits its own session, so a stale version escapes it as a ConcurrencyException
    [WolverinePost("/store-6619/save-it-myself")]
    public static async Task<string> SaveItMyself(Guid id, IDocumentSession session)
    {
        session.Events.Append(id, 5, new Counted6619());
        await session.SaveChangesAsync();
        return "saved";
    }

    [WolverinePost("/store-6619/counters/{id}")]
    public static Counted6619 Count([WriteAggregate] Counter6619 counter) => new();

    [WolverineGet("/store-6619/widgets/{id}")]
    public static Widget6619 Get([Entity] Widget6619 widget) => widget;

    [WolverineGet("/store-6619/query-session")]
    public static Task<IReadOnlyList<Widget6619>> Query(IQuerySession session) => session.Query<Widget6619>().ToListAsync();

    [WolverineGet("/store-6619/widgets/{id}/touch")]
    public static (Widget6619, IStorageAction<Widget6619>) Touch([Entity] Widget6619 widget)
    {
        widget.Touches++;
        return (widget, Storage.Update(widget));
    }

    [WolverinePost("/store-6619/declares-409")]
    [ProducesResponseType(typeof(ProblemDetails), 409, "application/problem+json")]
    public static async Task<string> Declares409(IDocumentSession session)
    {
        await session.SaveChangesAsync();
        return "saved";
    }
}
