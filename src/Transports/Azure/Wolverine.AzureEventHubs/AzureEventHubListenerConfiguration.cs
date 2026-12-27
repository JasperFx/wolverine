using System.Text.Json;
using Azure.Messaging.EventHubs.Consumer;
using Wolverine.AzureEventHubs.Internal;
using Wolverine.Configuration;
using Wolverine.Runtime.Partitioning;
using Wolverine.Runtime.Serialization;

namespace Wolverine.AzureEventHubs;

public class AzureEventHubListenerConfiguration : InteroperableListenerConfiguration<
    AzureEventHubListenerConfiguration, AzureEventHub, IEventHubEnvelopeMapper, EventHubEnvelopeMapper>
{
    internal AzureEventHubListenerConfiguration(AzureEventHub endpoint) : base(endpoint)
    {
    }

    internal AzureEventHubListenerConfiguration(Func<AzureEventHub> source) : base(source)
    {
    }

    /// <summary>
    /// The consumer group for this listener, in place of the transport's. Create the group first, because Azure does not
    /// report one that is missing
    /// </summary>
    /// <param name="consumerGroup"></param>
    /// <returns></returns>
    public AzureEventHubListenerConfiguration ConsumerGroup(string consumerGroup)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerGroup);
        add(e => e.ConsumerGroup = consumerGroup);
        return this;
    }

    /// <summary>
    /// Begin with the oldest event the hub still has. Applies to partitions without a checkpoint
    /// </summary>
    /// <returns></returns>
    public AzureEventHubListenerConfiguration BeginAtEarliest()
    {
        add(e => e.StartingPosition = EventPosition.Earliest);
        return this;
    }

    /// <summary>
    /// (Default) Begin with the events that arrive after this consumer group first starts listening. Applies to partitions
    /// without a checkpoint
    /// </summary>
    /// <returns></returns>
    public AzureEventHubListenerConfiguration BeginAtLatest()
    {
        add(e => e.StartingPosition = EventPosition.Latest);
        return this;
    }

    /// <summary>
    /// Begin with the events that arrived at or after this time. Applies to partitions without a checkpoint
    /// </summary>
    /// <param name="time"></param>
    /// <returns></returns>
    public AzureEventHubListenerConfiguration BeginAt(DateTimeOffset time)
    {
        add(e => e.StartingPosition = EventPosition.FromEnqueuedTime(time));
        return this;
    }

    /// <summary>
    /// Choose when to save this listener's position. See <see cref="CheckpointMode" />
    /// </summary>
    /// <param name="mode"></param>
    /// <returns></returns>
    public AzureEventHubListenerConfiguration Checkpoint(CheckpointMode mode)
    {
        add(e => e.CheckpointMode = mode);
        return this;
    }

    /// <summary>
    /// Save a partition's position after every <paramref name="count" /> events finished on it
    /// </summary>
    /// <param name="count"></param>
    /// <returns></returns>
    public AzureEventHubListenerConfiguration CheckpointAfterCount(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        add(e =>
        {
            e.CheckpointMode = CheckpointMode.BatchCount;
            e.CheckpointBatchCount = count;
        });
        return this;
    }

    /// <summary>
    /// Save the position of every partition that advanced once per <paramref name="interval" />
    /// </summary>
    /// <param name="interval"></param>
    /// <returns></returns>
    public AzureEventHubListenerConfiguration CheckpointAfterInterval(TimeSpan interval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        add(e =>
        {
            e.CheckpointMode = CheckpointMode.BatchInterval;
            e.CheckpointInterval = interval;
        });
        return this;
    }

    /// <summary>
    /// The most events to take from a partition at once. With the durable inbox, they are stored together
    /// </summary>
    /// <param name="maximum"></param>
    /// <returns></returns>
    public AzureEventHubListenerConfiguration MaximumMessagesToReceive(int maximum)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        add(e => e.MaximumMessagesToReceive = maximum);
        return this;
    }

    /// <summary>
    /// Handle messages of the same partition at the same time, as long as their keys differ. Messages with the same key
    /// stay in order while their partition stays on one node. Those without a key are spread out, in no particular order.
    ///
    /// When a partition moves to another node, that node can handle later messages with a key before this one has
    /// finished the earlier ones that wait in its inbox.
    ///
    /// Adding partitions and nodes is the first way to handle more at once. This helps when a few partitions are busy, or
    /// when the hub cannot have more partitions. Turns on the durable inbox, so a partition's position moves on as soon
    /// as its messages are stored. The key is the event's partition key, or the message key of a Kafka client
    /// </summary>
    /// <param name="numberOfSlots">How many messages to handle at once</param>
    /// <returns></returns>
    public AzureEventHubListenerConfiguration ProcessConcurrentlyByKey(PartitionSlots numberOfSlots)
    {
        add(e =>
        {
            e.GroupShardingSlotNumber = numberOfSlots;
            e.GroupByKey = true;
        });

        UseDurableInbox();
        return this;
    }

    /// <summary>
    /// Receive plain JSON of one message type, as sent by an application that does not use Wolverine
    /// </summary>
    /// <param name="options">How to read the JSON. The default is Wolverine's: camel case, case-insensitive</param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public AzureEventHubListenerConfiguration ReceiveRawJson<T>(JsonSerializerOptions? options = null)
    {
        return ReceiveRawJson(typeof(T), options);
    }

    /// <summary>
    /// Receive plain JSON of one message type, as sent by an application that does not use Wolverine
    /// </summary>
    /// <param name="messageType"></param>
    /// <param name="options">How to read the JSON. The default is Wolverine's: camel case, case-insensitive</param>
    /// <returns></returns>
    public AzureEventHubListenerConfiguration ReceiveRawJson(Type messageType, JsonSerializerOptions? options = null)
    {
        DefaultIncomingMessage(messageType);
        if (options != null) add(e => e.DefaultSerializer = new SystemTextJsonSerializer(options));

        // (e, _) would pick the overload that customizes the default mapper, and drop this one
        return UseInterop((_, e) => new RawJsonMapper(e));
    }

    /// <summary>
    /// Send messages that fail for good to the dead letter hub, with the failure in their headers, instead of Wolverine's
    /// dead letter storage. The hub must already exist: see
    /// <see cref="AzureEventHubsConfiguration.DeadLetterHubName" />. Event Hubs deletes them after the hub's retention
    /// time, which can be as short as a day
    /// </summary>
    /// <returns></returns>
    public AzureEventHubListenerConfiguration EnableNativeDeadLetterQueue()
    {
        add(e => e.NativeDeadLetterQueueEnabled = true);
        return this;
    }

    /// <summary>
    /// (Default) Keep messages that fail for good in Wolverine's dead letter storage
    /// </summary>
    /// <returns></returns>
    public AzureEventHubListenerConfiguration DisableNativeDeadLetterQueue()
    {
        add(e => e.NativeDeadLetterQueueEnabled = false);
        return this;
    }
}
