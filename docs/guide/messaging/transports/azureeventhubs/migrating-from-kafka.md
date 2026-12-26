# Moving from Kafka to Azure Event Hubs <Badge type="tip" text="7.5" />

This page is for applications that use the [Kafka transport](/guide/messaging/transports/kafka) and want to use the
[Azure Event Hubs transport](/guide/messaging/transports/azureeventhubs/) instead.

::: warning Wolverine 7 cannot listen to Event Hubs with the Kafka transport
Since Wolverine 7.0, the Kafka transport needs a broker with the consumer group protocol of Kafka 4.0
([KIP-848](https://cwiki.apache.org/confluence/display/KAFKA/KIP-848%3A+The+Next+Generation+of+the+Consumer+Rebalance+Protocol)). The Kafka endpoint of
Event Hubs did not have it when this was written (December 2026). Listeners log a `BrokerVersionException` and receive nothing. An application that listens
to Event Hubs through the Kafka transport of Wolverine 6 has to move its listeners to this transport when it upgrades.
:::

## What Changes in Your Code

| Kafka | Azure Event Hubs |
|-------|------------------|
| `UseKafka(servers)` | `UseAzureEventHubs(connectionString)`, and `CheckpointToBlobStorage(container)` if you listen |
| `UseKafkaUsingNamedConnection(name)` | `UseAzureEventHubsUsingNamedConnection(name)` |
| `AddNamedKafkaBroker(name, servers)` | `AddNamedAzureEventHubsBroker(name, connectionString)` |
| `ListenToKafkaTopic("orders")` | `ListenToAzureEventHub("orders")` |
| `ToKafkaTopic("orders")` | `ToAzureEventHub("orders")` |
| `GroupId` of the consumer | `ConsumerGroup("orders-service")` |
| `CommitOffsets(CommitMode.PerMessage)` | `Checkpoint(CheckpointMode.PerMessage)` |
| `CommitOffsetsAfterCount()`, `CommitOffsetsAfterInterval()` | `CheckpointAfterCount()`, `CheckpointAfterInterval()` |
| `DeadLetterQueueTopicName("errors")` | `DeadLetterHubName("errors")` |
| `ConfigureConsumers()`, `ConfigureProducers()` | `ConfigureProcessor()`, `ConfigureProducer()` |

These have the same name and purpose in both: `BeginAtEarliest()`, `BeginAtLatest()`, `MaximumMessagesToReceive()`, `ProcessConcurrentlyByKey()`,
`EnableNativeDeadLetterQueue()`, `ReceiveRawJson()`, `PublishRawJson()` and `InteropWithCloudEvents()`.

## What Works Differently

* **Hubs and consumer groups must exist.** Kafka creates consumer groups when they are first used, and Wolverine can create topics. For Event Hubs, create both in Azure. A
  Kafka consumer group and an Event Hubs consumer group with the same name have
  [nothing to do with each other](https://learn.microsoft.com/en-us/azure/event-hubs/apache-kafka-frequently-asked-questions#event-hubs-consumer-group-vs-kafka-consumer-group).
* **Positions are kept in Blob Storage**, not in the broker. See [Checkpoints](/guide/messaging/transports/azureeventhubs/#checkpoints).
* **Without a checkpoint, a listener begins with new events.** Say so if you need the older ones.
* **A crashed node is replaced more slowly**, after more than 2 minutes by default. See
  [Scaling Out](/guide/messaging/transports/azureeventhubs/#scaling-out).
* **Inline listeners handle partitions at the same time.** The Kafka transport handles inline messages one after another.
* **Messages without a key are spread over the partitions by Azure.** The Kafka transport uses the message id as their key.

There is no equivalent for these features of the Kafka transport:

* Publishing to a topic per message type with `ToKafkaTopics()`
* One listener for several topics with `ListenToKafkaTopics()`
* Reading as a new, temporary group with `TailFromLatest()`
* Non-blocking retry topics
* Tombstone messages
* The Confluent Schema Registry serializers
* A broker per tenant with `AddTenant()`
* Sharded topics with `UseShardedKafkaTopics()` and `PublishToShardedKafkaTopics()`

## Moving an Application on the Same Event Hub

Use this if you already publish and listen to Event Hubs through its Kafka endpoint.

::: warning Move the listeners first
This transport can read what a Kafka client wrote. The reverse is not true: Kafka clients receive the headers of this transport in
[AMQP encoding](https://learn.microsoft.com/en-us/azure/event-hubs/apache-kafka-troubleshooting-guide#other-issues), which the Kafka transport cannot read.
Move every listener of a hub before the first application that publishes to it.
:::

### 1. Move the Listeners

The new listener does not know where the old one stopped, so tell it:

1. Create an Event Hubs consumer group and a blob container for the application.
2. Stop every node of the old version, and note the time.
3. Start the new version from a few minutes before that time:

<!-- snippet: sample_moving_a_listener_from_kafka_to_azure_event_hubs -->
<a id='snippet-sample_moving_a_listener_from_kafka_to_azure_event_hubs'></a>
```cs
opts.ListenToAzureEventHub("orders")

    // A few minutes before the Kafka listener stopped
    .BeginAt(new DateTimeOffset(2027, 1, 15, 9, 0, 0, TimeSpan.Zero))

    // Recognizes the messages that both listeners read
    .UseDurableInbox();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureEventHubs.Tests/DocumentationSamples.cs#L267-L277' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_moving_a_listener_from_kafka_to_azure_event_hubs' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

4. Leave `BeginAt()` in place for now. It has no effect on a partition that has a checkpoint, but a quiet partition gets its first one only when an event arrives.

If the old version was behind, begin from the oldest event that it had not handled yet. The consumer lag of the Kafka group tells you whether it was.

The new version reads the events from before the stop a second time. The durable inbox discards those that came from Wolverine, on these conditions:

* The old listener used the durable inbox too, with the same message store.
* The store still remembers them. By default that is 5 minutes after a message was handled, so raise `opts.Durability.KeepAfterMessageHandling` in the old version
  beforehand if you want to go back further.

Events from other applications have no id that both transports know, so they are handled again. Make sure that your handlers can cope with that.

### 2. Move the Publishers

::: warning
The same key can lead to a different partition once you publish with this transport, because Kafka clients choose the partition
[in their own way](https://learn.microsoft.com/en-us/azure/developer/java/sdk/troubleshooting-messaging-event-hubs-producer#setting-partition-key-on-eventdata-isnt-set-in-kafka-consumer).
Events from before and after the change can then be handled in the wrong order.
:::

If the order per key matters:

1. Stop every application that publishes to the hub.
2. Wait until the listeners have handled everything in it.
3. Start the new version of all of them.

For the same reason, do not publish the same keys from both transports for longer than you have to.

## Moving from a Kafka Cluster

With a hub that is new, there is nothing to read back:

1. Create the hubs, the consumer groups and the blob container.
2. Deploy the listeners with both transports, so that they listen to the Kafka topic and to the event hub.
3. Move the publishers to Event Hubs.
4. When the Kafka topic is empty, remove the Kafka listener.

Between steps 3 and 4, messages with the same key can arrive through both. If their order matters, stop the publishers and let the topic run empty before you
start them on Event Hubs.
