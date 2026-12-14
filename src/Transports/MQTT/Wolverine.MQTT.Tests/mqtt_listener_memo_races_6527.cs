using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet.Extensions.ManagedClient;
using NSubstitute;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.MQTT.Internals;
using Wolverine.Transports;

namespace Wolverine.MQTT.Tests;

/// <summary>
/// GH-6527. MqttTransport memoized the listener for a topic on the MQTTnet receive thread with no lock, while a
/// restarted listener replaced the stopped one and cleared the memo under HeldLock. A lookup that found the stopped
/// listener in the old array could write it into the memo just after the clear, so every later message for the topic
/// went to the stopped listener for good (GH-5770 again). And the client groups were a plain Dictionary that the receive
/// threads of connected tenant clients wrote while startup was still adding to it.
/// </summary>
public class mqtt_listener_memo_races_6527
{
    private const string TopicName = "memo/6527";

    [Fact]
    public async Task a_lookup_racing_a_resubscribe_never_memoizes_the_stopped_listener()
    {
        var memoizedStopped = 0;

        for (var i = 0; i < 2_000; i++)
        {
            var transport = new MqttTransport();
            var client = Substitute.For<IManagedMqttClient>();
            var topic = new MqttTopic(TopicName, transport, EndpointRole.Application);

            var stopped = new MqttListener(transport, NullLogger.Instance, topic, Substitute.For<IReceiver>(), client);
            await transport.SubscribeToTopicAsync(TopicName, stopped, topic, client);
            await stopped.StopAsync();

            var restarted = new MqttListener(transport, NullLogger.Instance, topic, Substitute.For<IReceiver>(), client);

            using var barrier = new Barrier(2);

            // The MQTTnet receive thread, resolving the topic for an arriving message
            var receive = new Thread(() =>
            {
                barrier.SignalAndWait();
                transport.tryFindListener(client, TopicName, out _);
            });

            // The listener restarting after a pause
            var resubscribe = new Thread(() =>
            {
                barrier.SignalAndWait();
                transport.SubscribeToTopicAsync(TopicName, restarted, topic, client).AsTask().GetAwaiter().GetResult();
            });

            receive.Start();
            resubscribe.Start();
            receive.Join();
            resubscribe.Join();

            transport.tryFindListener(client, TopicName, out var found).ShouldBeTrue();
            if (!ReferenceEquals(found, restarted)) memoizedStopped++;
        }

        memoizedStopped.ShouldBe(0, "the stopped listener stayed memoized after the restart");
    }

    [Fact]
    public async Task tenant_clients_registering_at_once_each_keep_their_listener()
    {
        for (var round = 0; round < 200; round++)
        {
            var transport = new MqttTransport();
            const int clients = 16;
            var failures = new List<Exception>();
            using var barrier = new Barrier(clients);

            var threads = Enumerable.Range(0, clients).Select(i => new Thread(() =>
            {
                var client = Substitute.For<IManagedMqttClient>();
                var topic = new MqttTopic($"{TopicName}/{i}", transport, EndpointRole.Application);
                var listener = new MqttListener(transport, NullLogger.Instance, topic, Substitute.For<IReceiver>(), client);

                barrier.SignalAndWait();

                try
                {
                    transport.SubscribeToTopicAsync(topic.TopicName, listener, topic, client).AsTask().GetAwaiter().GetResult();
                    transport.tryFindListener(client, topic.TopicName, out var found).ShouldBeTrue();
                    found.ShouldBeSameAs(listener);
                }
                catch (Exception e)
                {
                    lock (failures) failures.Add(e);
                }
            })).ToArray();

            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join();

            failures.ShouldBeEmpty();
        }

        await Task.CompletedTask;
    }
}
