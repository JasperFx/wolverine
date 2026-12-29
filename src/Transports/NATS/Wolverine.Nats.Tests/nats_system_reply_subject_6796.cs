using System.Text;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NATS.Client.Core;
using Shouldly;
using Testcontainers.Nats;
using Wolverine.Nats.Internal;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.Nats.Tests;

public record AclPing(string Text);

public record AclPong(string Text);

public static class AclPingHandler
{
    public static AclPong Handle(AclPing ping) => new("pong to " + ping.Text);
}

/// <summary>
/// GH-6796. Against a nats-server whose "app" user may only subscribe under <c>app.&gt;</c> (and <c>_INBOX.&gt;</c>),
/// the way an operator scopes an account. The system reply subject, <c>wolverine.response.{service}.{node}</c>, is
/// outside that namespace, so the server refuses the SUB.
/// </summary>
[Collection("NATS Integration")]
[Trait("Category", "Integration")]
public class nats_system_reply_subject_6796 : IAsyncLifetime
{
    private const string ConfigPath = "/etc/nats/acl.conf";
    private readonly ITestOutputHelper _output;
    private NatsContainer _server = null!;
    private string _url = null!;
    private readonly string _subject = $"app.requests.{Guid.NewGuid():N}";

    public nats_system_reply_subject_6796(ITestOutputHelper output)
    {
        _output = output;
    }

    public async ValueTask InitializeAsync()
    {
        _server = new NatsBuilder()
            .WithImage(NatsContainerFixture.NatsImage)
            .WithResourceMapping(Encoding.UTF8.GetBytes(
                """
                authorization {
                  users = [
                    { user: app, password: app-secret, permissions: { publish: ">", subscribe: ["app.>", "_INBOX.>"] } }
                    { user: responder, password: responder-secret }
                  ]
                }
                """), ConfigPath)
            .WithCommand("--config", ConfigPath)
            .Build();

        await _server.StartAsync(TestContext.Current.CancellationToken);
        _url = _server.GetConnectionString();
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
    }

    private Task<IHost> startAppAsync(Action<NatsTransportExpression>? configure = null,
        Action<WolverineOptions>? more = null)
    {
        return Host.CreateDefaultBuilder()
            .ConfigureLogging(l => l.AddXunitLogging(_output))
            .UseWolverine(opts =>
            {
                opts.ServiceName = "AclApp";
                opts.Discovery.DisableConventionalDiscovery();
                opts.Policies.DisableConventionalLocalRouting();

                var nats = opts.UseNats(_url).WithCredentials("app", "app-secret");
                opts.Transports.GetOrCreate<NatsTransport>().Configuration.EnableJetStream = false;
                configure?.Invoke(nats);

                opts.PublishMessage<AclPing>().ToNatsSubject(_subject);
                more?.Invoke(opts);
            })
            .StartAsync(TestContext.Current.CancellationToken);
    }

    private Task<IHost> startResponderAsync()
    {
        return Host.CreateDefaultBuilder()
            .ConfigureLogging(l => l.AddXunitLogging(_output))
            .UseWolverine(opts =>
            {
                opts.ServiceName = "AclResponder";
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(AclPingHandler));

                opts.UseNats(_url).WithCredentials("responder", "responder-secret");
                opts.Transports.GetOrCreate<NatsTransport>().Configuration.EnableJetStream = false;
                opts.ListenToNatsSubject(_subject);
            })
            .StartAsync(TestContext.Current.CancellationToken);
    }

    private static NatsTransport transportOf(IHost host) =>
        host.Services.GetRequiredService<IWolverineRuntime>().Options.Transports.GetOrCreate<NatsTransport>();

    private static async Task waitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task a_refused_reply_subscription_keeps_the_connection_and_is_reported()
    {
        using var host = await startAppAsync(more: opts => opts.ListenToNatsSubject("app.inbound"));
        var transport = transportOf(host);
        var responseSubject = transport.ResponseSubject;
        responseSubject.ShouldStartWith("wolverine.response.AclApp.");

        await waitForAsync(() => transport.RefusedSubscriptions.ContainsKey(responseSubject), 10.Seconds());

        foreach (var refused in transport.RefusedSubscriptions)
        {
            _output.WriteLine($"Refused: {refused.Key} => {refused.Value}");
        }

        // What NATS.Net reports: an asynchronous -ERR, raised through NatsConnection.ServerError
        transport.RefusedSubscriptions.ShouldContainKey(responseSubject);
        transport.RefusedSubscriptions[responseSubject].ShouldContain("Permissions Violation for Subscription");

        // The server keeps the connection: no reconnect, no storm
        (await SpecAssert.ContinuallyAsync("transport.Connection.ConnectionState", () => transport.Connection.ConnectionState,
                NatsConnectionState.Open, 2.Seconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("transport.Connection.ConnectionState stays Open for 2.Seconds()");

        // The reply listener says it is not receiving; the application listener is fine
        var runtime = host.GetRuntime();
        var snapshots = runtime.Endpoints.CollectEndpointHealth();
        snapshots.Single(x => x.Direction == Wolverine.Configuration.EndpointDirection.Listening &&
                              x.Uri == transport.ReplyEndpoint()!.Uri)
            .ConnectionState.ShouldBe(TransportConnectionState.Disconnected);
        snapshots.Single(x => x.Direction == Wolverine.Configuration.EndpointDirection.Listening &&
                              x.Uri.ToString().Contains("app.inbound"))
            .ConnectionState.ShouldBe(TransportConnectionState.Connected);

        var health = await transport.BuildHealthCheck(runtime)!.CheckHealthAsync(TestContext.Current.CancellationToken);
        health.Status.ShouldBe(TransportHealthStatus.Degraded);
        health.Message!.ShouldContain(responseSubject);
    }

    [Fact]
    public async Task a_prefixed_reply_subject_works_for_an_account_scoped_to_that_namespace()
    {
        using var responder = await startResponderAsync();

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                #region sample_nats_reply_subject_prefix
                opts.UseNats(_url)
                    .WithCredentials("app", "app-secret")

                    // The reply subject becomes app.wolverine.response.{service}.{node},
                    // inside the app.> namespace this account may subscribe to
                    .ReplySubjectPrefix("app");
                #endregion

                opts.ServiceName = "AclApp";
                opts.Discovery.DisableConventionalDiscovery();
                opts.Policies.DisableConventionalLocalRouting();
                opts.Transports.GetOrCreate<NatsTransport>().Configuration.EnableJetStream = false;
                opts.PublishMessage<AclPing>().ToNatsSubject(_subject);
            })
            .StartAsync(TestContext.Current.CancellationToken);

        var transport = transportOf(host);
        transport.ResponseSubject.ShouldStartWith("app.wolverine.response.AclApp.");

        var reply = await host.MessageBus().InvokeAsync<AclPong>(new AclPing("ping"),
            TestContext.Current.CancellationToken, 10.Seconds());
        reply.Text.ShouldBe("pong to ping");

        // The acknowledgement path takes the same way back
        await host.MessageBus().InvokeAsync(new AclPing("ack"), TestContext.Current.CancellationToken, 10.Seconds());

        transport.RefusedSubscriptions.ShouldBeEmpty();
    }

    [Fact]
    public async Task disabling_the_reply_subject_avoids_the_violation_and_replies_use_the_marked_listener()
    {
        using var responder = await startResponderAsync();

        var replies = $"app.replies.{Guid.NewGuid():N}";

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                #region sample_disable_nats_system_reply_subject
                opts.UseNats(_url)
                    .WithCredentials("app", "app-secret")

                    // Stop Wolverine from subscribing to a reply subject of its own
                    .DisableSystemRequestReplySubject();

                // Replies come back here instead. Use a subject only this node subscribes to
                opts.ListenToNatsSubject(replies).UseForReplies();
                #endregion

                opts.ServiceName = "AclApp";
                opts.Discovery.DisableConventionalDiscovery();
                opts.Policies.DisableConventionalLocalRouting();
                opts.Transports.GetOrCreate<NatsTransport>().Configuration.EnableJetStream = false;
                opts.PublishMessage<AclPing>().ToNatsSubject(_subject);
            })
            .StartAsync(TestContext.Current.CancellationToken);

        var transport = transportOf(host);
        transport.ReplyEndpoint()!.Uri.ToString().ShouldContain(replies);

        var reply = await host.MessageBus().InvokeAsync<AclPong>(new AclPing("ping"),
            TestContext.Current.CancellationToken, 10.Seconds());
        reply.Text.ShouldBe("pong to ping");

        (await SpecAssert.ContinuallyAsync(() => transport.RefusedSubscriptions.Count == 0, 1.Seconds(),
                cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("transport.RefusedSubscriptions stays empty for 1.Seconds()");
    }

    [Fact]
    public async Task with_the_reply_subject_disabled_and_no_listener_request_reply_is_refused_up_front()
    {
        using var host = await startAppAsync(x => x.DisableSystemRequestReplySubject());

        transportOf(host).ReplyEndpoint().ShouldBeNull();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            host.MessageBus().InvokeAsync<AclPong>(new AclPing("ping"), TestContext.Current.CancellationToken,
                10.Seconds()));
        ex.Message.ShouldContain("DisableSystemRequestReplySubject()");
    }

    [Fact]
    public void the_prefix_rejects_wildcards()
    {
        var options = new WolverineOptions();
        var nats = options.UseNats("nats://localhost:4222");

        Should.Throw<ArgumentOutOfRangeException>(() => nats.ReplySubjectPrefix("app.>"));
        Should.Throw<ArgumentOutOfRangeException>(() => nats.ReplySubjectPrefix("app.*.x"));
        Should.Throw<ArgumentOutOfRangeException>(() => nats.ReplySubjectPrefix(" "));

        nats.ReplySubjectPrefix(".app.acme.");
        options.Transports.GetOrCreate<NatsTransport>().ReplySubjectPrefix.ShouldBe("app.acme");
    }
}

/// <summary>
/// GH-6795, the NATS part. The serverless modes run no listeners, so the reply subject would be subscribed by nobody,
/// and every outgoing envelope pointed replies and acks at it
/// </summary>
[Collection("NATS Integration")]
[Trait("Category", "Integration")]
public class nats_serverless_reply_subject_6795
{
    private readonly NatsContainerFixture _fixture;

    public nats_serverless_reply_subject_6795(NatsContainerFixture fixture)
    {
        _fixture = fixture;
    }

    [Theory]
    [InlineData(DurabilityMode.Serverless)]
    [InlineData(DurabilityMode.ServerlessWithOutbox)]
    public async Task no_reply_subject_and_no_reply_uri_in_the_serverless_modes(DurabilityMode mode)
    {
        var subject = $"serverless.{Guid.NewGuid():N}";

        await using var raw = new NatsConnection(new NatsOpts { Url = _fixture.ConnectionString });
        await raw.ConnectAsync();
        await using var subscription = await raw.SubscribeCoreAsync<byte[]>(subject,
            cancellationToken: TestContext.Current.CancellationToken);
        await raw.PingAsync(TestContext.Current.CancellationToken);

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = mode;
                opts.ServiceName = "ServerlessNats";
                opts.Discovery.DisableConventionalDiscovery();
                opts.UseNats(_fixture.ConnectionString);
                opts.Transports.GetOrCreate<NatsTransport>().Configuration.EnableJetStream = false;
                opts.PublishMessage<AclPing>().ToNatsSubject(subject);
            })
            .StartAsync(TestContext.Current.CancellationToken);

        var transport = host.Services.GetRequiredService<IWolverineRuntime>().Options.Transports
            .GetOrCreate<NatsTransport>();
        transport.ReplyEndpoint().ShouldBeNull();
        transport.Endpoints().ShouldNotContain(x => x.IsUsedForReplies);

        await host.MessageBus().PublishAsync(new AclPing("serverless"));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(10.Seconds());
        var msg = await subscription.Msgs.ReadAsync(timeout.Token);

        (msg.Headers?.ContainsKey(EnvelopeConstants.ReplyUriKey) ?? false).ShouldBeFalse();
    }

    [Fact]
    public async Task solo_mode_still_has_its_reply_subject()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.ServiceName = "SoloNats";
                opts.Discovery.DisableConventionalDiscovery();
                opts.UseNats(_fixture.ConnectionString);
                opts.Transports.GetOrCreate<NatsTransport>().Configuration.EnableJetStream = false;
            })
            .StartAsync(TestContext.Current.CancellationToken);

        var transport = host.Services.GetRequiredService<IWolverineRuntime>().Options.Transports
            .GetOrCreate<NatsTransport>();
        transport.ReplyEndpoint()!.IsUsedForReplies.ShouldBeTrue();
        transport.ResponseSubject.ShouldStartWith("wolverine.response.SoloNats.");
    }
}
