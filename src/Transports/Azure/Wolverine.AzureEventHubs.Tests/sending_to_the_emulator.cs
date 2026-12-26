using System.Text.Json;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Consumer;
using Azure.Messaging.EventHubs.Primitives;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Tracking;
using Wolverine.Util;
using Xunit;

namespace Wolverine.AzureEventHubs.Tests;

/// <summary>
/// Sends through a Wolverine host and reads the hub back with the Azure SDK
/// </summary>
public class sending_to_the_emulator
{
    // Tells this test's events from those of earlier tests, which stay in the hub
    private readonly string theRun = Guid.NewGuid().ToString("N");

    private static Task<IHost> startAsync(string hubName, bool inline)
    {
        return Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.UseAzureEventHubs(Servers.AzureEventHubsConnectionString);

            var publish = opts.PublishMessage<KeyedMessage>().ToAzureEventHub(hubName);
            if (inline) publish.SendInline();
            else publish.BufferedInMemory();
        }).StartAsync(TestContext.Current.CancellationToken);
    }

    private async Task<List<(string Partition, EventData Data, KeyedMessage Message)>> readAsync(string hubName, int count)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        // The emulator now and then takes about 14 seconds to replay old events
        cancellation.CancelAfter(45.Seconds());

        await using var consumer = new EventHubConsumerClient(EventHubConsumerClient.DefaultConsumerGroupName,
            Servers.AzureEventHubsConnectionString, hubName);

        var received = new List<(string, EventData, KeyedMessage)>();
        try
        {
            await foreach (var item in consumer.ReadEventsAsync(cancellation.Token))
            {
                var message = item.Data.EventBody.ToObjectFromJson<KeyedMessage>(JsonSerializerOptions.Web)!;
                if (!message.Key.StartsWith(theRun)) continue;

                received.Add((item.Partition.PartitionId, item.Data, message));
                if (received.Count == count) break;
            }
        }
        catch (OperationCanceledException)
        {
            // The assertions report what is missing
        }

        return received;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_message_arrives_with_its_metadata(bool inline)
    {
        using var host = await startAsync("hub1", inline);
        await host.MessageBus().PublishAsync(new KeyedMessage(theRun, 1), new DeliveryOptions { TenantId = "blue" });

        var (_, data, message) = (await readAsync("hub1", 1)).ShouldHaveSingleItem();

        message.Number.ShouldBe(1);
        data.ContentType.ShouldBe("application/json");
        Guid.Parse(data.MessageId).ShouldNotBe(Guid.Empty);
        data.PartitionKey.ShouldBeNull();
        data.Properties[EnvelopeConstants.MessageTypeKey].ShouldBe(typeof(KeyedMessage).ToMessageTypeName());
        data.Properties[EnvelopeConstants.TenantIdKey].ShouldBe("blue");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task messages_with_the_same_key_keep_their_order_in_one_partition(bool inline)
    {
        using var host = await startAsync("hub2", inline);
        var bus = host.MessageBus();

        for (var number = 0; number < 20; number++)
        {
            foreach (var key in new[] { "a", "b", "c" })
            {
                await bus.PublishAsync(new KeyedMessage(theRun + key, number),
                    new DeliveryOptions { PartitionKey = theRun + key });
            }
        }

        var received = await readAsync("hub2", 60);

        received.Count.ShouldBe(60);
        foreach (var group in received.GroupBy(x => x.Message.Key))
        {
            group.Select(x => x.Partition).Distinct().Count().ShouldBe(1);
            group.Select(x => x.Data.PartitionKey).Distinct().ShouldBe([group.Key]);
            group.Select(x => x.Message.Number).ShouldBe(Enumerable.Range(0, 20));
        }
    }

    [Fact]
    public async Task a_batch_over_the_size_limit_is_split()
    {
        using var host = await startAsync("hub3", inline: false);
        var bus = host.MessageBus();

        // 3 MB in all, where a batch holds 1 MB. The padding is in the key, which the reader checks by prefix
        var padding = new string('x', 300_000);
        for (var number = 0; number < 10; number++)
        {
            await bus.PublishAsync(new KeyedMessage(theRun + padding, number));
        }

        (await readAsync("hub3", 10)).Select(x => x.Message.Number).Order().ShouldBe(Enumerable.Range(0, 10));
    }

    [Fact]
    public async Task checking_tells_a_real_hub_from_a_missing_one()
    {
        await using var transport = new AzureEventHubsTransport
        {
            ConnectionString = Servers.AzureEventHubsConnectionString
        };

        (await transport.Hubs["hub1"].CheckAsync()).ShouldBeTrue();
        (await transport.Hubs["no-such-hub"].CheckAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task a_ping_reaches_the_service_and_writes_nothing()
    {
        await using var transport = new AzureEventHubsTransport
        {
            ConnectionString = Servers.AzureEventHubsConnectionString
        };
        var producer = transport.ProducerFor("hub4");

        async Task<long> lastSequenceNumbers()
        {
            var ids = await producer.GetPartitionIdsAsync(TestContext.Current.CancellationToken);
            var all = await Task.WhenAll(ids.Select(id =>
                producer.GetPartitionPropertiesAsync(id, TestContext.Current.CancellationToken)));
            return all.Sum(x => x.LastEnqueuedSequenceNumber);
        }

        var before = await lastSequenceNumbers();
        (await Internal.EventHubSending.PingAsync(producer, TestContext.Current.CancellationToken)).ShouldBeTrue();
        (await lastSequenceNumbers()).ShouldBe(before);
    }
}
