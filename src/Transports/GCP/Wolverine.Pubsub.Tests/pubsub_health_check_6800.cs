using Google.Cloud.PubSub.V1;
using NSubstitute;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Pubsub.Internal;
using Wolverine.Runtime;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.Pubsub.Tests;

/// <summary>
/// GH-6800. The Pub/Sub transport had no health check, so a listener that gave up after its retries was visible only
/// as Disconnected on the endpoint health snapshot
/// </summary>
public class pubsub_health_check_6800
{
    private static EndpointHealthSnapshot listener(string uri, TransportConnectionState state,
        string status = "Accepting")
    {
        return new EndpointHealthSnapshot(new Uri(uri), "name", EndpointDirection.Listening, status, 0, null, null,
            false, null, ConnectionState: state);
    }

    private static (PubsubTransport, IWolverineRuntime) connected(params EndpointHealthSnapshot[] snapshots)
    {
        var transport = new PubsubTransport { ProjectId = "wolverine" };
        transport.PublisherApiClient = Substitute.For<PublisherServiceApiClient>();
        transport.SubscriberApiClient = Substitute.For<SubscriberServiceApiClient>();

        var runtime = Substitute.For<IWolverineRuntime>();
        var endpoints = Substitute.For<IEndpointCollection>();
        endpoints.CollectEndpointHealth().Returns(snapshots);
        runtime.Endpoints.Returns(endpoints);

        return (transport, runtime);
    }

    [Fact]
    public void the_transport_builds_a_health_check()
    {
        new PubsubTransport().BuildHealthCheck(Substitute.For<IWolverineRuntime>()).ShouldBeOfType<PubsubHealthCheck>();
    }

    [Fact]
    public async Task unhealthy_before_the_clients_are_built()
    {
        var transport = new PubsubTransport { ProjectId = "wolverine" };

        var result = await transport.BuildHealthCheck(Substitute.For<IWolverineRuntime>())
            .CheckHealthAsync(TestContext.Current.CancellationToken);

        result.Status.ShouldBe(TransportHealthStatus.Unhealthy);
    }

    [Fact]
    public async Task healthy_when_connected_and_every_listener_is_receiving()
    {
        var (transport, runtime) = connected(listener("pubsub://wolverine/orders", TransportConnectionState.Unknown));

        var result = await transport.BuildHealthCheck(runtime).CheckHealthAsync(TestContext.Current.CancellationToken);

        result.Status.ShouldBe(TransportHealthStatus.Healthy);
    }

    [Fact]
    public async Task degraded_when_a_listener_gave_up()
    {
        var (transport, runtime) = connected(
            listener("pubsub://wolverine/orders", TransportConnectionState.Unknown),
            listener("pubsub://wolverine/wlvrn.responses.1", TransportConnectionState.Disconnected));

        var result = await transport.BuildHealthCheck(runtime).CheckHealthAsync(TestContext.Current.CancellationToken);

        result.Status.ShouldBe(TransportHealthStatus.Degraded);
        result.Message!.ShouldContain("wlvrn.responses.1");
    }

    [Fact]
    public async Task degraded_while_a_listener_retries()
    {
        var (transport, runtime) = connected(listener("pubsub://wolverine/orders", TransportConnectionState.Reconnecting));

        var result = await transport.BuildHealthCheck(runtime).CheckHealthAsync(TestContext.Current.CancellationToken);

        result.Status.ShouldBe(TransportHealthStatus.Degraded);
    }

    [Fact]
    public async Task a_stopped_listener_or_another_transport_is_not_counted()
    {
        var (transport, runtime) = connected(
            listener("pubsub://wolverine/paused", TransportConnectionState.Disconnected, "Stopped"),
            listener("rabbitmq://queue/orders", TransportConnectionState.Disconnected));

        var result = await transport.BuildHealthCheck(runtime).CheckHealthAsync(TestContext.Current.CancellationToken);

        result.Status.ShouldBe(TransportHealthStatus.Healthy);
    }
}

/// <summary>
/// GH-6795. The serverless modes listen for nothing, so the response topic is never built there, even with the system
/// endpoints turned on
/// </summary>
public class serverless_response_topic_6795
{
    [Theory]
    [InlineData(DurabilityMode.Serverless, false)]
    [InlineData(DurabilityMode.ServerlessWithOutbox, false)]
    [InlineData(DurabilityMode.Solo, true)]
    [InlineData(DurabilityMode.Balanced, true)]
    public async Task the_response_topic_is_only_built_outside_the_serverless_modes(DurabilityMode mode, bool expected)
    {
        var options = new WolverineOptions { ServiceName = "Orders" };
        options.Durability.Mode = mode;
        options.UsePubsub("wolverine").EnableSystemEndpoints();
        var transport = options.Transports.GetOrCreate<PubsubTransport>();

        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(options);
        runtime.DurabilitySettings.Returns(options.Durability);

        await transport.InitializeEndpointsAsync(runtime);

        transport.Topics.Any(x => x.IsUsedForReplies && x.Role == EndpointRole.System).ShouldBe(expected);

        // No dedicated reply endpoint, and with no listeners nothing to fall back to: no reply-uri to stamp
        if (!expected) transport.ReplyEndpoint().ShouldBeNull();
    }
}
