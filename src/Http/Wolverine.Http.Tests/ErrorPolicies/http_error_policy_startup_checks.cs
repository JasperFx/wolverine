using Alba;
using JasperFx;
using JasperFx.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Xunit;

namespace Wolverine.Http.Tests.ErrorPolicies;

// GH-6575. Error policies that cannot work on an HTTP endpoint are refused when the application starts, not on the
// first request that fails. Every endpoint here is [WolverineIgnore]d, so only the host that asks for it maps it

public record StartupCheckRequest(string Name);

public record UnhandledDeferredRequest(string Name);

public record BufferedDeferredRequest(string Name);

public static class BufferedDeferredRequestHandler
{
    public static void Handle(BufferedDeferredRequest request)
    {
    }
}

[WolverineIgnore]
public static class ScheduleRetryOnEndpoint
{
    [ScheduleRetry(typeof(DivideByZeroException), 5)]
    [WolverinePost("/startup-checks/schedule-retry")]
    public static string Post(StartupCheckRequest request) => request.Name;
}

[WolverineIgnore]
public static class RequeueOnEndpoint
{
    [RequeueOn(typeof(DivideByZeroException))]
    [WolverinePost("/startup-checks/requeue")]
    public static string Post(StartupCheckRequest request) => request.Name;
}

[WolverineIgnore]
public static class MoveToErrorQueueOnEndpoint
{
    [MoveToErrorQueueOn(typeof(DivideByZeroException))]
    [WolverinePost("/startup-checks/error-queue")]
    public static string Post(StartupCheckRequest request) => request.Name;
}

[WolverineIgnore]
public static class DeferWithoutABodyEndpoint
{
    [DeferToMessageOn(typeof(DivideByZeroException))]
    [WolverinePost("/startup-checks/defer/{name}")]
    public static string Post(string name) => name;
}

[WolverineIgnore]
public static class DeferWithoutAHandlerEndpoint
{
    [DeferToMessageOn(typeof(DivideByZeroException))]
    [WolverinePost("/startup-checks/defer-unhandled")]
    public static string Post(UnhandledDeferredRequest request) => request.Name;
}

[WolverineIgnore]
public static class DeferToABufferedQueueEndpoint
{
    [DeferToMessageOn(typeof(DivideByZeroException))]
    [WolverinePost("/startup-checks/defer-buffered")]
    public static string Post(BufferedDeferredRequest request) => request.Name;
}

[WolverineIgnore]
public static class HarmlessStartupCheckEndpoint
{
    [WolverinePost("/startup-checks/harmless")]
    public static string Post(StartupCheckRequest request) => request.Name;
}

public class http_error_policy_startup_checks
{
    private static async Task<IAlbaHost> startAsync(Type endpoint, Action<WolverineOptions>? configure = null,
        Action<WolverineHttpOptions>? http = null)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(BufferedDeferredRequestHandler));
            opts.Discovery.IncludeAssembly(typeof(http_error_policy_startup_checks).Assembly);
            configure?.Invoke(opts);
        });

        builder.Services.AddWolverineHttp();

        return await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Includes.WithCondition("The endpoint under test", type => type == endpoint);
                q.Excludes.WithCondition("Not the endpoint under test", type => type != endpoint);
            });

            http?.Invoke(opts);
        }));
    }

    private static async Task<string> refused(Type endpoint, Action<WolverineOptions>? configure = null,
        Action<WolverineHttpOptions>? http = null)
    {
        var e = await Should.ThrowAsync<Exception>(async () =>
        {
            await using var host = await startAsync(endpoint, configure, http);
        });

        var invalid = e as InvalidHttpErrorPolicyException ?? e.InnerException as InvalidHttpErrorPolicyException;
        invalid.ShouldNotBeNull(e.ToString());
        return invalid.Message;
    }

    [Theory]
    [InlineData(typeof(ScheduleRetryOnEndpoint), "Schedule")]
    [InlineData(typeof(RequeueOnEndpoint), "Requeue")]
    [InlineData(typeof(MoveToErrorQueueOnEndpoint), "error queue")]
    public async Task a_message_only_attribute_on_an_endpoint_is_refused(Type endpoint, string action)
    {
        var message = await refused(endpoint);
        message.ShouldContain(action, Case.Insensitive);
        message.ShouldContain("only applies to message handlers");
        message.ShouldContain(endpoint.Name);
    }

    [Fact]
    public async Task a_message_only_action_declared_for_every_endpoint_is_refused()
    {
        var message = await refused(typeof(HarmlessStartupCheckEndpoint),
            http: opts => opts.OnException<DivideByZeroException>().Requeue());

        message.ShouldContain("MapWolverineEndpoints()");
    }

    [Fact]
    public async Task a_message_only_action_in_the_shared_policies_is_fine()
    {
        await using var host = await startAsync(typeof(HarmlessStartupCheckEndpoint),
            opts => opts.Policies.OnException<DivideByZeroException>().ScheduleRetry(5.Seconds()));
    }

    [Fact]
    public async Task deferring_every_endpoints_requests_is_refused()
    {
        (await refused(typeof(HarmlessStartupCheckEndpoint),
                http: opts => opts.OnException<DivideByZeroException>().DeferToMessage()))
            .ShouldContain("Declare it on those endpoints instead");

        (await refused(typeof(HarmlessStartupCheckEndpoint),
                opts => opts.Policies.OnException<DivideByZeroException>().DeferToMessage()))
            .ShouldContain("opts.Policies");
    }

    [Fact]
    public async Task deferring_needs_a_json_request_body()
    {
        (await refused(typeof(DeferWithoutABodyEndpoint))).ShouldContain("no JSON request body");
    }

    [Fact]
    public async Task deferring_needs_a_message_handler()
    {
        (await refused(typeof(DeferWithoutAHandlerEndpoint))).ShouldContain("no message handler");
    }

    [Fact]
    public async Task deferring_needs_a_durable_local_queue()
    {
        (await refused(typeof(DeferToABufferedQueueEndpoint))).ShouldContain("not durable");
    }

    [Fact]
    public async Task an_application_without_error_policies_runs_its_endpoints_as_before()
    {
        await using var host = await startAsync(typeof(HarmlessStartupCheckEndpoint));
        var graph = host.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!;

        graph.ChainFor("POST", "/startup-checks/harmless")!.ErrorPolicies.ShouldBeNull();

        await host.Scenario(x =>
        {
            x.Post.Json(new StartupCheckRequest("plain")).ToUrl("/startup-checks/harmless");
            x.ContentShouldBe("plain");
        });
    }
}
