using System.Diagnostics;
using GreeterProtoFirstGrpc.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PingPongWithGrpc.Messages;
using Shouldly;
using Wolverine.Grpc.Client;
using Xunit;

namespace Wolverine.Grpc.Tests.Client;

/// <summary>
///     End-to-end tests for <see cref="WolverineGrpcClientPropagationInterceptor"/>. Each test
///     builds an isolated DI container with a fake <see cref="TestMessageContext"/> registered
///     as scoped <see cref="IMessageContext"/> — the interceptor reads from whatever the
///     container resolves, so a fake is sufficient to observe which fields land on the wire.
/// </summary>
[Collection("grpc-client")]
public class propagation_interceptor_tests
{
    private readonly WolverineGrpcClientFixture _fixture;

    public propagation_interceptor_tests(WolverineGrpcClientFixture fixture)
    {
        _fixture = fixture;
    }

    private ServiceProvider BuildContainer(TestMessageContext? ctx)
    {
        var services = new ServiceCollection();
        services.AddLogging();

        if (ctx != null)
        {
            services.AddScoped<IMessageContext>(_ => ctx);
            services.AddScoped<IMessageBus>(sp => sp.GetRequiredService<IMessageContext>());
        }

        services.AddWolverineGrpcClient<IHeaderEchoService>(o =>
        {
            o.Address = new Uri("http://localhost");
        }).ConfigureChannel(c => c.HttpHandler = _fixture.ServerHandler);

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task stamps_correlation_and_tenant_headers_when_message_context_is_in_scope()
    {
        var ctx = new TestMessageContext
        {
            CorrelationId = "corr-abc-123",
            TenantId = "tenant-42"
        };

        await using var provider = BuildContainer(ctx);
        using var scope = provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<IHeaderEchoService>();

        var reply = await client.Echo(new HeaderEchoRequest());

        reply.CorrelationId.ShouldBe("corr-abc-123");
        reply.TenantId.ShouldBe("tenant-42");
    }

    [Fact]
    public async Task stamps_envelope_derived_headers_when_context_has_an_envelope()
    {
        // TestMessageContext's Envelope is created from the supplied message — envelope setters are
        // public on Envelope itself, so we mutate it post-construction rather than reaching into
        // TestMessageContext's private seams.
        var message = new PingRequest();
        var ctx = new TestMessageContext(message) { CorrelationId = "corr-1" };
        var envelope = ctx.Envelope!;
        envelope.ConversationId = Guid.NewGuid();
        envelope.ParentId = "parent-operation-99";

        await using var provider = BuildContainer(ctx);
        using var scope = provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<IHeaderEchoService>();

        var reply = await client.Echo(new HeaderEchoRequest());

        reply.MessageId.ShouldBe(envelope.Id.ToString());
        reply.ConversationId.ShouldBe(envelope.ConversationId.ToString());
        reply.ParentId.ShouldBe("parent-operation-99");
    }

    [Fact]
    public async Task silently_no_ops_when_no_message_context_is_in_scope()
    {
        // No Wolverine registration — there is no IMessageContext registered. The interceptor must
        // not throw; the call goes through without Wolverine headers. Plan §5.1 design note.
        await using var provider = BuildContainer(ctx: null);
        using var scope = provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<IHeaderEchoService>();

        var reply = await client.Echo(new HeaderEchoRequest());

        reply.CorrelationId.ShouldBeNull();
        reply.TenantId.ShouldBeNull();
        reply.MessageId.ShouldBeNull();
        reply.ConversationId.ShouldBeNull();
        reply.ParentId.ShouldBeNull();
    }

    [Fact]
    public async Task propagation_can_be_disabled_per_client()
    {
        var ctx = new TestMessageContext
        {
            CorrelationId = "should-not-propagate",
            TenantId = "tenant-suppressed"
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<IMessageContext>(_ => ctx);
        services.AddScoped<IMessageBus>(sp => sp.GetRequiredService<IMessageContext>());

        services.AddWolverineGrpcClient<IHeaderEchoService>(o =>
        {
            o.Address = new Uri("http://localhost");
            o.PropagateEnvelopeHeaders = false;
        }).ConfigureChannel(c => c.HttpHandler = _fixture.ServerHandler);

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<IHeaderEchoService>();

        var reply = await client.Echo(new HeaderEchoRequest());

        reply.CorrelationId.ShouldBeNull();
        reply.TenantId.ShouldBeNull();
    }

    // GH-7016: Microsoft's client factory keeps a proto-first client's channel, and what is registered for the channel, across
    // DI scopes, so each of these calls has to read the message context of its own scope
    [Fact]
    public async Task a_proto_first_client_stamps_the_headers_of_the_scope_it_was_resolved_from()
    {
        var recorder = new RequestHeaderRecorder(_fixture.ServerHandler);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<TestMessageContext>();
        services.AddScoped<IMessageContext>(sp => sp.GetRequiredService<TestMessageContext>());

        services.AddWolverineGrpcClient<Greeter.GreeterClient>(o => o.Address = new Uri("http://localhost"))
            .HttpClientBuilder!
            .ConfigurePrimaryHttpMessageHandler(() => recorder);

        await using var provider = services.BuildServiceProvider(validateScopes: true);

        foreach (var number in new[] { 1, 2 })
        {
            await using var scope = provider.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<TestMessageContext>();
            context.CorrelationId = $"corr-{number}";
            context.TenantId = $"tenant-{number}";

            var client = scope.ServiceProvider.GetRequiredService<Greeter.GreeterClient>();
            await client.SayHelloAsync(new HelloRequest { Name = "Erik" },
                cancellationToken: TestContext.Current.CancellationToken);
        }

        recorder.ValuesOf(EnvelopeConstants.CorrelationIdKey).ShouldBe(["corr-1", "corr-2"]);
        recorder.ValuesOf(EnvelopeConstants.TenantIdKey).ShouldBe(["tenant-1", "tenant-2"]);
    }

    // GH-7073: a singleton's client comes from the root provider, which refuses to resolve the scoped IMessageContext when scopes
    // are validated, as they are in Development. Outside a handler each call sends the current trace's root id
    [Theory]
    [InlineData("Development", true)]
    [InlineData("Development", false)]
    [InlineData("Production", true)]
    [InlineData("Production", false)]
    public async Task a_client_held_by_a_singleton_stamps_a_correlation_id_for_each_call(string environment, bool protoFirst)
    {
        var recorder = new RequestHeaderRecorder(_fixture.ServerHandler);
        using var host = await StartWolverineAsync(environment, recorder);
        var singleton = host.Services.GetRequiredService<SingletonWithClients>();

        var traces = new List<string?>();
        foreach (var number in new[] { 1, 2 })
        {
            using var activity = new Activity($"call-{number}").SetIdFormat(ActivityIdFormat.W3C);
            activity.SetParentId(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom());
            activity.Start();
            traces.Add(activity.RootId);

            await singleton.CallAsync(protoFirst, TestContext.Current.CancellationToken);
        }

        recorder.ValuesOf(EnvelopeConstants.CorrelationIdKey).ShouldBe(traces);
        recorder.ValuesOf(EnvelopeConstants.IdKey).ShouldBe([null, null]);
    }

    [Fact]
    public async Task a_client_from_a_scope_stamps_the_headers_of_that_scope_in_a_wolverine_application()
    {
        var recorder = new RequestHeaderRecorder(_fixture.ServerHandler);
        using var host = await StartWolverineAsync("Development", recorder);

        await using var scope = host.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IMessageContext>();
        context.CorrelationId = "corr-of-the-scope";
        context.TenantId = "tenant-of-the-scope";

        var clients = ActivatorUtilities.CreateInstance<SingletonWithClients>(scope.ServiceProvider);
        await clients.CallAsync(protoFirst: true, TestContext.Current.CancellationToken);
        await clients.CallAsync(protoFirst: false, TestContext.Current.CancellationToken);

        recorder.ValuesOf(EnvelopeConstants.CorrelationIdKey).ShouldBe(["corr-of-the-scope", "corr-of-the-scope"]);
        recorder.ValuesOf(EnvelopeConstants.TenantIdKey).ShouldBe(["tenant-of-the-scope", "tenant-of-the-scope"]);
    }

    private static Task<IHost> StartWolverineAsync(string environment, RequestHeaderRecorder recorder)
    {
        return Host.CreateDefaultBuilder()
            .UseEnvironment(environment)
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();

                opts.Services.AddWolverineGrpcClient<Greeter.GreeterClient>(o => o.Address = new Uri("http://localhost"))
                    .HttpClientBuilder!
                    .ConfigurePrimaryHttpMessageHandler(() => recorder);

                opts.Services.AddWolverineGrpcClient<IHeaderEchoService>(o => o.Address = new Uri("http://localhost"))
                    .ConfigureChannel(c => c.HttpHandler = recorder);

                opts.Services.AddSingleton<SingletonWithClients>();
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    private class SingletonWithClients(Greeter.GreeterClient greeter, IHeaderEchoService echo)
    {
        public async Task CallAsync(bool protoFirst, CancellationToken token)
        {
            if (protoFirst)
            {
                await greeter.SayHelloAsync(new HelloRequest { Name = "Erik" }, cancellationToken: token);
            }
            else
            {
                await echo.Echo(new HeaderEchoRequest());
            }
        }
    }

    private class RequestHeaderRecorder(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly List<Dictionary<string, string>> _requests = [];

        // One value for each request, null where the header was missing
        public string?[] ValuesOf(string header) => _requests.Select(x => x.GetValueOrDefault(header)).ToArray();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            _requests.Add(request.Headers.ToDictionary(x => x.Key, x => string.Join(",", x.Value)));
            return base.SendAsync(request, token);
        }
    }
}
