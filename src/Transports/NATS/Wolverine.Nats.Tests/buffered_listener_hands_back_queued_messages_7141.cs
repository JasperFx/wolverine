using Microsoft.Extensions.Logging;
using NATS.Client.JetStream;
using NSubstitute;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Nats.Internal;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Xunit;

namespace Wolverine.Nats.Tests;

/// <summary>
/// GH-7141. The receiver hands its queued messages back after the listener was stopped, and for a pause raised by a
/// handler after the listener was disposed. The hand back used the token the stop had just cancelled, so the messages
/// were lost without a log line.
/// </summary>
public class buffered_listener_hands_back_queued_messages_7141
{
    private readonly CancellationTokenSource _host = new();
    private readonly RecordingLogger _logger = new();
    private readonly RecordingSubscriber _subscriber = new();

    private NatsListener buildListener(EndpointMode mode = EndpointMode.BufferedInMemory, string? queueGroup = "workers")
    {
        var endpoint = new NatsTransport().EndpointForSubject("orders7141");
        endpoint.Mode = mode;
        endpoint.QueueGroup = queueGroup;

        return new NatsListener(endpoint, _subscriber, Substitute.For<IWolverineRuntime>(),
            Substitute.For<IReceiver>(), _logger, new NullSender(), _host.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task core_message_is_published_again_after_the_listener_stopped(bool disposed)
    {
        var listener = buildListener();
        await listener.StopAsync();
        if (disposed) await listener.DisposeAsync();

        var envelope = new NatsEnvelope(null, null);
        await listener.DeferAsync(envelope);

        _subscriber.Republished.ShouldHaveSingleItem().ShouldBeSameAs(envelope);

        // It never reached a handler, so handing it back is not an attempt
        envelope.RequeueAttemptCounted.ShouldBeTrue();

        // Core NATS cannot tell whether anyone else received it
        _logger.Warnings.ShouldHaveSingleItem().ShouldContain(envelope.Id.ToString());
    }

    [Fact]
    public async Task core_message_without_a_queue_group_is_only_logged_as_lost()
    {
        var listener = buildListener(queueGroup: null);
        await listener.StopAsync();

        var envelope = new NatsEnvelope(null, null);
        await listener.DeferAsync(envelope);

        _subscriber.Republished.ShouldBeEmpty();
        _logger.Warnings.ShouldHaveSingleItem().ShouldContain(envelope.Id.ToString());
    }

    [Fact]
    public async Task acknowledged_jetstream_messages_are_logged_as_lost()
    {
        var listener = buildListener();

        // A buffered receiver acknowledges on receipt
        var first = new NatsEnvelope(null, Substitute.For<INatsJSMsg<byte[]>>());
        var second = new NatsEnvelope(null, Substitute.For<INatsJSMsg<byte[]>>());
        await listener.CompleteAsync(first);
        await listener.CompleteAsync(second);
        await listener.StopAsync();

        await listener.DeferAsync(first);
        await listener.DeferAsync(second);

        _logger.Warnings.Count.ShouldBe(2);
        _logger.Warnings[0].ShouldContain(first.Id.ToString());
        _logger.Warnings[1].ShouldContain(second.Id.ToString());
        _logger.Warnings[1].ShouldContain("2 lost by this listener");
    }

    [Theory]
    [InlineData(EndpointMode.BufferedInMemory)]
    [InlineData(EndpointMode.Inline)]
    public async Task unacknowledged_jetstream_message_is_given_back_to_the_server(EndpointMode mode)
    {
        var listener = buildListener(mode);
        await listener.StopAsync();

        var message = Substitute.For<INatsJSMsg<byte[]>>();
        await listener.DeferAsync(new NatsEnvelope(null, message));

        await message.ReceivedWithAnyArgs(1).NakAsync(cancellationToken: TestContext.Current.CancellationToken);
        _logger.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task core_message_is_logged_as_lost_once_the_host_is_cancelled()
    {
        var listener = buildListener();
        await listener.StopAsync();
        await _host.CancelAsync();

        var envelope = new NatsEnvelope(null, null);
        await listener.DeferAsync(envelope);

        _logger.Warnings.ShouldHaveSingleItem().ShouldContain(envelope.Id.ToString());
    }

    private class RecordingSubscriber : INatsSubscriber
    {
        public List<NatsEnvelope> Republished { get; } = [];

        public bool SupportsNativeDeadLetterQueue => false;

        public TransportConnectionState ConnectionState => TransportConnectionState.Connected;

        public Task StartAsync(IListener listener, IReceiver receiver, CancellationToken cancellation) =>
            Task.CompletedTask;

        public Task RepublishAsync(NatsEnvelope envelope, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            Republished.Add(envelope);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private class RecordingLogger : ILogger<NatsEndpoint>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }
}
