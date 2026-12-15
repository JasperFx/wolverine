using Alba;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Shouldly;
using Swashbuckle.AspNetCore.Swagger;
using Wolverine.Http.Runtime;

namespace Wolverine.Http.Tests;

/// <summary>
/// GH-6549. An endpoint that relays to a handler through <c>IMessageBus.InvokeAsync()</c> is not transactional, so the
/// default conflict mapping (transactional chains only) left it out, and the handler's
/// <c>ConcurrencyException</c> -- <c>DcbConcurrencyException</c> included -- answered 500. The default filter now covers
/// endpoints that take the message bus, and the OpenAPI document says so. The host uses the 7.0 default mapping.
/// </summary>
public class concurrency_failures_relayed_through_the_message_bus_6549 : IAsyncLifetime
{
    private const string ProblemJson = "application/problem+json";

    private IAlbaHost theHost = null!;
    private OpenApiDocument theDocument = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(RelayingEndpoints6549).Assembly;
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RelayedConcurrencyFailure6549Handler));
        });

        builder.Services.AddWolverineHttp();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(x =>
            x.SwaggerDoc("default", new OpenApiInfo { Title = "GH-6549", Version = "default" }));

        theHost = await AlbaHost.For(builder, app =>
        {
            app.MapWolverineEndpoints(opts =>
                opts.CustomizeHttpEndpointDiscovery(q =>
                {
                    q.Excludes.WithCondition("Not the GH-6549 endpoints", type => type != typeof(RelayingEndpoints6549));
                    q.Includes.WithCondition("The GH-6549 endpoints", type => type == typeof(RelayingEndpoints6549));
                }));
        });

        theDocument = theHost.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("default");
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        if (theHost != null)
        {
            await theHost.StopAsync();
            theHost.Dispose();
        }
    }

    private HttpChain chainFor(string method, string route)
        => theHost.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!.ChainFor(method, route)!;

    private IDictionary<string, IOpenApiResponse> responsesFor(HttpMethod method, string route)
    {
        theDocument.Paths.TryGetValue(route, out var item).ShouldBeTrue($"No path {route} in the OpenAPI document");
        return item!.Operations![method].Responses!;
    }

    [Fact]
    public async Task a_concurrency_failure_from_invoke_async_is_a_409_problem()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Post.Json(new RelayedConcurrencyFailure6549("stale version")).ToUrl("/relay-6549/concurrency");
            x.StatusCodeShouldBe(409);
            x.ContentTypeShouldBe(ProblemJson);
        });

        var problem = await result.ReadAsJsonAsync<ProblemDetails>();
        problem.Status.ShouldBe(409);
        problem.Title.ShouldBe("Conflict");
        problem.Detail!.ShouldContain("stale version");
    }

    [Fact]
    public async Task a_dcb_concurrency_failure_from_invoke_async_is_a_409_problem()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Post.Json(new RelayedDcbConcurrencyFailure6549("boundary moved")).ToUrl("/relay-6549/dcb");
            x.StatusCodeShouldBe(409);
            x.ContentTypeShouldBe(ProblemJson);
        });

        var problem = await result.ReadAsJsonAsync<ProblemDetails>();
        problem.Title.ShouldBe("Conflict");
    }

    [Fact]
    public void the_relaying_endpoint_is_mapped_by_the_default_filter_though_it_is_not_transactional()
    {
        var chain = chainFor("POST", "/relay-6549/concurrency");

        chain.IsTransactional.ShouldBeFalse();
        ConflictMapping.IsTransactionalOrRelaysToHandlers(chain).ShouldBeTrue();
        ConflictMapping.IsTransactional(chain).ShouldBeFalse();
    }

    [Theory]
    [InlineData("/relay-6549/concurrency")]
    [InlineData("/relay-6549/dcb")]
    public void the_openapi_document_advertises_the_409_problem(string route)
    {
        var responses = responsesFor(HttpMethod.Post, route);

        responses.ContainsKey("409").ShouldBeTrue($"POST {route} answers 409, so the document must say so");
        (responses["409"].Content?.ContainsKey(ProblemJson) ?? false)
            .ShouldBeTrue($"the 409 of POST {route} carries a problem body, so the document must say so");
    }

    [Fact]
    public void a_get_relaying_a_query_through_the_bus_is_left_out_of_the_filter_but_documents_the_409()
    {
        // The filter leaves GET and QUERY alone (GH-6571), so there is no conflict middleware in its code. GH-6619: a
        // GET that takes the message bus is not a side effect free read, and any endpoint now answers the 409 of the
        // handler it relays to, so the document lists it
        ConflictMapping.IsTransactionalOrRelaysToHandlers(chainFor("GET", "/relay-6549/{id}")).ShouldBeFalse();
        responsesFor(HttpMethod.Get, "/relay-6549/{id}").ContainsKey("409").ShouldBeTrue();
    }

    [Fact]
    public void a_json_body_endpoint_documents_the_422_for_an_unreadable_body()
    {
        // GH-6565. A malformed, empty or wrong-typed body answers a ProblemDetails, Native AOT included. GH-6619: a 422
        var responses = responsesFor(HttpMethod.Post, "/relay-6549/concurrency");

        responses.ContainsKey("422").ShouldBeTrue();
        (responses["422"].Content?.ContainsKey(ProblemJson) ?? false).ShouldBeTrue();
        responses.ContainsKey("400").ShouldBeFalse();
    }

    [Fact]
    public void a_get_reads_no_body_and_documents_no_422()
    {
        responsesFor(HttpMethod.Get, "/relay-6549/{id}").ContainsKey("422").ShouldBeFalse();
    }
}

public record RelayedConcurrencyFailure6549(string Reason);

public record RelayedDcbConcurrencyFailure6549(string Reason);

public record RelayedQuery6549(Guid Id);

public static class RelayedConcurrencyFailure6549Handler
{
    public static void Handle(RelayedConcurrencyFailure6549 command)
        => throw new ConcurrencyException(command.Reason);

    public static void Handle(RelayedDcbConcurrencyFailure6549 command)
        => throw new DcbConcurrencyException(new EventTagQuery(), 1, 2, [], null);

    public static string Handle(RelayedQuery6549 query) => query.Id.ToString();
}

public static class RelayingEndpoints6549
{
    [WolverinePost("/relay-6549/concurrency")]
    public static Task Relay(RelayedConcurrencyFailure6549 command, IMessageBus bus) => bus.InvokeAsync(command);

    [WolverinePost("/relay-6549/dcb")]
    public static Task RelayDcb(RelayedDcbConcurrencyFailure6549 command, IMessageBus bus) => bus.InvokeAsync(command);

    [WolverineGet("/relay-6549/{id}")]
    public static Task<string> Get(Guid id, IMessageBus bus) => bus.InvokeAsync<string>(new RelayedQuery6549(id));
}
