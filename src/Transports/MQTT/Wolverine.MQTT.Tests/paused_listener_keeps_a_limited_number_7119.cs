using System.Text;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Extensions.ManagedClient;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using NSubstitute;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.MQTT.Internals;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.MQTT.Tests;

/// <summary>
/// GH-7119. What a stopped listener keeps for the one that replaces it. Nothing holds a broker back at QoS 0, so there it
/// keeps as many messages as its BufferingLimits allow and drops the newer ones. At QoS 1 and 2 the broker's own limit does
/// it, see <see cref="receive_maximum_7119"/>. Without a broker, as in <see cref="mqtt_defer_does_not_acknowledge_5770"/>
/// </summary>
public class paused_listener_keeps_a_limited_number_7119
{
    private const string TopicName = "paused/7119";

    private readonly MqttTransport _transport = new();
    private readonly IManagedMqttClient _client = Substitute.For<IManagedMqttClient>();
    private readonly WarningRecorder _logger = new();
    private readonly MqttTopic _topic;

    public paused_listener_keeps_a_limited_number_7119()
    {
        _topic = new MqttTopic(TopicName, _transport, EndpointRole.Application)
        {
            BufferingLimits = new BufferingLimits(20, 10)
        };
    }

    private async Task<MqttListener> startAsync(IReceiver receiver)
    {
        var listener = new MqttListener(_transport, _logger, _topic, receiver, _client);
        await _transport.SubscribeToTopicAsync(TopicName, listener, _topic, _client);
        return listener;
    }

    private MqttEnvelope message(int number, MqttQualityOfServiceLevel quality = MqttQualityOfServiceLevel.AtMostOnce)
    {
        var message = new MqttApplicationMessage
        {
            Topic = TopicName, PayloadSegment = Encoding.UTF8.GetBytes("{}"), QualityOfServiceLevel = quality
        };

        var args = new MqttApplicationMessageReceivedEventArgs("client-7119", message,
            new MqttPublishPacket { Topic = TopicName, QualityOfServiceLevel = quality },
            (_, _) => Task.CompletedTask) { AutoAcknowledge = false };

        return new MqttEnvelope(_topic, args) { Id = Guid.NewGuid(), GroupId = number.ToString() };
    }

    private static int[] numbers(mqtt_defer_does_not_acknowledge_5770.RecordingReceiver receiver)
    {
        lock (receiver.Depths) return receiver.Received.Select(x => int.Parse(x.GroupId!)).ToArray();
    }

    [Fact]
    public async Task drops_newer_messages_at_qos_0_and_says_how_many()
    {
        var first = await startAsync(new mqtt_defer_does_not_acknowledge_5770.RecordingReceiver());
        await first.StopAsync();
        for (var i = 0; i < 100; i++) await first.DeferAsync(message(i));
        _logger.Warnings.ShouldBeEmpty();

        var receiver = new mqtt_defer_does_not_acknowledge_5770.RecordingReceiver();
        await using var next = await startAsync(receiver);
        await receiver.WaitForReceivesAsync(20);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        numbers(receiver).ShouldBe(Enumerable.Range(0, 20));
        _logger.Warnings.ShouldHaveSingleItem().ShouldStartWith("Dropped 80 QoS 0 messages");
    }

    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce)]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce)]
    public async Task keeps_every_message_at_the_other_levels_in_order(MqttQualityOfServiceLevel quality)
    {
        var first = await startAsync(new mqtt_defer_does_not_acknowledge_5770.RecordingReceiver());
        await first.StopAsync();
        for (var i = 0; i < 100; i++) await first.DeferAsync(message(i, quality));

        var receiver = new mqtt_defer_does_not_acknowledge_5770.RecordingReceiver();
        await using var next = await startAsync(receiver);
        await receiver.WaitForReceivesAsync(100);

        numbers(receiver).ShouldBe(Enumerable.Range(0, 100));
        _logger.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_second_pause_during_the_take_over_keeps_the_oldest_and_no_more_than_the_limit()
    {
        var first = await startAsync(new mqtt_defer_does_not_acknowledge_5770.RecordingReceiver());
        await first.StopAsync();
        for (var i = 0; i < 20; i++) await first.DeferAsync(message(i));

        // Stopped again while it passes on the sixth one, and more messages arrive before it is done with that
        var blocking = new BlockingReceiver(6);
        var second = await startAsync(blocking);
        await blocking.Reached.Task;
        await second.StopAsync();
        for (var i = 20; i < 40; i++) await second.DeferAsync(message(i));
        blocking.Release.SetResult();
        await blocking.Left.Task;
        await Task.Delay(200, TestContext.Current.CancellationToken);

        var receiver = new mqtt_defer_does_not_acknowledge_5770.RecordingReceiver();
        await using var third = await startAsync(receiver);
        await receiver.WaitForReceivesAsync(20);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        numbers(receiver).ShouldBe(Enumerable.Range(6, 20));
        _logger.Warnings.ShouldHaveSingleItem().ShouldStartWith("Dropped 14 QoS 0 messages");
    }

    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtMostOnce)]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce)]
    public async Task a_message_that_comes_back_after_two_restarts_goes_to_the_newest_listener(
        MqttQualityOfServiceLevel quality)
    {
        var first = await startAsync(new mqtt_defer_does_not_acknowledge_5770.RecordingReceiver());
        await first.StopAsync();
        var second = await startAsync(new mqtt_defer_does_not_acknowledge_5770.RecordingReceiver());
        await second.StopAsync();
        var receiver = new mqtt_defer_does_not_acknowledge_5770.RecordingReceiver();
        await using var third = await startAsync(receiver);

        await first.DeferAsync(message(1, quality));

        await receiver.WaitForReceivesAsync(1);
        numbers(receiver).ShouldBe([1]);
    }

    [Fact]
    public async Task a_take_over_that_ends_after_the_next_restart_passes_the_rest_on()
    {
        var first = await startAsync(new mqtt_defer_does_not_acknowledge_5770.RecordingReceiver());
        await first.StopAsync();
        for (var i = 0; i < 20; i++) await first.DeferAsync(message(i));

        var blocking = new BlockingReceiver(6);
        var second = await startAsync(blocking);
        await blocking.Reached.Task;
        await second.StopAsync();
        var receiver = new mqtt_defer_does_not_acknowledge_5770.RecordingReceiver();
        await using var third = await startAsync(receiver);
        blocking.Release.SetResult();

        await receiver.WaitForReceivesAsync(14);
        numbers(receiver).ShouldBe(Enumerable.Range(6, 14));
    }

    private sealed class BlockingReceiver(int blocksAt) : IReceiver
    {
        private int _received;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Left { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask ReceivedAsync(IListener listener, Envelope envelope)
        {
            if (++_received != blocksAt) return;

            Reached.SetResult();
            await Release.Task;
            Left.SetResult();
        }

        public ValueTask ReceivedAsync(IListener listener, Envelope[] messages) => ValueTask.CompletedTask;
        public ValueTask DrainAsync() => ValueTask.CompletedTask;
        public IHandlerPipeline Pipeline => null!;

        public void Dispose()
        {
        }
    }

    private sealed class WarningRecorder : ILogger
    {
        private readonly List<string> _warnings = new();

        public string[] Warnings
        {
            get
            {
                lock (_warnings) return _warnings.ToArray();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning) return;
            lock (_warnings) _warnings.Add(formatter(state, exception));
        }
    }
}
