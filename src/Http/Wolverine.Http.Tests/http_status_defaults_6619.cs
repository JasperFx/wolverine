using System.Collections.Concurrent;
using System.Text.Json;
using Alba;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Shouldly;
using Swashbuckle.AspNetCore.Swagger;
using Wolverine.ErrorHandling;
using Wolverine.Http.Runtime;

namespace Wolverine.Http.Tests;

/// <summary>
/// GH-6619. The Wolverine.Http status defaults of 7.2: a concurrency failure from any endpoint answers 409
/// ProblemDetails, not only from the chains the conflict mapping's filter selects, and a JSON request body that cannot
/// be read answers 422 ProblemDetails rather than GH-6565's 400. Query string values that do not parse and
/// business-rule refusals stay a 400.
/// </summary>
public class http_status_defaults_6619
{
    private const string ProblemJson = "application/problem+json";

    // ---------------------------------------------------------------------------------------------------------------
    // 422 for a JSON body that cannot be read
    // ---------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("malformed", """{"customer":""", "Invalid JSON format")]
    [InlineData("empty", "", "Invalid JSON format")]
    [InlineData("wrong-typed", """{"customer":"Han","total":"abc"}""", "Invalid JSON format")]
    [InlineData("json null", "null", "Request body is required")]
    public async Task an_unreadable_json_body_is_a_422_problem(string description, string body, string title)
    {
        await using var host = await startHostAsync();

        var problem = await postRawAsync(host, body, 422);

        problem.Status.ShouldBe(422, description);
        problem.Title.ShouldBe(title, description);
        problem.Type.ShouldBe("https://httpstatuses.com/422");
    }

    [Fact]
    public async Task a_readable_json_body_is_served()
    {
        await using var host = await startHostAsync();

        await host.Scenario(x =>
        {
            x.Post.Json(new PlaceOrder6619("Han", 10)).ToUrl("/status-6619/orders");
            x.StatusCodeShouldBe(200);
        });
    }

    [Fact]
    public async Task an_unparseable_query_value_is_still_a_400()
    {
        await using var host = await startHostAsync();

        await host.Scenario(x =>
        {
            x.Get.Url("/status-6619/paged?page=abc");
            x.StatusCodeShouldBe(400);
            x.ContentTypeShouldBe(ProblemJson);
        });
    }

    [Fact]
    public async Task a_business_rule_refusal_is_still_a_400()
    {
        await using var host = await startHostAsync();

        await host.Scenario(x =>
        {
            x.Post.Json(new PlaceOrder6619("Han", -1)).ToUrl("/status-6619/validated");
            x.StatusCodeShouldBe(400);
            x.ContentTypeShouldBe(ProblemJson);
        });
    }

    [Fact]
    public async Task the_invalid_body_status_can_be_set_back_to_400()
    {
        await using var host = await startHostAsync(configure: opts => opts.InvalidRequestBodyStatusCode = 400);

        (await postRawAsync(host, """{"customer":""", 400)).Status.ShouldBe(400);
        (await postRawAsync(host, "null", 400)).Status.ShouldBe(400);

        var statuses = producesStatusCodes(host, "POST", "/status-6619/orders");
        statuses.ShouldContain(400);
        statuses.ShouldNotContain(422);
    }

    [Fact]
    public async Task restoring_the_v6_defaults_answers_an_unreadable_body_with_a_400_again()
    {
        await using var host = await startHostAsync(restoreV6Defaults: true,
            configure: opts => opts.RejectNullRequestBodies = true);

        (await postRawAsync(host, """{"customer":""", 400)).Status.ShouldBe(400);
        (await postRawAsync(host, "null", 400)).Status.ShouldBe(400);
    }

    [Fact]
    public async Task an_explicit_invalid_body_status_wins_over_restoring_the_v6_defaults()
    {
        await using var host = await startHostAsync(restoreV6Defaults: true,
            configure: opts => opts.InvalidRequestBodyStatusCode = 422);

        (await postRawAsync(host, """{"customer":""", 422)).Status.ShouldBe(422);
    }

    [Fact]
    public async Task a_json_body_endpoint_describes_the_422_problem_and_no_400()
    {
        await using var host = await startHostAsync();

        var responses = swaggerResponsesFor(host, HttpMethod.Post, "/status-6619/orders");

        responses.ContainsKey("422").ShouldBeTrue("an unreadable body answers 422, so the document must say so");
        (responses["422"].Content?.ContainsKey(ProblemJson) ?? false).ShouldBeTrue();
        responses.ContainsKey("400").ShouldBeFalse("nothing about this endpoint answers 400 any more");

        producesStatusCodes(host, "POST", "/status-6619/orders").ShouldBe([200, 422], ignoreOrder: true);
    }

    [Fact]
    public async Task an_endpoint_with_a_business_rule_describes_both_the_400_and_the_422()
    {
        await using var host = await startHostAsync();

        var responses = swaggerResponsesFor(host, HttpMethod.Post, "/status-6619/validated");

        responses.ContainsKey("400").ShouldBeTrue("Validate() refuses with a 400");
        responses.ContainsKey("422").ShouldBeTrue("an unreadable body answers 422");
        (responses["422"].Content?.ContainsKey(ProblemJson) ?? false).ShouldBeTrue();
    }

    [Fact]
    public async Task an_endpoint_that_reads_no_body_describes_no_422()
    {
        await using var host = await startHostAsync();

        swaggerResponsesFor(host, HttpMethod.Get, "/status-6619/paged").ContainsKey("422").ShouldBeFalse();
    }

    [Fact]
    public async Task a_422_declared_by_the_endpoint_is_not_described_twice()
    {
        await using var host = await startHostAsync();

        // [ProducesResponseType] is the endpoint's own 422, so Wolverine adds no second one beside it
        var metadata = chainFor(host, "POST", "/status-6619/declares-422").BuildEndpoint(RouteWarmup.Lazy).Metadata;
        metadata.OfType<ProducesResponseTypeAttribute>().Count(x => x.StatusCode == 422).ShouldBe(1);
        metadata.OfType<IProducesResponseTypeMetadata>().ShouldNotContain(x => x.StatusCode == 422);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // 409 for any concurrency failure
    // ---------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("POST", "/status-6619/conflict/plain")]
    [InlineData("GET", "/status-6619/conflict/read")]
    [InlineData("POST", "/status-6619/conflict/dcb")]
    [InlineData("POST", "/status-6619/conflict/saga")]
    [InlineData("POST", "/status-6619/conflict/stream-collision")]
    [InlineData("POST", "/status-6619/conflict/ef-core")]
    [InlineData("POST", "/status-6619/conflict/aggregate")]
    public async Task a_concurrency_failure_from_an_endpoint_outside_the_filter_is_a_409_problem(string method,
        string route)
    {
        await using var host = await startHostAsync();

        // Neither transactional nor relaying through the message bus, so the conflict middleware is not on it
        var chain = chainFor(host, method, route);
        ConflictMapping.IsTransactionalOrRelaysToHandlers(chain).ShouldBeFalse();

        var result = await host.Scenario(x =>
        {
            if (method == "GET") x.Get.Url(route);
            else x.Post.Url(route);

            x.StatusCodeShouldBe(409);
            x.ContentTypeShouldBe(ProblemJson);
        });

        var problem = await result.ReadAsJsonAsync<ProblemDetails>();
        problem!.Status.ShouldBe(409);
        problem.Title.ShouldBe("Conflict");
        problem.Instance.ShouldBe(route);
    }

    [Fact]
    public async Task an_aggregate_with_anything_but_conflicts_in_it_is_not_a_409()
    {
        await using var host = await startHostAsync();

        (await statusOrEscapedException<AggregateException>(host, x => x.Post.Url("/status-6619/conflict/mixed")))
            .ShouldNotBe(409);
    }

    [Fact]
    public async Task an_exception_that_is_not_a_conflict_is_left_alone()
    {
        await using var host = await startHostAsync();

        (await statusOrEscapedException<InvalidOperationException>(host,
                x => x.Post.Url("/status-6619/conflict/not-a-conflict")))
            .ShouldNotBe(409);
    }

    [Fact]
    public async Task the_conflict_problem_factory_shapes_the_409_from_any_endpoint()
    {
        await using var host = await startHostAsync(configure: opts => opts.MapConcurrencyFailuresToConflict(
            toProblemDetails: _ => new ProblemDetails { Title = "Try again", Type = "urn:conflict" }));

        var result = await host.Scenario(x =>
        {
            x.Post.Url("/status-6619/conflict/plain");
            x.StatusCodeShouldBe(409);
        });

        var problem = await result.ReadAsJsonAsync<ProblemDetails>();
        problem!.Title.ShouldBe("Try again");
        problem.Type.ShouldBe("urn:conflict");
    }

    [Fact]
    public async Task the_409_is_described_on_endpoints_that_can_write_to_a_store()
    {
        // The plain endpoint touches no store, returns nothing past its body and does not take the bus, so it cannot
        // lose an optimistic concurrency race in the normal course of things. The store endpoints are in
        // Marten/conflict_openapi_on_store_endpoints_6619
        await using var host = await startHostAsync();

        swaggerResponsesFor(host, HttpMethod.Post, "/status-6619/conflict/plain").ContainsKey("409").ShouldBeFalse();

        // Cascading a message is a write a conflict can come out of
        var cascading = swaggerResponsesFor(host, HttpMethod.Post, "/status-6619/cascades");
        cascading.ContainsKey("409").ShouldBeTrue();
        (cascading["409"].Content?.ContainsKey(ProblemJson) ?? false).ShouldBeTrue();

        var relaying = swaggerResponsesFor(host, HttpMethod.Post, "/status-6619/conflict/relay");
        relaying.ContainsKey("409").ShouldBeTrue();
        (relaying["409"].Content?.ContainsKey(ProblemJson) ?? false).ShouldBeTrue();
    }

    [Fact]
    public async Task a_relayed_concurrency_failure_is_still_a_409()
    {
        await using var host = await startHostAsync();

        await host.Scenario(x =>
        {
            x.Post.Json(new RelayedConflict6619("stale")).ToUrl("/status-6619/conflict/relay");
            x.StatusCodeShouldBe(409);
        });
    }

    [Fact]
    public async Task answering_on_every_endpoint_can_be_turned_off()
    {
        await using var host = await startHostAsync(configure: opts => opts.AnswerConcurrencyFailuresOnEveryEndpoint = false);

        (await statusOrEscapedException<ConcurrencyException>(host, x => x.Post.Url("/status-6619/conflict/plain")))
            .ShouldNotBe(409);

        // The endpoints under the filter keep their 409
        await host.Scenario(x =>
        {
            x.Post.Json(new RelayedConflict6619("stale")).ToUrl("/status-6619/conflict/relay");
            x.StatusCodeShouldBe(409);
        });
    }

    [Fact]
    public async Task opting_out_of_the_conflict_mapping_turns_it_off_everywhere()
    {
        await using var host = await startHostAsync(configure: opts => opts.DoNotMapConcurrencyFailuresToConflict());

        host.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!.AnswersConflictsOnEveryEndpoint
            .ShouldBeNull();

        (await statusOrEscapedException<ConcurrencyException>(host, x => x.Post.Url("/status-6619/conflict/plain")))
            .ShouldNotBe(409);
    }

    [Fact]
    public async Task restoring_the_v6_defaults_leaves_a_concurrency_failure_anywhere_unmapped()
    {
        await using var host = await startHostAsync(restoreV6Defaults: true);

        (await statusOrEscapedException<ConcurrencyException>(host, x => x.Post.Url("/status-6619/conflict/plain")))
            .ShouldNotBe(409);
    }

    [Fact]
    public async Task an_endpoint_with_error_policies_retries_a_conflict_before_answering_409()
    {
        await using var host = await startHostAsync();
        var id = Guid.NewGuid();

        await host.Scenario(x =>
        {
            x.Post.Url($"/status-6619/conflict/retried/{id}");
            x.StatusCodeShouldBe(409);
        });

        // The first attempt and the two retries
        RetriedConflict6619Endpoint.Attempts[id].ShouldBe(3);
    }

    [Fact]
    public async Task an_endpoint_whose_error_policies_let_a_conflict_propagate_does_not_answer_409()
    {
        await using var host = await startHostAsync();

        (await statusOrEscapedException<ConcurrencyException>(host,
                x => x.Post.Url("/status-6619/conflict/propagated")))
            .ShouldNotBe(409);
    }

    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<ProblemDetails> postRawAsync(IAlbaHost host, string body, int expectedStatus)
    {
        var result = await host.Scenario(x =>
        {
            x.Post.Text(body).ToUrl("/status-6619/orders");
            x.WithRequestHeader("Content-Type", "application/json");
            x.StatusCodeShouldBe(expectedStatus);
            x.ContentTypeShouldBe(ProblemJson);
        });

        return JsonSerializer.Deserialize<ProblemDetails>(await result.ReadAsTextAsync(), JsonSerializerOptions.Web)!;
    }

    private static HttpChain chainFor(IAlbaHost host, string method, string route)
        => host.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!.ChainFor(method, route)!;

    private static int[] producesStatusCodes(IAlbaHost host, string method, string route)
        => chainFor(host, method, route).BuildEndpoint(RouteWarmup.Lazy).Metadata
            .OfType<IProducesResponseTypeMetadata>().Select(x => x.StatusCode).ToArray();

    private static IDictionary<string, IOpenApiResponse> swaggerResponsesFor(IAlbaHost host, HttpMethod method,
        string route)
    {
        var document = host.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("default");
        document.Paths.TryGetValue(route, out var item).ShouldBeTrue($"No path {route} in the OpenAPI document");
        return item!.Operations![method].Responses!;
    }

    /// <summary>
    /// What an unmapped failure looks like depends on the host: the exception either escapes the scenario or
    /// is turned into a 500 first. Either way it is not the mapped status.
    /// </summary>
    private static async Task<int> statusOrEscapedException<TException>(IAlbaHost host, Action<Scenario> request)
        where TException : Exception
    {
        try
        {
            var response = await host.Scenario(x =>
            {
                request(x);
                x.IgnoreStatusCode();
            });

            return response.Context.Response.StatusCode;
        }
        catch (TException)
        {
            return 500;
        }
    }

    private static async Task<IAlbaHost> startHostAsync(bool restoreV6Defaults = false,
        Action<WolverineHttpOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            if (restoreV6Defaults)
            {
                opts.RestoreV6Defaults();
            }

            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(StatusDefaults6619Endpoints).Assembly;
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RelayedConflict6619Handler));
        });

        builder.Services.AddWolverineHttp();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(x =>
            x.SwaggerDoc("default", new OpenApiInfo { Title = "GH-6619", Version = "default" }));

        Type[] endpointTypes =
        [
            typeof(StatusDefaults6619Endpoints), typeof(ValidatedOrder6619Endpoint), typeof(RetriedConflict6619Endpoint),
            typeof(PropagatedConflict6619Endpoint)
        ];

        return await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            // GH-6879. These tests are about what a retry does, not about the retry budget. A request's first
            // attempt on a cold host builds the endpoint's code and the store's, which alone can take longer than
            // the default 2 seconds on a busy CI runner, and then nothing is retried
            opts.RetryBudget = TimeSpan.FromMinutes(1);

            configure?.Invoke(opts);

            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the GH-6619 endpoints", type => !endpointTypes.Contains(type));
                q.Includes.WithCondition("The GH-6619 endpoints", type => endpointTypes.Contains(type));
            });
        }));
    }
}

public record PlaceOrder6619(string Customer, decimal Total);

public record RelayedConflict6619(string Reason);

public static class RelayedConflict6619Handler
{
    public static void Handle(RelayedConflict6619 command) => throw new ConcurrencyException(command.Reason);
}

public class StaleWidget6619Exception() : DbUpdateConcurrencyException("The widget changed since it was read");

public static class StatusDefaults6619Endpoints
{
    [WolverinePost("/status-6619/orders")]
    public static string Order(PlaceOrder6619 order) => order.Customer;

    [WolverineGet("/status-6619/paged")]
    public static string Paged(int page) => $"page {page}";

    [WolverinePost("/status-6619/declares-422")]
    [ProducesResponseType(typeof(ProblemDetails), 422, "application/problem+json")]
    public static string Declares422(PlaceOrder6619 order) => order.Customer;

    [WolverinePost("/status-6619/conflict/plain")]
    public static string Plain() => throw new ConcurrencyException("Somebody else got there first");

    [WolverineGet("/status-6619/conflict/read")]
    public static string Read() => throw new ConcurrencyException("Somebody else got there first");

    [WolverinePost("/status-6619/conflict/dcb")]
    public static string Dcb() => throw new DcbConcurrencyException(new EventTagQuery(), 1, 2, [], null);

    [WolverinePost("/status-6619/conflict/saga")]
    public static string Saga() => throw new SagaConcurrencyException("The saga moved on");

    [WolverinePost("/status-6619/conflict/stream-collision")]
    public static string StreamCollision() => throw new ExistingStreamIdCollisionException(Guid.NewGuid());

    [WolverinePost("/status-6619/conflict/ef-core")]
    public static string EfCore() => throw new StaleWidget6619Exception();

    [WolverinePost("/status-6619/conflict/aggregate")]
    public static string Aggregate() =>
        throw new AggregateException(new ConcurrencyException("one"), new ConcurrencyException("two"));

    [WolverinePost("/status-6619/conflict/mixed")]
    public static string Mixed() =>
        throw new AggregateException(new ConcurrencyException("one"), new InvalidOperationException("two"));

    [WolverinePost("/status-6619/conflict/not-a-conflict")]
    public static string NotAConflict() => throw new InvalidOperationException("Not a conflict");

    [WolverinePost("/status-6619/cascades")]
    public static (string, RelayedConflict6619) Cascades() => ("cascaded", new RelayedConflict6619("cascaded"));

    [WolverinePost("/status-6619/conflict/relay")]
    public static Task Relay(RelayedConflict6619 command, IMessageBus bus) => bus.InvokeAsync(command);
}

public static class ValidatedOrder6619Endpoint
{
    public static ProblemDetails Validate(PlaceOrder6619 order)
        => order.Total < 0
            ? new ProblemDetails { Status = 400, Title = "The total cannot be negative" }
            : WolverineContinue.NoProblems;

    [WolverinePost("/status-6619/validated")]
    public static string Post(PlaceOrder6619 order) => order.Customer;
}

public static class RetriedConflict6619Endpoint
{
    public static readonly ConcurrentDictionary<Guid, int> Attempts = new();

    public static void Configure(HttpChain chain)
    {
        chain.OnException<ConcurrencyException>()
            .RetryWithCooldown(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1));
    }

    [WolverinePost("/status-6619/conflict/retried/{id}")]
    public static string Post(Guid id)
    {
        Attempts.AddOrUpdate(id, 1, (_, count) => count + 1);
        throw new ConcurrencyException("Still stale");
    }
}

public static class PropagatedConflict6619Endpoint
{
    public static void Configure(HttpChain chain)
    {
        chain.OnException<ConcurrencyException>().Discard();
    }

    [WolverinePost("/status-6619/conflict/propagated")]
    public static string Post() => throw new ConcurrencyException("Let it go");
}
