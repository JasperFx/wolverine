using Alba;
using JasperFx;
using JasperFx.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Shouldly;
using Swashbuckle.AspNetCore.Swagger;
using JasperFx.CodeGeneration.Model;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Xunit;

namespace Wolverine.Http.Tests.ErrorPolicies;

/// <summary>
///     GH-6575. The shared error policy grammar on HTTP endpoints, with no persistence: retries at each level and their
///     precedence, the attempt cap, the retry budget, Discard() and the other HTTP actions, a fresh container scope per
///     attempt, and the responses as the OpenAPI document describes them.
/// </summary>
public class http_error_policies_end_to_end : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    private static readonly Type[] theEndpoints =
    [
        typeof(GlobalRetryEndpoint), typeof(HttpRetryEndpoint), typeof(EndpointRetryEndpoint),
        typeof(CappedRetryEndpoint), typeof(EndpointPrecedenceEndpoint), typeof(HttpPrecedenceEndpoint),
        typeof(GlobalPrecedenceEndpoint), typeof(PropagatingEndpoint), typeof(CooldownEndpoint),
        typeof(SlowCooldownEndpoint), typeof(OnExceptionFirstEndpoint), typeof(NeverRetriedEndpoint),
        typeof(FreshScopeEndpoint)
    ];

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeAssembly(typeof(http_error_policies_end_to_end).Assembly);

            // IScopedProbe is built by a lambda, so it is resolved from the request's container, which is the point
            opts.ServiceLocationPolicy = ServiceLocationPolicy.AlwaysAllowed;

            // Message-only, and first: passed over for a request, and the next rule decides
            opts.Policies.OnAnyException().MoveToErrorQueue();
            opts.Policies.OnException<NeverRetriedException>().Requeue();

            opts.Policies.OnException<GlobalRetryException>().RetryTimes(2);
            opts.Policies.OnException<PrecedenceException>().RespondWithProblemDetails(503);
        });

        builder.Services.AddWolverineHttp();
        builder.Services.AddScoped<IScopedProbe>(_ => new ScopedProbe());
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(x =>
            x.SwaggerDoc("default", new OpenApiInfo { Title = "Error policies", Version = "default" }));

        theHost = await AlbaHost.For(builder, app =>
        {
            // Set before Wolverine runs, so a retry must keep it
            app.Use((context, next) =>
            {
                context.Response.Headers["x-outer"] = "kept";
                return next(context);
            });

            app.MapWolverineEndpoints(opts =>
            {
                // GH-6879. These tests are about what a retry does, not about the retry budget. A request's first
                // attempt on a cold host builds the endpoint's code, which alone can take longer than
                // the default 2 seconds on a busy CI runner, and then nothing is retried
                opts.RetryBudget = TimeSpan.FromMinutes(1);

                opts.OnException<HttpRetryException>().RetryWithCooldown(10.Milliseconds(), 10.Milliseconds());
                opts.OnException<HttpLevelException>().RespondWithProblemDetails(429);

                opts.CustomizeHttpEndpointDiscovery(q =>
                    q.Excludes.WithCondition("Not an error policy endpoint", type => !theEndpoints.Contains(type)));
            });
        });
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    private static ErrorPolicyRequest request(int failTimes) => new(Guid.NewGuid().ToString(), failTimes);

    private async Task<string> succeeds(string url, ErrorPolicyRequest request)
    {
        var result = await theHost.Scenario(x =>
        {
            x.Post.Json(request).ToUrl(url);
            x.StatusCodeShouldBe(200);
        });

        return await result.ReadAsTextAsync();
    }

    private async Task<ProblemDetails> problem(string url, ErrorPolicyRequest request, int status)
    {
        var result = await theHost.Scenario(x =>
        {
            x.Post.Json(request).ToUrl(url);
            x.StatusCodeShouldBe(status);
            x.ContentTypeShouldBe("application/problem+json");
        });

        return (await result.ReadAsJsonAsync<ProblemDetails>())!;
    }

    /// <summary>The exception escaped the endpoint: the test server either answers 500 or throws it</summary>
    private async Task<string> escapes(string url, ErrorPolicyRequest request)
    {
        try
        {
            var result = await theHost.Scenario(x =>
            {
                x.Post.Json(request).ToUrl(url);
                x.StatusCodeShouldBe(500);
            });

            return await result.ReadAsTextAsync();
        }
        catch (Exception e)
        {
            return e.ToString();
        }
    }

    [Fact]
    public async Task a_global_retry_policy_retries_an_http_request()
    {
        var r = request(2);
        (await succeeds("/error-policies/global-retry", r)).ShouldBe("attempt 3");
        Attempts.Count(r.Id).ShouldBe(3);
    }

    [Fact]
    public async Task the_global_retries_run_out()
    {
        var r = request(3);
        (await escapes("/error-policies/global-retry", r)).ShouldContain(nameof(GlobalRetryException));
        Attempts.Count(r.Id).ShouldBe(3);
    }

    [Fact]
    public async Task an_http_retry_policy_from_map_wolverine_endpoints()
    {
        var r = request(2);
        (await succeeds("/error-policies/http-retry", r)).ShouldBe("attempt 3");
    }

    [Fact]
    public async Task an_endpoint_retry_attribute()
    {
        var r = request(3);
        (await succeeds("/error-policies/endpoint-retry", r)).ShouldBe("attempt 4");
    }

    [Fact]
    public async Task maximum_attempts_on_the_endpoint_caps_the_global_retries()
    {
        var r = request(2);
        (await escapes("/error-policies/capped", r)).ShouldContain(nameof(GlobalRetryException));
        Attempts.Count(r.Id).ShouldBe(2);
    }

    [Fact]
    public async Task the_endpoint_rule_wins()
    {
        // The exception matches all three levels' rules
        (await problem("/error-policies/precedence/endpoint", request(1), 418)).Status.ShouldBe(418);
    }

    [Fact]
    public async Task the_map_wolverine_endpoints_rule_beats_the_global_one()
    {
        (await problem("/error-policies/precedence/http", request(1), 429)).Status.ShouldBe(429);
    }

    [Fact]
    public async Task the_global_rule_applies_when_nothing_more_specific_does()
    {
        (await problem("/error-policies/precedence/global", request(1), 503)).Status.ShouldBe(503);
    }

    [Fact]
    public async Task discard_lets_the_exception_propagate()
    {
        var r = request(1);
        (await escapes("/error-policies/propagate", r)).ShouldContain(nameof(PropagatedException));
        Attempts.Count(r.Id).ShouldBe(1);
    }

    [Fact]
    public async Task a_cooldown_past_the_budget_ends_the_retries_and_runs_the_next_action()
    {
        // The first request to an endpoint builds its code, which is time out of the budget
        await succeeds("/error-policies/cooldown", request(0));

        var r = request(5);
        var started = DateTimeOffset.UtcNow;

        (await problem("/error-policies/cooldown", r, 503)).Status.ShouldBe(503);

        // One retry after 50ms; the 5 second cooldown was never waited out
        Attempts.Count(r.Id).ShouldBe(2);
        (DateTimeOffset.UtcNow - started).ShouldBeLessThan(4.Seconds());
    }

    [Fact]
    public async Task a_cancelled_request_stops_retrying()
    {
        var r = request(5);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(300.Milliseconds());
        var started = DateTimeOffset.UtcNow;

        // The 20 second cooldown is inside the endpoint's budget, but the client gives up
        var client = theHost.Server.CreateClient();
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await client.PostAsync("/error-policies/slow-cooldown", JsonContent(r), cancellation.Token));

        // Give the server side a moment to notice the abort and stop waiting
        for (var i = 0; i < 40 && Attempts.Count(r.Id) == 0; i++) await Task.Delay(25, TestContext.Current.CancellationToken);

        (DateTimeOffset.UtcNow - started).ShouldBeLessThan(10.Seconds());
        Attempts.Count(r.Id).ShouldBe(1);
    }

    private static HttpContent JsonContent(object body) => System.Net.Http.Json.JsonContent.Create(body);

    [Fact]
    public async Task the_endpoints_own_on_exception_has_the_first_say()
    {
        var r = request(1);
        await theHost.Scenario(x =>
        {
            x.Post.Json(r).ToUrl("/error-policies/on-exception-first");
            x.StatusCodeShouldBe(299);
        });

        Attempts.Count(r.Id).ShouldBe(1);
    }

    [Fact]
    public async Task message_only_global_rules_are_passed_over()
    {
        var r = request(1);
        (await escapes("/error-policies/never-retried", r)).ShouldContain(nameof(NeverRetriedException));
        Attempts.Count(r.Id).ShouldBe(1);
    }

    [Fact]
    public async Task each_attempt_runs_in_a_fresh_container_scope_with_a_clean_response()
    {
        var r = request(2);

        var result = await theHost.Scenario(x =>
        {
            x.Post.Json(r).ToUrl("/error-policies/fresh-scope");
            x.StatusCodeShouldBe(200);
        });

        (await result.ReadAsTextAsync()).ShouldBe("attempt 3");

        // A scoped service is built again for every attempt
        Attempts.Notes(r.Id).Distinct().Count().ShouldBe(3);

        // What the failed attempts wrote to the response is gone, and what was there before them is not
        result.Context.Response.Headers.ContainsKey("x-failed-attempt").ShouldBeFalse();
        result.Context.Response.Headers["x-outer"].ToString().ShouldBe("kept");
    }

    [Fact]
    public void the_rules_that_apply_are_listed_most_specific_first()
    {
        var graph = theHost.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!;

        graph.ChainFor("POST", "/error-policies/endpoint-retry")!.ErrorPolicies!.Rules
            .Select(x => x.Level).Distinct()
            .ShouldBe([HttpErrorPolicyLevel.Endpoint, HttpErrorPolicyLevel.Http, HttpErrorPolicyLevel.Global]);

        graph.ChainFor("POST", "/error-policies/global-retry")!.ErrorPolicies.ShouldNotBeNull();
        graph.ChainFor("POST", "/error-policies/global-retry")!.ErrorPolicies!.Rules
            .Select(x => x.Level).Distinct()
            .ShouldBe([HttpErrorPolicyLevel.Http, HttpErrorPolicyLevel.Global]);
    }

    [Fact]
    public void every_response_an_http_action_can_give_is_in_the_endpoint_metadata()
    {
        var graph = theHost.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!;
        var chain = graph.ChainFor("POST", "/error-policies/precedence/endpoint")!;

        var statuses = chain.Endpoint!.Metadata.OfType<IProducesResponseTypeMetadata>()
            .Where(x => x.Type == typeof(ProblemDetails))
            .Select(x => x.StatusCode)
            .ToArray();

        statuses.ShouldContain(418);
        statuses.ShouldContain(429);
        statuses.ShouldContain(503);
    }

    [Fact]
    public async Task the_openapi_document_describes_the_responses_of_the_error_policies()
    {
        var document = theHost.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("default");

        var endpoint = document.Paths["/error-policies/precedence/endpoint"].Operations![HttpMethod.Post];
        foreach (var status in new[] { "418", "429", "503" })
        {
            endpoint.Responses!.Keys.ShouldContain(status);
            endpoint.Responses[status].Content!.Keys.ShouldContain("application/problem+json");
        }

        // The cooldown endpoint's only HTTP response is the 503 its rule answers with once the retries are over
        var cooldown = document.Paths["/error-policies/cooldown"].Operations![HttpMethod.Post];
        cooldown.Responses!.Keys.ShouldContain("503");

        // A retry adds no response of its own, but the MapWolverineEndpoints() and global responses could answer for
        // any endpoint, so every endpoint they reach describes them. The 418 is one endpoint's own
        var retry = document.Paths["/error-policies/endpoint-retry"].Operations![HttpMethod.Post];
        retry.Responses!.Keys.ShouldNotContain("418");
        retry.Responses.Keys.ShouldContain("429");
        retry.Responses.Keys.ShouldContain("503");
        await Task.CompletedTask;
    }
}
