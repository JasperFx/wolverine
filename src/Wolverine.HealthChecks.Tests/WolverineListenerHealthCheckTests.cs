using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NSubstitute;
using Wolverine.Configuration;
using Wolverine.HealthChecks;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Tcp;

namespace Wolverine.HealthChecks.Tests;

public class WolverineListenerHealthCheckTests
{
    private static HealthCheckContext ContextFor(string name = "wolverine-listeners", HealthStatus failureStatus = HealthStatus.Unhealthy)
    {
        return new HealthCheckContext
        {
            Registration = new HealthCheckRegistration(name, Substitute.For<IHealthCheck>(), failureStatus, tags: null)
        };
    }

    private static IListeningAgent FakeListener(ListeningStatus status, string uri)
    {
        var listener = Substitute.For<IListeningAgent>();
        listener.Status.Returns(status);
        listener.Uri.Returns(new Uri(uri));
        return listener;
    }

    private static IWolverineRuntime RuntimeWithListeners(params IListeningAgent[] listeners)
    {
        var runtime = Substitute.For<IWolverineRuntime>();
        var endpoints = Substitute.For<IEndpointCollection>();
        endpoints.ActiveListeners().Returns(listeners);
        runtime.Endpoints.Returns(endpoints);
        return runtime;
    }

    [Fact]
    public async Task healthy_when_all_listeners_accepting()
    {
        var runtime = RuntimeWithListeners(
            FakeListener(ListeningStatus.Accepting, "rabbitmq://orders"),
            FakeListener(ListeningStatus.Accepting, "local://default")
        );

        var result = await new WolverineListenerHealthCheck(runtime).CheckHealthAsync(ContextFor(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Healthy);
        result.Data["accepting"].ShouldBe(2);
        result.Data["listenerCount"].ShouldBe(2);
        var perListener = (Dictionary<string, object>)result.Data["listeners"]!;
        perListener["rabbitmq://orders/"].ShouldBe("Accepting");
    }

    [Fact]
    public async Task degraded_when_any_listener_too_busy()
    {
        var runtime = RuntimeWithListeners(
            FakeListener(ListeningStatus.Accepting, "local://default"),
            FakeListener(ListeningStatus.TooBusy, "rabbitmq://orders")
        );

        var result = await new WolverineListenerHealthCheck(runtime).CheckHealthAsync(ContextFor(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Degraded);
        result.Data["tooBusy"].ShouldBe(1);
    }

    [Fact]
    public async Task degraded_when_any_listener_globally_latched()
    {
        var runtime = RuntimeWithListeners(
            FakeListener(ListeningStatus.Accepting, "local://default"),
            FakeListener(ListeningStatus.GloballyLatched, "rabbitmq://orders")
        );

        var result = await new WolverineListenerHealthCheck(runtime).CheckHealthAsync(ContextFor(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Degraded);
        result.Data["globallyLatched"].ShouldBe(1);
    }

    [Fact]
    public async Task unhealthy_when_all_listeners_stopped()
    {
        var runtime = RuntimeWithListeners(
            FakeListener(ListeningStatus.Stopped, "rabbitmq://orders"),
            FakeListener(ListeningStatus.Stopped, "local://default")
        );

        var result = await new WolverineListenerHealthCheck(runtime).CheckHealthAsync(ContextFor(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Data["stopped"].ShouldBe(2);
    }

    // GH-7102. A paused listener made the check throw: Paused was not one of the statuses it counts
    [Fact]
    public async Task degraded_when_a_listener_is_paused()
    {
        var runtime = RuntimeWithListeners(
            FakeListener(ListeningStatus.Paused, "rabbitmq://orders"),
            FakeListener(ListeningStatus.Accepting, "local://default")
        );

        var result = await new WolverineListenerHealthCheck(runtime).CheckHealthAsync(ContextFor(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Degraded);
        result.Data["paused"].ShouldBe(1);
    }

    [Fact]
    public async Task unhealthy_when_every_listener_is_stopped_or_paused()
    {
        var runtime = RuntimeWithListeners(
            FakeListener(ListeningStatus.Paused, "rabbitmq://orders"),
            FakeListener(ListeningStatus.Stopped, "rabbitmq://payments")
        );

        var result = await new WolverineListenerHealthCheck(runtime).CheckHealthAsync(ContextFor(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Unhealthy);
    }

    [Fact]
    public async Task healthy_with_note_when_no_listeners_match()
    {
        // No listeners at all → reported healthy with explanatory note. Operators
        // who want a missing listener to fail can register a separate check.
        var runtime = RuntimeWithListeners();

        var result = await new WolverineListenerHealthCheck(runtime).CheckHealthAsync(ContextFor(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Healthy);
        result.Data["listenerCount"].ShouldBe(0);
    }

    [Fact]
    public async Task filter_scopes_listeners()
    {
        var runtime = RuntimeWithListeners(
            FakeListener(ListeningStatus.Stopped, "rabbitmq://orders"),
            FakeListener(ListeningStatus.Accepting, "local://default")
        );

        // Only inspect the rabbit listener — should be Unhealthy because the
        // filter narrows the population to one stopped listener.
        var check = new WolverineListenerHealthCheck(runtime,
            agent => agent.Uri.Scheme == "rabbitmq");

        var result = await check.CheckHealthAsync(ContextFor(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Data["listenerCount"].ShouldBe(1);
        result.Data["stopped"].ShouldBe(1);
    }

    [Fact]
    public async Task uses_failure_status_from_registration()
    {
        var runtime = RuntimeWithListeners(
            FakeListener(ListeningStatus.Stopped, "rabbitmq://orders")
        );

        var result = await new WolverineListenerHealthCheck(runtime)
            .CheckHealthAsync(ContextFor(failureStatus: HealthStatus.Degraded), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Degraded);
    }

    // GH-6800 -----------------------------------------------------------------------------------------------

    private static EndpointHealthSnapshot SnapshotFor(string uri,
        TransportConnectionState connection = TransportConnectionState.Connected,
        ReceiveLoopStatus loop = ReceiveLoopStatus.Unknown)
    {
        return new EndpointHealthSnapshot(new Uri(uri), "name", EndpointDirection.Listening, "Accepting", 0, null,
            null, false, null, ConnectionState: connection, ReceiveLoopStatus: loop);
    }

    private static IListeningAgent FakeListener(ListeningStatus status, string uri, Endpoint endpoint)
    {
        var listener = FakeListener(status, uri);
        listener.Endpoint.Returns(endpoint);
        return listener;
    }

    private static IWolverineRuntime RuntimeWith(IListeningAgent[] listeners, params EndpointHealthSnapshot[] snapshots)
    {
        var runtime = RuntimeWithListeners(listeners);
        runtime.Endpoints.CollectEndpointHealth().Returns(snapshots);
        return runtime;
    }

    [Fact]
    public async Task degraded_when_an_accepting_listener_has_lost_its_connection()
    {
        var runtime = RuntimeWith(
            [
                FakeListener(ListeningStatus.Accepting, "rabbitmq://queue/orders", new TcpEndpoint(2101)),
                FakeListener(ListeningStatus.Accepting, "local://default")
            ],
            SnapshotFor("rabbitmq://queue/orders", TransportConnectionState.Disconnected));

        var result = await new WolverineListenerHealthCheck(runtime).CheckHealthAsync(ContextFor(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Degraded);
        var unreachable = (Dictionary<string, object>)result.Data["unreachable"]!;
        unreachable["rabbitmq://queue/orders"].ShouldBe("Disconnected");
    }

    [Theory]
    [InlineData(ReceiveLoopStatus.Faulted)]
    [InlineData(ReceiveLoopStatus.EntityMissing)]
    [InlineData(ReceiveLoopStatus.NotAuthorized)]
    public async Task degraded_when_a_reply_listener_cannot_receive(ReceiveLoopStatus loop)
    {
        var reply = new TcpEndpoint(2102) { IsUsedForReplies = true };
        var runtime = RuntimeWith(
            [FakeListener(ListeningStatus.Accepting, "redis://stream/0/wolverine.response.app.1", reply)],
            SnapshotFor("redis://stream/0/wolverine.response.app.1", TransportConnectionState.Unknown, loop));

        var result = await new WolverineListenerHealthCheck(runtime).CheckHealthAsync(ContextFor(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Degraded);
        result.Description!.ShouldContain("reply endpoint");
        result.Description!.ShouldContain(loop.ToString());
    }

    [Fact]
    public async Task a_stopped_listener_with_a_closed_connection_is_not_unreachable()
    {
        var runtime = RuntimeWith(
            [
                FakeListener(ListeningStatus.Stopped, "rabbitmq://queue/paused", new TcpEndpoint(2103)),
                FakeListener(ListeningStatus.Accepting, "local://default")
            ],
            SnapshotFor("rabbitmq://queue/paused", TransportConnectionState.Disconnected));

        var result = await new WolverineListenerHealthCheck(runtime).CheckHealthAsync(ContextFor(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task healthy_when_every_listener_is_connected_and_running()
    {
        var runtime = RuntimeWith(
            [FakeListener(ListeningStatus.Accepting, "rabbitmq://queue/orders", new TcpEndpoint(2104))],
            SnapshotFor("rabbitmq://queue/orders", TransportConnectionState.Connected, ReceiveLoopStatus.Running));

        var result = await new WolverineListenerHealthCheck(runtime).CheckHealthAsync(ContextFor(), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(HealthStatus.Healthy);
    }
}
