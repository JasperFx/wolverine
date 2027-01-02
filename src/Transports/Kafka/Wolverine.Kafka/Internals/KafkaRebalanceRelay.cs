using Dekaf;
using Dekaf.Consumer;

namespace Wolverine.Kafka.Internals;

/// <summary>
/// Forwards a consumer's rebalance callbacks to its listener's offset committer. The relay is registered when the
/// consumer is built, before the listener and its committer exist.
///
/// <para>A database-mode listener (GH-3478) registers the relay as Dekaf's consumer-aware primary listener, so
/// the assignment callback can pause, seek and resume through the callback-scoped
/// <see cref="IRebalanceConsumer"/>; additional listeners registered through ConfigureConsumerBuilders still
/// run. Other listeners keep the additive registration, so a primary listener from ConfigureConsumerBuilders
/// keeps working there.</para>
/// </summary>
internal sealed class KafkaRebalanceRelay : IRebalanceListener, IConsumerAwareRebalanceListener
{
    public KafkaRebalanceRelay(bool consumerAware = false)
    {
        ConsumerAware = consumerAware;
    }

    internal bool ConsumerAware { get; }

    public KafkaOffsetCommitter? Committer { get; set; }

    public ValueTask OnPartitionsAssignedAsync(IEnumerable<TopicPartition> partitions,
        CancellationToken cancellationToken)
    {
        return assignedAsync(null, partitions, cancellationToken);
    }

    public ValueTask OnPartitionsAssignedAsync(IRebalanceConsumer consumer,
        IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
    {
        return assignedAsync(consumer, partitions, cancellationToken);
    }

    private ValueTask assignedAsync(IRebalanceConsumer? consumer, IEnumerable<TopicPartition> partitions,
        CancellationToken cancellationToken)
    {
        // GH-3478: in database commit mode the committer seeks assigned partitions to their stored
        // positions. Other strategies keep the broker position and do nothing here.
        var committer = Committer;
        return committer == null
            ? ValueTask.CompletedTask
            : committer.PartitionsAssignedAsync(consumer, partitions, cancellationToken);
    }

    public ValueTask OnPartitionsRevokedAsync(IEnumerable<TopicPartition> partitions,
        CancellationToken cancellationToken)
    {
        var committer = Committer;
        return committer == null ? ValueTask.CompletedTask : committer.PartitionsRevokedAsync(partitions);
    }

    public ValueTask OnPartitionsRevokedAsync(IRebalanceConsumer consumer,
        IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
    {
        return OnPartitionsRevokedAsync(partitions, cancellationToken);
    }

    public ValueTask OnPartitionsLostAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
    {
        Committer?.PartitionsLost(partitions);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnPartitionsLostAsync(IRebalanceConsumer consumer,
        IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
    {
        return OnPartitionsLostAsync(partitions, cancellationToken);
    }
}
