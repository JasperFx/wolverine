# Using Azure Event Hubs <Badge type="tip" text="7.5" />

Wolverine supports [Azure Event Hubs](https://learn.microsoft.com/en-us/azure/event-hubs/event-hubs-about) as a messaging
transport through the `WolverineFx.AzureEventHubs` nuget. It uses the Azure SDK and the AMQP protocol, not the Kafka endpoint of Event Hubs.

```bash
dotnet add package WolverineFx.AzureEventHubs
```

An event hub is a log divided into partitions, much like a Kafka topic, and not a queue. Events stay in the hub until its retention time is over,
whether or not they were handled. If you need a queue, use [Azure Service Bus](/guide/messaging/transports/azureservicebus/) instead.

::: tip
Moving from the Kafka transport, or already using the Kafka endpoint of Event Hubs? See
[Moving from Kafka](/guide/messaging/transports/azureeventhubs/migrating-from-kafka).
:::

## Connecting

<!-- snippet: sample_basic_connection_to_azure_event_hubs -->
<a id='snippet-sample_basic_connection_to_azure_event_hubs'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L19-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_basic_connection_to_azure_event_hubs' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Before you start the application, create these in Azure:

* **Every event hub**, the dead letter hub included. Wolverine never creates them.
* **The consumer group**, if you name one. See [Consumer Groups](#consumer-groups).
* **A storage account**, if the application listens. See [Checkpoints](#checkpoints).

Besides a connection string, `UseAzureEventHubs()` accepts the name of the namespace together with a
[TokenCredential](https://learn.microsoft.com/en-us/dotnet/api/azure.core.tokencredential?view=azure-dotnet) such as a managed identity, an
[AzureNamedKeyCredential](https://learn.microsoft.com/en-us/dotnet/api/azure.azurenamedkeycredential?view=azure-dotnet) or an
[AzureSasCredential](https://learn.microsoft.com/en-us/dotnet/api/azure.azuresascredential?view=azure-dotnet):

<!-- snippet: sample_azure_event_hubs_with_token_credential -->
<a id='snippet-sample_azure_event_hubs_with_token_credential'></a>
```cs
var credential = new DefaultAzureCredential();

opts.UseAzureEventHubs("mynamespace.servicebus.windows.net", credential)
    .CheckpointToBlobStorage(new BlobContainerClient(
        new Uri("https://mystorage.blob.core.windows.net/orders-service-checkpoints"), credential));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L51-L59' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_azure_event_hubs_with_token_credential' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

An identity needs these roles. Give them for the namespace or the event hub, because a role on only the consumer group is not enough:

| To | Role | On |
|----|------|----|
| Publish, and use a dead letter hub | Azure Event Hubs Data Sender | The namespace or event hub |
| Listen | Azure Event Hubs Data Receiver | The namespace or event hub |
| Keep checkpoints | Storage Blob Data Contributor | The blob container, or the storage account if Wolverine is to create the container |

### With Aspire or a Named Connection String

`UseAzureEventHubsUsingNamedConnection()` reads the connection from `ConnectionStrings:<name>` when the application starts, which is where
[.NET Aspire](/guide/aspire) puts it:

<!-- snippet: sample_azure_event_hubs_using_named_connection -->
<a id='snippet-sample_azure_event_hubs_using_named_connection'></a>
```cs
// "event-hubs" is the name of the resource in the Aspire AppHost,
// i.e. builder.AddAzureEventHubs("event-hubs")
opts.UseAzureEventHubsUsingNamedConnection("event-hubs")
    .CheckpointToBlobStorage(checkpoints);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L64-L71' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_azure_event_hubs_using_named_connection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The value can be a full connection string, or only the namespace. For a namespace, Wolverine uses a `DefaultAzureCredential` unless you pass
a `TokenCredential` of your own. If you reference a single hub or consumer group in the AppHost, Aspire adds its name to the value. Wolverine
ignores that name, so say which hub and group to use in `ListenToAzureEventHub()` and `ConsumerGroup()`.

### More Than One Namespace

<!-- snippet: sample_azure_event_hubs_named_broker -->
<a id='snippet-sample_azure_event_hubs_named_broker'></a>
```cs
opts.UseAzureEventHubs(main);

// A second namespace. It has settings of its own, and needs a
// checkpoint store of its own if you listen to it
var other = new BrokerName("analytics");
opts.AddNamedAzureEventHubsBroker(other, analytics)
    .CheckpointToBlobStorage(checkpoints);

opts.PublishMessage<OrderShipped>().ToAzureEventHubOnNamedBroker(other, "shipments");
opts.ListenToAzureEventHubOnNamedBroker(other, "clicks");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L76-L89' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_azure_event_hubs_named_broker' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Publishing

<!-- snippet: sample_publishing_to_azure_event_hubs -->
<a id='snippet-sample_publishing_to_azure_event_hubs'></a>
```cs
opts.PublishMessage<OrderShipped>()
    .ToAzureEventHub("shipments")

    // Optional: Buffered is the default
    .UseDurableOutbox();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L94-L102' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_publishing_to_azure_event_hubs' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To keep related events in order, give them the same partition key:

<!-- snippet: sample_publishing_to_azure_event_hubs_with_partition_key -->
<a id='snippet-sample_publishing_to_azure_event_hubs_with_partition_key'></a>
```cs
// Events with the same key go to the same partition, and stay in order
await bus.PublishAsync(message, new DeliveryOptions { PartitionKey = message.OrderId });
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L107-L112' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_publishing_to_azure_event_hubs_with_partition_key' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If a message has a [group id](/guide/messaging/partitioning), Wolverine uses that as the partition key instead. Events with neither are spread over the
partitions by Azure, in no particular order.

A send that fails and is retried can arrive after later events with the same key.

An event that is larger than your tier allows fails with a [MessageTooLargeException](/errors/message-too-large-exception). The limit is 256 KB on
Basic, 1 MB on Standard and Premium, and 20 MB on Dedicated. For larger messages, use a [claim check](/guide/durability/claim-checks).

## Listening

<!-- snippet: sample_listening_to_azure_event_hubs -->
<a id='snippet-sample_listening_to_azure_event_hubs'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L117-L134' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_listening_to_azure_event_hubs' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Each partition is read in order, and different partitions are read at the same time. That includes `ProcessInline()` endpoints.

Read in order does not mean handled in order. A buffered listener, the default, hands the events of a partition to as many as
`MaxDegreeOfParallelism` handlers at once, so two events with the same partition key can finish in either order. To handle them in order, use
one of these:

* `ProcessInline()`, which handles each event of a partition before it reads the next one
* `Sequential()`, which handles one event at a time
* [`ProcessConcurrentlyByKey()`](#concurrency-within-a-partition), which keeps each key in order and handles different keys at the same time

Delivery is *at least once*: after a crash, or when a partition moves to another node, some events are handled again. Use the
[durable inbox](/guide/durability/) to discard those repeats. This also works for events from applications that do not use Wolverine, which get an
id [derived from their place in the hub](/guide/durability/idempotency).

An application can have one listener per event hub, and so one consumer group per hub.

### Checkpoints

Event Hubs does not remember what a consumer has read. Wolverine saves that position, the *checkpoint*, in Azure Blob Storage, where the nodes of your
application also agree on who reads which partition. An application that listens does not start without a checkpoint store. One that only publishes needs none.

A checkpoint never passes an event that is still queued or being handled, so a restart can repeat events but does not lose them.

<!-- snippet: sample_azure_event_hubs_checkpoint_modes -->
<a id='snippet-sample_azure_event_hubs_checkpoint_modes'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L139-L154' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_azure_event_hubs_checkpoint_modes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`AutoProvision()`, or the [`resources setup`](/guide/command-line) command, creates the blob container. `resources teardown` leaves it alone, because every
listener would start over without it.

For the storage account, [Microsoft recommends](https://learn.microsoft.com/en-us/azure/event-hubs/troubleshoot-checkpoint-store-issues) that you:

* Turn off blob soft delete, blob versioning and the hierarchical namespace
* Use a container for each consumer group, and for nothing else
* Create it in the same region as the application

To keep checkpoints somewhere else, pass your own `Azure.Messaging.EventHubs.Primitives.CheckpointStore` to `CheckpointTo()`.

### Where to Begin

These only matter for partitions that have no checkpoint yet, which normally means the first time a consumer group listens:

| Method | Begins with |
|--------|-------------|
| `BeginAtLatest()` | Events that arrive after the listener first started. This is the default |
| `BeginAtEarliest()` | The oldest event that the hub still has |
| `BeginAt(time)` | Events that arrived at or after `time` |

### Consumer Groups

::: warning
Give every application its own consumer group. Two applications that share a group and a checkpoint container each get only part of the events. If they
share a group but not a container, they keep taking partitions from each other.
:::

The default is `$Default`, which every event hub has. Set another for the whole application with `UseAzureEventHubs(...).ConsumerGroup()`, or for one
listener with `ListenToAzureEventHub(...).ConsumerGroup()`. The Basic tier allows only `$Default`.

A misspelled group is easy to miss, because Azure delivers events
[even through a group that was never created](https://learn.microsoft.com/en-us/azure/event-hubs/troubleshooting-guide#receiving-events-after-consumer-group-deletion).
Wolverine logs the group in use at startup. To have it refuse to start when the group does not exist, use:

<!-- snippet: sample_azure_event_hubs_verify_consumer_groups -->
<a id='snippet-sample_azure_event_hubs_verify_consumer_groups'></a>
```cs
opts.UseAzureEventHubs("mynamespace.servicebus.windows.net", new DefaultAzureCredential())
    .ConsumerGroup("orders-service")
    .VerifyConsumerGroups(subscriptionId, resourceGroup: "messaging");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L192-L198' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_azure_event_hubs_verify_consumer_groups' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This asks Azure Resource Manager, so it needs a `TokenCredential` whose identity may read the group. The Azure Event Hubs Data Receiver role can.

### Scaling Out

Run more nodes with the same consumer group and the same checkpoint container, and they divide the partitions between them. One partition is read by one
node at a time, so more nodes than partitions does not help. The number of partitions is fixed when you create a hub on Basic and Standard.

When a node stops normally, it gives up its partitions at once. When a node crashes, the others wait until its claim expires, which can take more than 2
minutes. You can shorten that:

<!-- snippet: sample_azure_event_hubs_configure_processor -->
<a id='snippet-sample_azure_event_hubs_configure_processor'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L169-L187' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_azure_event_hubs_configure_processor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
On Premium and Dedicated you can add partitions later. Restart your listeners afterwards, because they do not see new partitions until then. Adding
partitions also changes which partition a key belongs to, so handle what is already in the hub first if order matters.
:::

### Concurrency Within a Partition

If a few partitions stay busy, and you cannot add more, you can handle different keys of one partition at the same time:

<!-- snippet: sample_azure_event_hubs_process_concurrently_by_key -->
<a id='snippet-sample_azure_event_hubs_process_concurrently_by_key'></a>
```cs
opts.ListenToAzureEventHub("orders")
    .ProcessConcurrentlyByKey(PartitionSlots.Five);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L159-L164' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_azure_event_hubs_process_concurrently_by_key' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Messages with the same key are handled in order while their partition stays on one node. Those without a key are spread over the slots, in no particular
order. This turns on the durable inbox, so it needs a [message store](/guide/durability/).

When a partition moves to another node, the first node may still have messages from it waiting in its inbox. The new node can then handle later messages
with the same key before the first node has finished the earlier ones.

## Dead Letter Hub

By default, messages that fail for good go to Wolverine's [dead letter storage](/guide/durability/dead-letter-storage). You can send them to an event hub instead:

<!-- snippet: sample_azure_event_hubs_dead_letter_hub -->
<a id='snippet-sample_azure_event_hubs_dead_letter_hub'></a>
```cs
opts.UseAzureEventHubs(connectionString)

    // The default is "wolverine-dead-letter-queue"
    .DeadLetterHubName("orders-service-errors");

opts.ListenToAzureEventHub("orders")
    .EnableNativeDeadLetterQueue();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L203-L213' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_azure_event_hubs_dead_letter_hub' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A message keeps its body, headers and partition key, and gets the standard
[diagnostic headers](/tutorials/dead-letter-queues#diagnostic-headers-on-dead-letter-messages), such as `exception-type` and `original-partition`. If those
headers make the event too large for the hub, Wolverine leaves out the stack trace.

::: warning
Events in a dead letter hub are deleted when the hub's retention time is over: at most 1 day on Basic, 7 days on Standard, and 90 days on Premium and
Dedicated. Wolverine's own dead letter storage keeps them longer, and lets you replay them.
:::

If the dead letter hub cannot be reached:

* **Inline and Buffered** listeners put the message in Wolverine's dead letter storage. Without a message store, they keep it and try again after 30
  seconds, which runs your handler again.
* **Durable** listeners keep it in the inbox, and try again after 30 seconds.

While the hub cannot be reached, stopping the application can take up to `DurabilitySettings.DrainTimeout`, 30 seconds by default.

## Interoperability

To exchange plain JSON with applications that do not use Wolverine:

<!-- snippet: sample_azure_event_hubs_raw_json -->
<a id='snippet-sample_azure_event_hubs_raw_json'></a>
```cs
// Every event in this hub is the JSON of an OrderPlaced
opts.ListenToAzureEventHub("orders")
    .ReceiveRawJson<OrderPlaced>();

// Send only the JSON, without any Wolverine metadata
opts.PublishMessage<OrderShipped>()
    .ToAzureEventHub("shipments")
    .PublishRawJson(new JsonSerializerOptions(JsonSerializerDefaults.Web));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L218-L229' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_azure_event_hubs_raw_json' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For [CloudEvents](/tutorials/interop#interop-with-cloudevents):

<!-- snippet: sample_azure_event_hubs_cloud_events -->
<a id='snippet-sample_azure_event_hubs_cloud_events'></a>
```cs
opts.ListenToAzureEventHub("orders").InteropWithCloudEvents();
opts.PublishMessage<OrderCancelled>().ToAzureEventHub("cancellations").InteropWithCloudEvents();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L234-L239' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_azure_event_hubs_cloud_events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_azure_event_hubs_cloud_event_type -->
<a id='snippet-sample_azure_event_hubs_cloud_event_type'></a>
```cs
// Becomes the "type" of the CloudEvent
[MessageIdentity("com.example.order.cancelled")]
public record OrderCancelled(string OrderId);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L285-L291' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_azure_event_hubs_cloud_event_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wolverine reads and writes *structured mode* CloudEvents, where the whole event is one JSON document. It does not support *binary mode*, which puts the
attributes in the properties of the event.

For any other format, write your own `IEventHubEnvelopeMapper`:

<!-- snippet: sample_azure_event_hubs_custom_mapper -->
<a id='snippet-sample_azure_event_hubs_custom_mapper'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L295-L315' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_azure_event_hubs_custom_mapper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_azure_event_hubs_using_custom_mapper -->
<a id='snippet-sample_azure_event_hubs_using_custom_mapper'></a>
```cs
opts.ListenToAzureEventHub("telemetry").UseInterop(new DeviceReadingMapper());
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L244-L248' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_azure_event_hubs_using_custom_mapper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Events that were written with a Kafka client need nothing special. Wolverine decodes their headers, and uses their message key as the partition key.

## Checking the Setup

With `AutoProvision()`, the application checks at startup that every hub exists and that its credentials are accepted. If not, it keeps trying for
`BrokerInitializationTimeout`, 2 minutes by default, and then [fails to start](/guide/messaging/transports/#broker-startup-retries) with the reason. The
`resources check` command does the same checks.

::: tip
With a key for a single hub, Azure reports a hub that does not exist as refused access. If the credentials look right, check the name of the hub.
:::

Event Hubs also takes part in Wolverine's [health checks](/guide/health-checks#transport-connections), which report the partitions of each listener
and any problem in receiving, sending or saving checkpoints.

## Using the Emulator

You can develop and test against the [Event Hubs emulator](https://learn.microsoft.com/en-us/azure/event-hubs/overview-emulator). It needs Azurite, which can hold
your checkpoints as well:

```yaml
services:
  azurite:
    image: "mcr.microsoft.com/azure-storage/azurite:latest"
    command: ["azurite", "--blobHost", "0.0.0.0", "--queueHost", "0.0.0.0", "--tableHost", "0.0.0.0", "--skipApiVersionCheck"]
    ports:
      - "10000:10000"

  eventhubs-emulator:
    image: "mcr.microsoft.com/azure-messaging/eventhubs-emulator:latest"
    volumes:
      - ./Config.json:/Eventhubs_Emulator/ConfigFiles/Config.json
    ports:
      - "5672:5672"
    environment:
      BLOB_SERVER: azurite
      METADATA_SERVER: azurite
      ACCEPT_EULA: "Y"
    depends_on:
      - azurite
```

List every hub and consumer group in `Config.json`, which the emulator reads when it starts:

```json
{
  "UserConfig": {
    "NamespaceConfig": [
      {
        "Type": "EventHub",
        "Name": "emulatorNs1",
        "Entities": [
          {
            "Name": "orders",
            "PartitionCount": 4,
            "ConsumerGroups": [{ "Name": "orders-service" }]
          }
        ]
      }
    ],
    "LoggingConfig": { "Type": "File" }
  }
}
```

<!-- snippet: sample_azure_event_hubs_emulator -->
<a id='snippet-sample_azure_event_hubs_emulator'></a>
```cs
opts.UseAzureEventHubs(
        "Endpoint=sb://localhost;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;")

    // Azurite, which the emulator needs anyway
    .CheckpointToBlobStorage(new BlobContainerClient("UseDevelopmentStorage=true", "checkpoints"))
    .AutoProvision();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L253-L262' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_azure_event_hubs_emulator' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If another program already uses port 5672, publish the emulator on a different one and add it to the endpoint, as in `sb://localhost:5676`.

The emulator is not the same as Azure in every way. It refuses a consumer group that does not exist, where Azure does not. It has no Microsoft Entra ID, so
`VerifyConsumerGroups()` cannot be used. It also loses its events when it restarts.

## What Is Not Supported

* **Creating event hubs or consumer groups.** Use the Azure portal, the Azure CLI, Bicep or Terraform.
* **Native scheduled delivery.** Wolverine [schedules messages](/guide/messaging/message-bus#scheduling-message-delivery-or-execution) itself instead.
* **Requeue in the broker.** An event cannot be put back. The "Requeue" [error handling](/guide/handlers/error-handling) policy offers the message to its handler
  again in memory after a second, without moving the checkpoint past it. The partition is read on meanwhile, so the message is handled after events
  that came behind it, even on a `ProcessInline()` listener.
* **`ProcessInParallelWithNativeAcks()`.** A checkpoint cannot leave gaps, so events cannot be acknowledged one by one.
* **Replies to one node.** Every node of an application shares its event hubs, so another node could read the reply. Use a different transport for
  [request/reply](/guide/messaging/message-bus#request-reply).
* **A namespace per tenant**, and [global partitioning](/guide/messaging/partitioning#global-partitioning).
