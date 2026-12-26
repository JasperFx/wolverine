using Azure.Messaging.EventHubs.Consumer;
using Wolverine.AzureEventHubs.Internal;
using Wolverine.Configuration;

namespace Wolverine.AzureEventHubs;

public class AzureEventHubListenerConfiguration : InteroperableListenerConfiguration<
    AzureEventHubListenerConfiguration, AzureEventHub, IEventHubEnvelopeMapper, EventHubEnvelopeMapper>
{
    public AzureEventHubListenerConfiguration(AzureEventHub endpoint) : base(endpoint)
    {
    }

    public AzureEventHubListenerConfiguration(Func<AzureEventHub> source) : base(source)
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
}
