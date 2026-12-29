using Bobcat;
using CoreTests.Runtime;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Logging;
using Wolverine.Runtime.Partitioning;
using Wolverine.Runtime.Routing;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Wolverine.Transports.Stub;
using Xunit;

namespace CoreTests.Runtime.Partitioning;

/// <summary>
/// GH-6482, the follow-up to GH-6480. During a re-route cool-down the source delivery is deferred without being
/// re-routed. On RabbitMQ a deferral goes straight back on the queue, so the message bounced between the broker and the
/// listener until the cool-down ended. Where the listener can wait, the source now comes back when the cool-down ends:
/// a native scheduled redelivery, or a delivery held unsettled until then. Every other listener defers at once, as
/// before (the GH-6480 tests pin that with a plain listener).
/// </summary>
public class deferred_re_route_waits_out_the_cool_down_6482
{
    private readonly IReceiver _inner = Substitute.For<IReceiver>();
    private readonly MockWolverineRuntime _runtime = new();
    private readonly StubTransport _transport = new();

    private GlobalPartitionedInterceptor interceptorFor(TimeSpan timeout)
    {
        var topology = new GlobalPartitionedMessageTopology(_runtime.Options);
        topology.Message<GlobalTestMessage>();
        topology.ReRouteTimeout(timeout);

        _runtime.Options.MessagePartitioning.GlobalPartitionedTopologies.Add(topology);

        return new GlobalPartitionedInterceptor(_inner, _runtime);
    }

    private void routeTo(ISender sender)
    {
        var endpoint = new StubEndpoint(sender.Destination.Host, _transport);
        var agent = new InlineSendingAgent(_runtime.LoggerFactory.CreateLogger<InlineSendingAgent>(), sender,
            endpoint, Substitute.For<IMessageTracker>(), _runtime.DurabilitySettings, _runtime, null);

        var router = Substitute.For<IMessageRouter>();
        router.RouteForPublish(Arg.Any<object>(), Arg.Any<DeliveryOptions?>())
            .Returns(call => new[]
            {
                new Envelope(call.Arg<object>())
                {
                    Sender = agent,
                    Destination = agent.Destination,
                    Status = EnvelopeStatus.Outgoing
                }
            });

        _runtime.Routers[typeof(GlobalTestMessage)] = router;
    }

    // The stub transport is cooling down until the returned time, as if a re-route to it had just timed out
    private DateTimeOffset coolDownTheStubTransport(TimeSpan forHowLong)
    {
        var until = _runtime.DurabilitySettings.Clock.GetUtcNow().Add(forHowLong);
        _runtime.Options.MessagePartitioning.ReRouteCoolDowns.Start("stub", until);
        return until;
    }

    private static Envelope incoming(object message)
    {
        var envelope = ObjectMother.Envelope();
        envelope.Message = message;
        return envelope;
    }

    private static async Task eventually(Func<bool> condition, TimeSpan within)
    {
        var deadline = DateTimeOffset.UtcNow.Add(within);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException("The condition never held");
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
    }

    private static int deferrals(IListener listener, Envelope envelope)
    {
        return listener.ReceivedCalls().Count(x =>
            x.GetMethodInfo().Name == nameof(IListener.DeferAsync) && x.GetArguments()[0] == envelope);
    }

    [Fact]
    public async Task a_listener_with_native_scheduling_redelivers_the_source_when_the_cool_down_ends()
    {
        var listener = Substitute.For<IListener, ISupportNativeScheduling>();
        ((ISupportNativeScheduling)listener).NativeSchedulingEnabled.Returns(true);

        var sender = new NeverCalledSender(new Uri("stub://slot1"));
        routeTo(sender);
        var interceptor = interceptorFor(10.Seconds());
        var until = coolDownTheStubTransport(10.Seconds());

        var source = incoming(new GlobalTestMessage("1"));
        await interceptor.ReceivedAsync(listener, source);

        await ((ISupportNativeScheduling)listener).Received(1).MoveToScheduledUntilAsync(source, until);
        await listener.DidNotReceive().DeferAsync(source);
        await listener.DidNotReceive().CompleteAsync(source);
        sender.Attempts.ShouldBe(0);
    }

    [Fact]
    public async Task a_re_route_that_times_out_is_redelivered_when_the_cool_down_it_started_ends()
    {
        var listener = Substitute.For<IListener, ISupportNativeScheduling>();
        ((ISupportNativeScheduling)listener).NativeSchedulingEnabled.Returns(true);

        routeTo(new HangingSender(new Uri("stub://slot1")));
        var timeout = TimeSpan.FromMilliseconds(250);
        var interceptor = interceptorFor(timeout);

        var source = incoming(new GlobalTestMessage("1"));
        var before = _runtime.DurabilitySettings.Clock.GetUtcNow();
        await interceptor.ReceivedAsync(listener, source).AsTask()
            .WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        // Scheduled for the end of the cool-down the timeout started, which is one timeout after it was noticed
        await ((ISupportNativeScheduling)listener).Received(1).MoveToScheduledUntilAsync(source,
            Arg.Is<DateTimeOffset>(x => x >= before.Add(timeout) && x <= DateTimeOffset.UtcNow.Add(timeout)));
        await listener.DidNotReceive().DeferAsync(source);
    }

    [Fact]
    public async Task native_scheduling_that_is_not_enabled_defers_at_once()
    {
        // Pulsar without a retry-letter topic, for example
        var listener = Substitute.For<IListener, ISupportNativeScheduling>();
        ((ISupportNativeScheduling)listener).NativeSchedulingEnabled.Returns(false);

        routeTo(new NeverCalledSender(new Uri("stub://slot1")));
        var interceptor = interceptorFor(10.Seconds());
        coolDownTheStubTransport(10.Seconds());

        var source = incoming(new GlobalTestMessage("1"));
        await interceptor.ReceivedAsync(listener, source);

        await listener.Received(1).DeferAsync(source);
        await ((ISupportNativeScheduling)listener).DidNotReceiveWithAnyArgs()
            .MoveToScheduledUntilAsync(null!, default);
    }

    [Fact]
    public async Task a_listener_that_can_hold_deliveries_defers_the_source_once_the_cool_down_ends()
    {
        var listener = Substitute.For<IListener, ISupportDelayedRequeue>();

        routeTo(new NeverCalledSender(new Uri("stub://slot1")));
        var interceptor = interceptorFor(10.Seconds());
        coolDownTheStubTransport(1.Seconds());

        var source = incoming(new GlobalTestMessage("1"));

        // The receive path is not held up while the source waits
        await interceptor.ReceivedAsync(listener, source).AsTask()
            .WaitAsync(500.Milliseconds(), TestContext.Current.CancellationToken);

        // Not handed straight back to the broker, which is the busy loop
        deferrals(listener, source).ShouldBe(0);

        // ... but handed back once the cool-down is over, exactly once
        await eventually(() => deferrals(listener, source) == 1, 5.Seconds());
        (await SpecAssert.ContinuallyAsync("deferrals(listener, source)", () => deferrals(listener, source), 1, TimeSpan.FromMilliseconds(100), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("deferrals(listener, source) stays 1 for 100ms");
        await listener.DidNotReceive().CompleteAsync(source);
    }

    [Fact]
    public async Task a_held_source_is_handed_back_at_once_when_the_runtime_stops()
    {
        using var stopping = new CancellationTokenSource();
        _runtime.Cancellation = stopping.Token;

        var listener = Substitute.For<IListener, ISupportDelayedRequeue>();

        routeTo(new NeverCalledSender(new Uri("stub://slot1")));
        var interceptor = interceptorFor(10.Minutes());
        coolDownTheStubTransport(10.Minutes());

        var source = incoming(new GlobalTestMessage("1"));
        await interceptor.ReceivedAsync(listener, source);
        deferrals(listener, source).ShouldBe(0);

        await stopping.CancelAsync();

        await eventually(() => deferrals(listener, source) == 1, 5.Seconds());
    }

    [Fact]
    public async Task a_re_route_that_fails_still_defers_at_once()
    {
        // A failed send starts no cool-down, so there is nothing to wait out and the source is handed back at once
        var listener = Substitute.For<IListener, ISupportDelayedRequeue>();

        routeTo(new FailingSender(new Uri("stub://slot1")));
        var interceptor = interceptorFor(10.Seconds());

        var source = incoming(new GlobalTestMessage("1"));
        await interceptor.ReceivedAsync(listener, source);

        await listener.Received(1).DeferAsync(source);
    }

    private sealed class NeverCalledSender(Uri destination) : ISender
    {
        private int _attempts;
        public int Attempts => _attempts;

        public bool SupportsNativeScheduledSend => false;
        public Uri Destination { get; } = destination;
        public Task<bool> PingAsync() => Task.FromResult(true);

        public ValueTask SendAsync(Envelope envelope)
        {
            Interlocked.Increment(ref _attempts);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class HangingSender(Uri destination) : ISender
    {
        public bool SupportsNativeScheduledSend => false;
        public Uri Destination { get; } = destination;
        public Task<bool> PingAsync() => Task.FromResult(true);

        public ValueTask SendAsync(Envelope envelope) => new(new TaskCompletionSource().Task);
    }

    private sealed class FailingSender(Uri destination) : ISender
    {
        public bool SupportsNativeScheduledSend => false;
        public Uri Destination { get; } = destination;
        public Task<bool> PingAsync() => Task.FromResult(true);

        public ValueTask SendAsync(Envelope envelope)
        {
            throw new InvalidOperationException("The slot transport refused the connection");
        }
    }
}
