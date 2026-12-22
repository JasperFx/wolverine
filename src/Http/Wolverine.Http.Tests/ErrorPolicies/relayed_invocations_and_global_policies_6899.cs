using Alba;
using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Xunit;

namespace Wolverine.Http.Tests.ErrorPolicies;

/// <summary>
///     GH-6899. One application-wide <c>RetryTimes(2)</c> applies to message handlers and, since 7.2, to HTTP endpoints.
///     An endpoint that relays its request with <c>InvokeAsync()</c> got the rule twice: the handler used up its
///     retries, then the endpoint ran the whole request again, starting the handler's retries over. Nine runs, not three.
///     The endpoint now passes over the application-wide rules for an exception the handler's policies were already
///     applied to. Each policy alone still does what it always did.
/// </summary>
public class relayed_invocations_and_global_policies_6899 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    private static readonly Type[] theEndpoints =
    [
        typeof(RelayingChargeEndpoint), typeof(ThrowingChargeEndpoint), typeof(RelayingChargeWithItsOwnRetryEndpoint),
        typeof(RelayingRefusedChargeEndpoint), typeof(RelayingFlakyChargeEndpoint)
    ];

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            // The endpoints are found in this assembly, and the one message handler is named
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RelayedChargeHandler));
            opts.Discovery.IncludeType(typeof(RefusedChargeHandler)).IncludeType(typeof(FlakyChargeHandler));
            opts.Discovery.IncludeAssembly(typeof(relayed_invocations_and_global_policies_6899).Assembly);

            #region sample_one_application_wide_retry_for_handlers_and_endpoints

            // One attempt and two retries, for a message handler and for an HTTP endpoint alike. An endpoint that
            // relays its request with InvokeAsync() does not retry what the handler's own retries already gave up on
            opts.Policies.OnException<GatewayDownException>().RetryTimes(2);

            #endregion

            // Application-wide actions that end the request rather than run it again still apply to a relayed failure,
            // as they did before GH-6899: on their own, and after the retries the handler already ran
            opts.Policies.OnException<GatewayRefusedException>().RespondWithProblemDetails(503);
            opts.Policies.OnException<GatewayFlakyException>().RetryTimes(2).Then.RespondWithProblemDetails(502);
        });

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app =>
        {
            app.MapWolverineEndpoints(opts =>
            {
                // GH-6879. These tests are about how many times things run, not about the retry budget
                opts.RetryBudget = TimeSpan.FromMinutes(1);

                opts.CustomizeHttpEndpointDiscovery(q =>
                {
                    q.Includes.WithCondition("A GH-6899 endpoint", type => theEndpoints.Contains(type));
                    q.Excludes.WithCondition("Not a GH-6899 endpoint", type => !theEndpoints.Contains(type));
                });
            });
        });
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    private async Task postAsync(string url, RelayedCharge charge)
    {
        try
        {
            await theHost.Scenario(x =>
            {
                x.Post.Json(charge).ToUrl(url);
                x.StatusCodeShouldBe(500);
            });
        }
        catch (GatewayDownException)
        {
            // The test server may throw the exception that escaped the endpoint rather than answer 500
        }
    }

    private async Task<int> problemStatusAsync(string url, RelayedCharge charge, int status)
    {
        var result = await theHost.Scenario(x =>
        {
            x.Post.Json(charge).ToUrl(url);
            x.StatusCodeShouldBe(status);
            x.ContentTypeShouldBe("application/problem+json");
        });

        return (await result.ReadAsJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>())!.Status!.Value;
    }

    [Fact]
    public async Task an_application_wide_response_still_answers_a_relayed_failure()
    {
        var charge = new RelayedCharge(Guid.NewGuid().ToString());

        (await problemStatusAsync("/gh-6899/relay-refused", charge, 503)).ShouldBe(503);
        Attempts.Count(charge.Id).ShouldBe(1);
    }

    [Fact]
    public async Task an_application_wide_response_after_retries_answers_once_the_handlers_retries_are_spent()
    {
        var charge = new RelayedCharge(Guid.NewGuid().ToString());

        (await problemStatusAsync("/gh-6899/relay-flaky", charge, 502)).ShouldBe(502);

        // The handler's own three runs, not nine: only the retries are left out for the relayed failure
        Attempts.Count(charge.Id).ShouldBe(3);
    }

    [Fact]
    public async Task invoking_the_handler_runs_it_three_times()
    {
        var charge = new RelayedCharge(Guid.NewGuid().ToString());

        await Should.ThrowAsync<GatewayDownException>(() => theHost.MessageBus().InvokeAsync(charge));

        Attempts.Count(charge.Id).ShouldBe(3);
    }

    [Fact]
    public async Task posting_to_an_endpoint_that_relays_runs_the_handler_three_times()
    {
        var charge = new RelayedCharge(Guid.NewGuid().ToString());

        await postAsync("/gh-6899/relay", charge);

        // Not nine: the endpoint does not start the handler's retries over
        Attempts.Count(charge.Id).ShouldBe(3);
    }

    [Fact]
    public async Task the_application_wide_rule_still_retries_an_endpoint_that_throws_itself()
    {
        var charge = new RelayedCharge(Guid.NewGuid().ToString());

        await postAsync("/gh-6899/throw", charge);

        Attempts.Count(charge.Id).ShouldBe(3);
    }

    [Fact]
    public async Task an_endpoints_own_retry_still_applies_to_a_relayed_failure()
    {
        var charge = new RelayedCharge(Guid.NewGuid().ToString());

        await postAsync("/gh-6899/relay-with-retry", charge);

        // The endpoint asked for one retry of its own, and each of its two attempts runs the handler three times
        Attempts.Count(charge.Id).ShouldBe(6);
    }
}

public record RelayedCharge(string Id);

public class GatewayDownException : Exception;

public static class RelayedChargeHandler
{
    public static void Handle(RelayedCharge charge)
    {
        Attempts.Next(charge.Id);
        throw new GatewayDownException();
    }
}

public static class RelayingChargeEndpoint
{
    [WolverinePost("/gh-6899/relay")]
    public static Task Post(RelayedCharge charge, IMessageBus bus) => bus.InvokeAsync(charge);
}

public static class ThrowingChargeEndpoint
{
    [WolverinePost("/gh-6899/throw")]
    public static void Post(RelayedCharge charge)
    {
        Attempts.Next(charge.Id);
        throw new GatewayDownException();
    }
}

public static class RelayingChargeWithItsOwnRetryEndpoint
{
    [RetryNow(typeof(GatewayDownException), 0)]
    [WolverinePost("/gh-6899/relay-with-retry")]
    public static Task Post(RelayedCharge charge, IMessageBus bus) => bus.InvokeAsync(charge);
}

public record RefusedCharge(string Id);

public record FlakyCharge(string Id);

public class GatewayRefusedException : Exception;

public class GatewayFlakyException : Exception;

public static class RefusedChargeHandler
{
    public static void Handle(RefusedCharge charge)
    {
        Attempts.Next(charge.Id);
        throw new GatewayRefusedException();
    }
}

public static class FlakyChargeHandler
{
    public static void Handle(FlakyCharge charge)
    {
        Attempts.Next(charge.Id);
        throw new GatewayFlakyException();
    }
}

public static class RelayingRefusedChargeEndpoint
{
    [WolverinePost("/gh-6899/relay-refused")]
    public static Task Post(RelayedCharge charge, IMessageBus bus) => bus.InvokeAsync(new RefusedCharge(charge.Id));
}

public static class RelayingFlakyChargeEndpoint
{
    [WolverinePost("/gh-6899/relay-flaky")]
    public static Task Post(RelayedCharge charge, IMessageBus bus) => bus.InvokeAsync(new FlakyCharge(charge.Id));
}
