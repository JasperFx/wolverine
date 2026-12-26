using System.Text.Json;
using Azure.Identity;
using Azure.Messaging.EventHubs;
using Azure.Storage.Blobs;
using JasperFx.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Util;

namespace Wolverine.AzureEventHubs.Tests;

// Compiled so that the guide in docs/guide/messaging/transports/azureeventhubs cannot go stale. Never run
public class DocumentationSamples
{
    public async Task bootstrapping()
    {
        #region sample_basic_connection_to_azure_event_hubs

        var builder = Host.CreateApplicationBuilder();
        builder.UseWolverine(opts =>
        {
            var eventHubs = builder.Configuration.GetConnectionString("event-hubs")!;
            var storage = builder.Configuration.GetConnectionString("storage")!;

            opts.UseAzureEventHubs(eventHubs)

                // Where listeners remember what they have read. Not needed by an
                // application that only publishes
                .CheckpointToBlobStorage(new BlobContainerClient(storage, "orders-service-checkpoints"))

                // This application's own consumer group
                .ConsumerGroup("orders-service")

                // Creates the blob container, and checks that every hub exists
                .AutoProvision();

            opts.ListenToAzureEventHub("orders");
            opts.PublishMessage<OrderShipped>().ToAzureEventHub("shipments");
        });

        using var host = builder.Build();
        await host.StartAsync();

        #endregion
    }

    public void token_credential(WolverineOptions opts)
    {
        #region sample_azure_event_hubs_with_token_credential

        var credential = new DefaultAzureCredential();

        opts.UseAzureEventHubs("mynamespace.servicebus.windows.net", credential)
            .CheckpointToBlobStorage(new BlobContainerClient(
                new Uri("https://mystorage.blob.core.windows.net/orders-service-checkpoints"), credential));

        #endregion
    }

    public void named_connection(WolverineOptions opts, BlobContainerClient checkpoints)
    {
        #region sample_azure_event_hubs_using_named_connection

        // "event-hubs" is the name of the resource in the Aspire AppHost,
        // i.e. builder.AddAzureEventHubs("event-hubs")
        opts.UseAzureEventHubsUsingNamedConnection("event-hubs")
            .CheckpointToBlobStorage(checkpoints);

        #endregion
    }

    public void named_broker(WolverineOptions opts, string main, string analytics, BlobContainerClient checkpoints)
    {
        #region sample_azure_event_hubs_named_broker

        opts.UseAzureEventHubs(main);

        // A second namespace. It has settings of its own, and needs a
        // checkpoint store of its own if you listen to it
        var other = new BrokerName("analytics");
        opts.AddNamedAzureEventHubsBroker(other, analytics)
            .CheckpointToBlobStorage(checkpoints);

        opts.PublishMessage<OrderShipped>().ToAzureEventHubOnNamedBroker(other, "shipments");
        opts.ListenToAzureEventHubOnNamedBroker(other, "clicks");

        #endregion
    }

    public void publishing(WolverineOptions opts)
    {
        #region sample_publishing_to_azure_event_hubs

        opts.PublishMessage<OrderShipped>()
            .ToAzureEventHub("shipments")

            // Optional: Buffered is the default
            .UseDurableOutbox();

        #endregion
    }

    public async Task publishing_with_a_key(IMessageBus bus, OrderShipped message)
    {
        #region sample_publishing_to_azure_event_hubs_with_partition_key

        // Events with the same key go to the same partition, and stay in order
        await bus.PublishAsync(message, new DeliveryOptions { PartitionKey = message.OrderId });

        #endregion
    }

    public void listening(WolverineOptions opts)
    {
        #region sample_listening_to_azure_event_hubs

        opts.ListenToAzureEventHub("orders")

            // In place of the consumer group in UseAzureEventHubs()
            .ConsumerGroup("orders-audit")

            // Only matters the first time, before there is a checkpoint.
            // The default is BeginAtLatest()
            .BeginAtEarliest()

            // The most events to take from a partition at once. Default 100
            .MaximumMessagesToReceive(250)

            // Optional: Buffered is the default
            .UseDurableInbox();

        #endregion
    }

    public void checkpointing(WolverineOptions opts)
    {
        #region sample_azure_event_hubs_checkpoint_modes

        // Default: every 5 seconds, for each partition that moved on
        opts.ListenToAzureEventHub("orders")
            .CheckpointAfterInterval(5.Seconds());

        // After every 500 events finished on a partition
        opts.ListenToAzureEventHub("clicks")
            .CheckpointAfterCount(500);

        // After every event. Few events are repeated after a crash, but
        // each one costs a write to Blob Storage
        opts.ListenToAzureEventHub("payments")
            .Checkpoint(CheckpointMode.PerMessage);

        #endregion
    }

    public void by_key(WolverineOptions opts)
    {
        #region sample_azure_event_hubs_process_concurrently_by_key

        opts.ListenToAzureEventHub("orders")
            .ProcessConcurrentlyByKey(PartitionSlots.Five);

        #endregion
    }

    public void processor(WolverineOptions opts, string connectionString)
    {
        #region sample_azure_event_hubs_configure_processor

        opts.UseAzureEventHubs(connectionString)
            .ConfigureProcessor(processor =>
            {
                // How often each node checks who reads what. Default 30 seconds
                processor.LoadBalancingUpdateInterval = 10.Seconds();

                // How long a silent node keeps its partitions. Default 2 minutes.
                // Leave room for several updates
                processor.PartitionOwnershipExpirationInterval = 45.Seconds();
            })
            .ConfigureProducer(producer =>
            {
                // For networks that only allow port 443
                producer.ConnectionOptions.TransportType = EventHubsTransportType.AmqpWebSockets;
            });

        #endregion
    }

    public void verify_consumer_groups(WolverineOptions opts, string subscriptionId)
    {
        #region sample_azure_event_hubs_verify_consumer_groups

        opts.UseAzureEventHubs("mynamespace.servicebus.windows.net", new DefaultAzureCredential())
            .ConsumerGroup("orders-service")
            .VerifyConsumerGroups(subscriptionId, resourceGroup: "messaging");

        #endregion
    }

    public void dead_letter_hub(WolverineOptions opts, string connectionString)
    {
        #region sample_azure_event_hubs_dead_letter_hub

        opts.UseAzureEventHubs(connectionString)

            // The default is "wolverine-dead-letter-queue"
            .DeadLetterHubName("orders-service-errors");

        opts.ListenToAzureEventHub("orders")
            .EnableNativeDeadLetterQueue();

        #endregion
    }

    public void raw_json(WolverineOptions opts)
    {
        #region sample_azure_event_hubs_raw_json

        // Every event in this hub is the JSON of an OrderPlaced
        opts.ListenToAzureEventHub("orders")
            .ReceiveRawJson<OrderPlaced>();

        // Send only the JSON, without any Wolverine metadata
        opts.PublishMessage<OrderShipped>()
            .ToAzureEventHub("shipments")
            .PublishRawJson(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        #endregion
    }

    public void cloud_events(WolverineOptions opts)
    {
        #region sample_azure_event_hubs_cloud_events

        opts.ListenToAzureEventHub("orders").InteropWithCloudEvents();
        opts.PublishMessage<OrderCancelled>().ToAzureEventHub("cancellations").InteropWithCloudEvents();

        #endregion
    }

    public void custom_mapper(WolverineOptions opts)
    {
        #region sample_azure_event_hubs_using_custom_mapper

        opts.ListenToAzureEventHub("telemetry").UseInterop(new DeviceReadingMapper());

        #endregion
    }

    public void emulator(WolverineOptions opts)
    {
        #region sample_azure_event_hubs_emulator

        opts.UseAzureEventHubs(
                "Endpoint=sb://localhost;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;")

            // Azurite, which the emulator needs anyway
            .CheckpointToBlobStorage(new BlobContainerClient("UseDevelopmentStorage=true", "checkpoints"))
            .AutoProvision();

        #endregion
    }

    public void moving_from_kafka(WolverineOptions opts)
    {
        #region sample_moving_a_listener_from_kafka_to_azure_event_hubs

        opts.ListenToAzureEventHub("orders")

            // A few minutes before the Kafka listener stopped
            .BeginAt(new DateTimeOffset(2027, 1, 15, 9, 0, 0, TimeSpan.Zero))

            // Recognizes the messages that both listeners read
            .UseDurableInbox();

        #endregion
    }
}

public record OrderPlaced(string OrderId);

public record OrderShipped(string OrderId);

#region sample_azure_event_hubs_cloud_event_type

// Becomes the "type" of the CloudEvent
[MessageIdentity("com.example.order.cancelled")]
public record OrderCancelled(string OrderId);

#endregion

public record DeviceReading(string DeviceId, double Value);

#region sample_azure_event_hubs_custom_mapper

public class DeviceReadingMapper : IEventHubEnvelopeMapper
{
    public void MapEnvelopeToOutgoing(Envelope envelope, EventData outgoing)
    {
        outgoing.EventBody = new BinaryData(envelope.Data!);
        outgoing.Properties["device-type"] = "sensor";
    }

    public void MapIncomingToEnvelope(Envelope envelope, EventData incoming)
    {
        envelope.Data = incoming.EventBody.ToArray();
        envelope.ContentType = "application/json";

        // Tells Wolverine which message type to read the body as
        envelope.MessageType = typeof(DeviceReading).ToMessageTypeName();
    }
}

#endregion
