using Bobcat;
using System.Collections.Concurrent;
using System.Diagnostics;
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
/// GH-6480. A message that arrives on a listener outside a global partitioned topology is re-routed to its slot on
/// that listener's own receive path, and the source delivery is settled only after the send. A slot transport that
/// never answered held the listener forever with nothing logged, and a send that failed was handed to a background
/// retry while the source was acked, leaving the only copy in memory.
///
/// The slot sends go through a REAL <see cref="InlineSendingAgent"/> -- the agent NativeAck and Inline slots get --
/// because its retry block is the thing that swallowed the failure. A stub agent would pass either way.
/// </summary>
public class bounded_global_partitioned_re_route_6480
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(250);

    private readonly IReceiver _inner = Substitute.For<IReceiver>();
    private readonly IListener _listener = Substitute.For<IListener>();
    private readonly MockWolverineRuntime _runtime = new();
    private readonly ReRouteLogRecorder _logs = new();
    private readonly StubTransport _transport = new();

    public bounded_global_partitioned_re_route_6480()
    {
        _runtime.LoggerFactory.AddProvider(_logs);
    }

    private GlobalPartitionedInterceptor interceptorFor(TimeSpan? timeout = null)
    {
        var topology = new GlobalPartitionedMessageTopology(_runtime.Options);
        topology.Message<GlobalTestMessage>();
        if (timeout.HasValue) topology.ReRouteTimeout(timeout.Value);

        _runtime.Options.MessagePartitioning.GlobalPartitionedTopologies.Add(topology);

        return new GlobalPartitionedInterceptor(_inner, _runtime);
    }

    private InlineSendingAgent slotAgent(ISender sender)
    {
        var endpoint = new StubEndpoint(sender.Destination.Host, _transport);
        return new InlineSendingAgent(_runtime.LoggerFactory.CreateLogger<InlineSendingAgent>(), sender, endpoint,
            Substitute.For<IMessageTracker>(), _runtime.DurabilitySettings, _runtime, null);
    }

    private void routeTo(ISendingAgent agent) => routeBy(_ => agent);

    // Picks the slot agent per message, so one test can send to more than one slot
    private void routeBy(Func<GlobalTestMessage, ISendingAgent> slotFor)
    {
        var router = Substitute.For<IMessageRouter>();
        router.RouteForPublish(Arg.Any<object>(), Arg.Any<DeliveryOptions?>())
            .Returns(call =>
            {
                var message = call.Arg<object>();
                var agent = slotFor((GlobalTestMessage)message);
                return new[]
                {
                    new Envelope(message)
                    {
                        Sender = agent,
                        Destination = agent.Destination,
                        Status = EnvelopeStatus.Outgoing
                    }
                };
            });

        _runtime.Routers[typeof(GlobalTestMessage)] = router;
    }

    // Without the bound a hung re-route never completes. The ceiling is only there so that a regression fails
    // instead of hanging the run
    private static Task within(ValueTask receiving)
    {
        return receiving.AsTask().WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
    }

    private static Envelope incoming(object message)
    {
        var envelope = ObjectMother.Envelope();
        envelope.Message = message;
        return envelope;
    }

    [Fact]
    public async Task a_hung_send_defers_the_source_within_the_timeout_and_logs_a_warning_naming_the_slot()
    {
        var sender = new HangingSender(new Uri("stub://slot1"));
        routeTo(slotAgent(sender));
        var interceptor = interceptorFor(ShortTimeout);

        var source = incoming(new GlobalTestMessage("1"));

        var watch = Stopwatch.StartNew();
        await within(interceptor.ReceivedAsync(_listener, source));
        watch.Elapsed.ShouldBeLessThan(5.Seconds());

        sender.Attempts.ShouldBe(1);
        await _listener.Received(1).DeferAsync(source);
        await _listener.DidNotReceive().CompleteAsync(source);

        var warning = _logs.Entries
            .Where(x => x.Level == LogLevel.Warning && x.Category.EndsWith(nameof(GlobalPartitionedInterceptor)))
            .ShouldHaveSingleItem();
        warning.Message.ShouldContain("stub://slot1");
        warning.Message.ShouldContain("Stub transport");
        warning.Message.ShouldContain("slot1");
    }

    [Fact]
    public async Task the_listener_keeps_ingesting_other_messages_after_a_hung_re_route()
    {
        var sender = new HangingSender(new Uri("stub://slot1"));
        routeTo(slotAgent(sender));
        var interceptor = interceptorFor(ShortTimeout);

        var hung = incoming(new GlobalTestMessage("1"));
        var other = incoming(new UnrelatedMessage("2"));

        // One delivery batch, the re-routed message first: the other message only reaches the receiver behind the
        // interceptor once the re-route has given up
        await within(interceptor.ReceivedAsync(_listener, [hung, other]));

        await _inner.Received(1).ReceivedAsync(_listener, Arg.Is<Envelope[]>(x => x.Length == 1 && x[0] == other));

        // And the next delivery on the same listener is taken in too
        var next = incoming(new UnrelatedMessage("3"));
        await within(interceptor.ReceivedAsync(_listener, next));
        await _inner.Received(1).ReceivedAsync(_listener, next);
    }

    [Fact]
    public async Task after_a_timeout_later_re_routes_to_the_same_slot_defer_at_once()
    {
        var sender = new HangingSender(new Uri("stub://slot1"));
        routeTo(slotAgent(sender));

        // Long enough that waiting it out a second time is unmistakable
        var interceptor = interceptorFor(TimeSpan.FromSeconds(2));

        var first = incoming(new GlobalTestMessage("1"));
        await within(interceptor.ReceivedAsync(_listener, first));

        var second = incoming(new GlobalTestMessage("2"));
        var watch = Stopwatch.StartNew();
        await within(interceptor.ReceivedAsync(_listener, second));
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));

        // The second re-route never reached the transport at all
        sender.Attempts.ShouldBe(1);
        await _listener.Received(1).DeferAsync(second);
        await _listener.DidNotReceive().CompleteAsync(second);

        // One warning for the timeout, not one per deferred message
        _logs.Entries.Count(x => x.Level == LogLevel.Warning).ShouldBe(1);
    }

    [Fact]
    public async Task after_a_timeout_re_routes_to_every_slot_on_that_transport_defer_at_once()
    {
        // A slot transport that does not answer is a connection-level problem, so one timeout cools every slot on
        // it rather than leaving each slot to time out in turn
        var hung = new HangingSender(new Uri("stub://slot1"));
        var healthy = new GatedSender(new Uri("stub://slot2"));
        healthy.Open();
        var hungAgent = slotAgent(hung);
        var healthyAgent = slotAgent(healthy);
        routeBy(m => m.Id == "1" ? hungAgent : healthyAgent);

        var interceptor = interceptorFor(TimeSpan.FromSeconds(2));

        await within(interceptor.ReceivedAsync(_listener, incoming(new GlobalTestMessage("1"))));

        var second = incoming(new GlobalTestMessage("2"));
        var watch = Stopwatch.StartNew();
        await within(interceptor.ReceivedAsync(_listener, second));
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));

        healthy.Attempts.ShouldBe(0);
        await _listener.Received(1).DeferAsync(second);
        await _listener.DidNotReceive().CompleteAsync(second);
    }

    [Fact]
    public async Task a_timeout_does_not_cool_a_different_transport()
    {
        var hung = new HangingSender(new Uri("stub://slot1"));
        var elsewhere = new GatedSender(new Uri("othertransport://slot1"));
        elsewhere.Open();
        var hungAgent = slotAgent(hung);
        var elsewhereAgent = slotAgent(elsewhere);
        routeBy(m => m.Id == "1" ? hungAgent : elsewhereAgent);

        var interceptor = interceptorFor(TimeSpan.FromSeconds(2));

        await within(interceptor.ReceivedAsync(_listener, incoming(new GlobalTestMessage("1"))));

        var second = incoming(new GlobalTestMessage("2"));
        await within(interceptor.ReceivedAsync(_listener, second));

        elsewhere.Attempts.ShouldBe(1);
        await _listener.Received(1).CompleteAsync(second);
        await _listener.DidNotReceive().DeferAsync(second);
    }

    [Fact]
    public async Task the_cool_down_is_shared_by_every_listener_in_the_host()
    {
        var sender = new HangingSender(new Uri("stub://slot1"));
        routeTo(slotAgent(sender));

        var one = interceptorFor(TimeSpan.FromSeconds(2));
        var two = new GlobalPartitionedInterceptor(Substitute.For<IReceiver>(), _runtime);

        await within(one.ReceivedAsync(_listener, incoming(new GlobalTestMessage("1"))));

        var otherListener = Substitute.For<IListener>();
        var second = incoming(new GlobalTestMessage("2"));
        await within(two.ReceivedAsync(otherListener, second));

        sender.Attempts.ShouldBe(1);
        await otherListener.Received(1).DeferAsync(second);
    }

    [Fact]
    public async Task an_abandoned_send_that_completes_ends_the_cool_down()
    {
        var sender = new GatedSender(new Uri("stub://slot1"));
        routeTo(slotAgent(sender));

        // The cool-down lasts as long as the timeout, so this has to be long enough that the loop below cannot
        // pass on the cool-down simply running out
        var interceptor = interceptorFor(TimeSpan.FromSeconds(2));

        await within(interceptor.ReceivedAsync(_listener, incoming(new GlobalTestMessage("1"))));
        sender.Attempts.ShouldBe(1);

        // The transport answers after all
        sender.Open();
        await sender.Completed.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken);

        // The cool-down is ended by a continuation on the abandoned send, so give that a moment to run. Every
        // attempt before then is deferred at once without reaching the transport
        var deadline = DateTimeOffset.UtcNow.AddSeconds(1);
        Envelope next;
        do
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
            next = incoming(new GlobalTestMessage("2"));
            await within(interceptor.ReceivedAsync(_listener, next));
        } while (sender.Attempts == 1 && DateTimeOffset.UtcNow < deadline);

        sender.Attempts.ShouldBe(2);
        await _listener.Received(1).CompleteAsync(next);
    }

    [Fact]
    public async Task a_failed_send_defers_the_source_instead_of_acking_it()
    {
        // The message-loss path: InlineSendingAgent's retry block returns normally when the first attempt fails and
        // retries in the background (then drops the envelope), so the re-route acked the source while the only copy
        // of the message was in this process's memory
        var sender = new FailingSender(new Uri("stub://slot1"));
        routeTo(slotAgent(sender));
        var interceptor = interceptorFor();

        var source = incoming(new GlobalTestMessage("1"));
        await within(interceptor.ReceivedAsync(_listener, source));

        await _listener.Received(1).DeferAsync(source);
        await _listener.DidNotReceive().CompleteAsync(source);

        _logs.Entries.ShouldContain(x => x.Level == LogLevel.Error && x.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task a_send_that_succeeds_still_acks_the_source()
    {
        var sender = new GatedSender(new Uri("stub://slot1"));
        sender.Open();
        routeTo(slotAgent(sender));
        var interceptor = interceptorFor(ShortTimeout);

        var source = incoming(new GlobalTestMessage("1"));
        await within(interceptor.ReceivedAsync(_listener, source));

        sender.Attempts.ShouldBe(1);
        await _listener.Received(1).CompleteAsync(source);
        await _listener.DidNotReceive().DeferAsync(source);
    }

    [Fact]
    public async Task an_infinite_timeout_waits_for_the_send_however_long_it_takes()
    {
        var sender = new GatedSender(new Uri("stub://slot1"));
        routeTo(slotAgent(sender));
        var interceptor = interceptorFor(Timeout.InfiniteTimeSpan);

        var source = incoming(new GlobalTestMessage("1"));
        var receiving = interceptor.ReceivedAsync(_listener, source).AsTask();

        // Well past what a bound would allow in these tests, and still waiting
        (await SpecAssert.ContinuallyAsync(() => !receiving.IsCompleted, ShortTimeout * 3, cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("receiving.IsCompleted stays false for ShortTimeout * 3");

        sender.Open();
        await receiving.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken);

        await _listener.Received(1).CompleteAsync(source);
        await _listener.DidNotReceive().DeferAsync(source);
    }

    [Fact]
    public void the_default_timeout()
    {
        new GlobalPartitionedMessageTopology(new WolverineOptions()).ReRouteTimeoutLimit
            .ShouldBe(GlobalPartitionedMessageTopology.DefaultReRouteTimeout);

        GlobalPartitionedMessageTopology.DefaultReRouteTimeout.ShouldBe(10.Seconds());
    }

    [Fact]
    public void the_timeout_must_be_positive_or_infinite()
    {
        var topology = new GlobalPartitionedMessageTopology(new WolverineOptions());

        Should.Throw<ArgumentOutOfRangeException>(() => topology.ReRouteTimeout(TimeSpan.Zero));
        Should.Throw<ArgumentOutOfRangeException>(() => topology.ReRouteTimeout(TimeSpan.FromSeconds(-1)));

        topology.ReRouteTimeout(Timeout.InfiniteTimeSpan).ReRouteTimeoutLimit.ShouldBe(Timeout.InfiniteTimeSpan);
        topology.ReRouteTimeout(3.Seconds()).ReRouteTimeoutLimit.ShouldBe(3.Seconds());
    }

    /// <summary>A transport that never answers, like an AMQP link that never opens</summary>
    private sealed class HangingSender(Uri destination) : ISender
    {
        private int _attempts;
        public int Attempts => _attempts;

        public bool SupportsNativeScheduledSend => false;
        public Uri Destination { get; } = destination;
        public Task<bool> PingAsync() => Task.FromResult(true);

        public ValueTask SendAsync(Envelope envelope)
        {
            Interlocked.Increment(ref _attempts);
            return new ValueTask(new TaskCompletionSource().Task);
        }
    }

    /// <summary>Holds every send until <see cref="Open"/>, then lets them all complete</summary>
    private sealed class GatedSender(Uri destination) : ISender
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _attempts;
        public int Attempts => _attempts;
        public Task Completed => _completed.Task;

        public void Open() => _gate.TrySetResult();

        public bool SupportsNativeScheduledSend => false;
        public Uri Destination { get; } = destination;
        public Task<bool> PingAsync() => Task.FromResult(true);

        public async ValueTask SendAsync(Envelope envelope)
        {
            Interlocked.Increment(ref _attempts);
            await _gate.Task;
            _completed.TrySetResult();
        }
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

public sealed record ReRouteLogEntry(string Category, LogLevel Level, string Message, Exception? Exception);

public sealed class ReRouteLogRecorder : ILoggerProvider
{
    private readonly ConcurrentQueue<ReRouteLogEntry> _entries = new();

    public IReadOnlyList<ReRouteLogEntry> Entries => _entries.ToArray();

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _entries);

    public void Dispose()
    {
    }

    private sealed class Logger(string category, ConcurrentQueue<ReRouteLogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            entries.Enqueue(new ReRouteLogEntry(category, logLevel, formatter(state, exception), exception));
        }
    }
}
