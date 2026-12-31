namespace Wolverine.Kafka;

/// <summary>
/// One stored Kafka consumer position: the next offset to read for a topic partition, using the same
/// convention as a broker commit (last processed offset + 1). See GH-3478.
/// </summary>
public sealed record KafkaStoredOffset(string Topic, int Partition, long NextOffset);

/// <summary>
/// The identity a stored Kafka position belongs to (GH-3478, GH-3303). Broker-per-tenant listeners share
/// topic names and the consumer group id across clusters, so the broker (transport) name and tenant id are
/// part of the key: without them, two clusters would overwrite each other's positions. <see cref="TenantId"/>
/// is null for the transport's own cluster.
/// </summary>
public sealed record KafkaOffsetStoreKey(string Broker, string? TenantId, string GroupId);

/// <summary>
/// Persistence for Kafka consumer offsets when a listener uses <see cref="CommitMode.Database"/> (GH-3478):
/// database-held offsets, at-least-once. Wolverine persists the same contiguous offset watermark it would
/// otherwise commit to the broker, and on partition assignment seeks the consumer to the stored position
/// instead of the broker-committed one, so progress lives in the application's own database rather than in
/// Kafka's consumer-group state.
///
/// <para>The offset is written from the commit loop after the handlers finish, on its own path, so this is
/// at-least-once, not exactly-once: a crash between a handler's side effects and the offset write redelivers
/// the record. Exactly-once (leg 1 of GH-3478) needs the offset stored in the same transaction as the
/// handler's side effects, which this interface does not do.</para>
///
/// <para>Implementations are expected to upsert by (broker, tenant id, group id, topic, partition) and to
/// never move a stored position backwards.</para>
/// </summary>
public interface IKafkaOffsetStore
{
    /// <summary>
    /// Load the stored positions for the given key and topic partitions. Partitions with no stored position
    /// are simply absent from the result; the consumer then starts from its normal broker position /
    /// auto.offset.reset for those partitions. If loading throws, Wolverine pauses the assigned partitions
    /// and retries rather than falling back to the broker position, which this mode never commits to.
    /// </summary>
    ValueTask<IReadOnlyList<KafkaStoredOffset>> LoadAsync(KafkaOffsetStoreKey key,
        IReadOnlyCollection<(string Topic, int Partition)> partitions, CancellationToken cancellationToken);

    /// <summary>
    /// Persist the given next-offsets for the key. Called with every partition whose watermark advanced in
    /// one consume pass, on revocation, and on graceful shutdown.
    /// </summary>
    ValueTask StoreAsync(KafkaOffsetStoreKey key, IReadOnlyCollection<KafkaStoredOffset> offsets,
        CancellationToken cancellationToken);
}
