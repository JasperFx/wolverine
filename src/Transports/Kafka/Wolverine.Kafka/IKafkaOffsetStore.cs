namespace Wolverine.Kafka;

/// <summary>
/// One stored Kafka consumer position: the next offset to read for a topic partition, using the same
/// convention as a broker commit (last processed offset + 1). See GH-3478.
/// </summary>
public sealed record KafkaStoredOffset(string Topic, int Partition, long NextOffset);

/// <summary>
/// Persistence for Kafka consumer offsets when a listener uses <see cref="CommitMode.Database"/> (GH-3478).
/// Wolverine persists the same contiguous offset watermark it would otherwise commit to the broker, and on
/// partition assignment seeks the consumer to the stored position instead of the broker-committed one, so
/// progress lives in the application's own database rather than in Kafka's consumer-group state.
///
/// <para>Implementations are expected to upsert by (group id, topic, partition) and to never move a stored
/// position backwards. The exactly-once guarantee comes from writing the offset in the same database
/// transaction as the handler's own side effects; an implementation that writes offsets on a separate
/// connection still gives at-least-once delivery with database-held progress, but not atomicity.</para>
/// </summary>
public interface IKafkaOffsetStore
{
    /// <summary>
    /// Load the stored positions for the given consumer group and topic partitions. Partitions with no
    /// stored position are simply absent from the result; the consumer then starts from its normal
    /// broker position / auto.offset.reset for those partitions.
    /// </summary>
    ValueTask<IReadOnlyList<KafkaStoredOffset>> LoadAsync(string groupId,
        IReadOnlyCollection<(string Topic, int Partition)> partitions, CancellationToken cancellationToken);

    /// <summary>
    /// Persist the given next-offsets for the consumer group. Called with every partition whose watermark
    /// advanced in one consume pass, on revocation, and on graceful shutdown.
    /// </summary>
    ValueTask StoreAsync(string groupId, IReadOnlyCollection<KafkaStoredOffset> offsets,
        CancellationToken cancellationToken);
}
