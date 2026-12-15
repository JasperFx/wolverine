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
// first request that fails: the DeferToMessage() checks. GH-6627: message-only actions are no longer refused. Every
// endpoint here is [WolverineIgnore]d, so only the host that asks for it maps it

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
public static class MessageOnlyActionsInConfigureEndpoint
{
    public static void Configure(HttpChain chain)
    {
        chain.OnException<DivideByZeroException>().ScheduleRetry(5.Seconds());
        chain.OnException<InvalidOperationException>().Requeue();
        chain.OnException<ArgumentException>().MoveToErrorQueue();
    }

    [WolverinePost("/startup-checks/configure")]
    public static string Post(StartupCheckRequest request) => request.Name;
}

public class MessageOnlyActionsPolicy : IHttpPolicy
{
    public void Apply(IReadOnlyList<HttpChain> chains, JasperFx.CodeGeneration.GenerationRules rules,
        JasperFx.IServiceContainer container)
    {
        foreach (var chain in chains)
        {
            chain.OnException<DivideByZeroException>().ScheduleRetry(5.Seconds()).Then.MoveToErrorQueue();
            chain.OnException<InvalidOperationException>().Requeue();
        }
    }
}

public static class ConcurrencyAttempts
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> _attempts = new();

    public static void Record(Guid id) => _attempts.AddOrUpdate(id, 1, (_, count) => count + 1);

    public static int Count(Guid id) => _attempts.TryGetValue(id, out var count) ? count : 0;
}

[WolverineIgnore]
public static class ExpectedVersionCommandEndpoint
{
    // The command carries the version it expects, so a retry can never succeed: answer 409 at once
    [MoveToErrorQueueOn(typeof(ConcurrencyException))]
    [WolverinePost("/startup-checks/expected-version/{id}")]
    public static string Post(Guid id)
    {
        ConcurrencyAttempts.Record(id);
        throw new ConcurrencyException("Expected version 3, but the stream is at version 4");
    }
}

[WolverineIgnore]
public static class RetriedConcurrencyCommandEndpoint
{
    [WolverinePost("/startup-checks/retried-version/{id}")]
    public static string Post(Guid id)
    {
        ConcurrencyAttempts.Record(id);
        throw new ConcurrencyException("Somebody else got there first");
    }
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

    // GH-6627. A message-only action declared for HTTP is not refused any more: scheduled retries and requeues are
    // passed over for a request, and MoveToErrorQueue() lets the exception bubble up

    [Theory]
    [InlineData(typeof(ScheduleRetryOnEndpoint), "/startup-checks/schedule-retry")]
    [InlineData(typeof(RequeueOnEndpoint), "/startup-checks/requeue")]
    [InlineData(typeof(MoveToErrorQueueOnEndpoint), "/startup-checks/error-queue")]
    public async Task a_message_only_attribute_on_an_endpoint_starts_cleanly(Type endpoint, string route)
    {
        await using var host = await startAsync(endpoint);

        await host.Scenario(x =>
        {
            x.Post.Json(new StartupCheckRequest("fine")).ToUrl(route);
            x.ContentShouldBe("fine");
        });
    }

    [Fact]
    public async Task a_message_only_action_in_configure_starts_cleanly()
    {
        await using var host = await startAsync(typeof(MessageOnlyActionsInConfigureEndpoint));

        host.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!
            .ChainFor("POST", "/startup-checks/configure")!.ErrorPolicies.ShouldNotBeNull();
    }

    [Fact]
    public async Task a_message_only_action_in_an_http_policy_starts_cleanly()
    {
        await using var host = await startAsync(typeof(HarmlessStartupCheckEndpoint),
            http: opts => opts.AddPolicy<MessageOnlyActionsPolicy>());

        await host.Scenario(x =>
        {
            x.Post.Json(new StartupCheckRequest("fine")).ToUrl("/startup-checks/harmless");
            x.ContentShouldBe("fine");
        });
    }

    [Fact]
    public async Task a_message_only_action_declared_for_every_endpoint_starts_cleanly()
    {
        await using var host = await startAsync(typeof(HarmlessStartupCheckEndpoint), http: opts =>
        {
            opts.OnException<DivideByZeroException>().Requeue();
            opts.OnException<InvalidOperationException>().ScheduleRetry(5.Seconds());
            opts.OnException<ArgumentException>().MoveToErrorQueue();
        });

        await host.Scenario(x =>
        {
            x.Post.Json(new StartupCheckRequest("fine")).ToUrl("/startup-checks/harmless");
            x.ContentShouldBe("fine");
        });
    }

    [Fact]
    public async Task move_to_error_queue_on_an_endpoint_opts_out_of_the_global_concurrency_retry_and_answers_409()
    {
        // The ai-skills concurrency guidance: one application-wide rule, and a per-command opt-out for a command that
        // carries the version it expects, since a retry can never succeed
        await using var host = await startAsync(typeof(ExpectedVersionCommandEndpoint), withGlobalConcurrencyRetries);
        var id = Guid.NewGuid();

        var result = await host.Scenario(x =>
        {
            x.Post.Url($"/startup-checks/expected-version/{id}");
            x.StatusCodeShouldBe(409);
            x.ContentTypeShouldBe("application/problem+json");
        });

        (await result.ReadAsTextAsync()).ShouldContain("Conflict");
        ConcurrencyAttempts.Count(id).ShouldBe(1);
    }

    [Fact]
    public async Task without_the_opt_out_the_global_concurrency_retries_run_before_the_409()
    {
        await using var host = await startAsync(typeof(RetriedConcurrencyCommandEndpoint), withGlobalConcurrencyRetries);
        var id = Guid.NewGuid();

        await host.Scenario(x =>
        {
            x.Post.Url($"/startup-checks/retried-version/{id}");
            x.StatusCodeShouldBe(409);
        });

        // The first attempt and the three cooldown retries; the scheduled retry and the error queue are passed over
        ConcurrencyAttempts.Count(id).ShouldBe(4);
    }

    private static void withGlobalConcurrencyRetries(WolverineOptions opts)
    {
        opts.Policies.OnException<ConcurrencyException>()
            .RetryWithCooldown(1.Milliseconds(), 1.Milliseconds(), 1.Milliseconds())
            .Then.ScheduleRetry(5.Seconds())
            .Then.MoveToErrorQueue();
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
