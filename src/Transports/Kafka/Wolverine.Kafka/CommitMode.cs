namespace Wolverine.Kafka;

/// <summary>
/// Controls how a Kafka listener commits consumer offsets back to the broker. See GH-3150.
/// </summary>
public enum CommitMode
{
    /// <summary>
    /// Commit each finished message's offset on the listener's next consume pass, at most a second after it
    /// finishes, with every partition that advanced in one commit. Strict at-least-once with minimal
    /// reprocessing on restart, but the slowest option: the consume loop waits on a broker round trip whenever
    /// something finished.
    /// </summary>
    PerMessage,

    /// <summary>
    /// (Default) Store each successfully processed offset locally (<c>EnableAutoOffsetStore=false</c> +
    /// <c>StoreOffset</c>) and let Kafka's background auto-committer flush them on
    /// <c>AutoCommitIntervalMs</c>. Non-blocking, at-least-once, and the idiomatic high-throughput
    /// Kafka model.
    /// </summary>
    StoreThenAutoFlush,

    /// <summary>
    /// Wolverine commits the contiguous offset watermark after every N successfully processed
    /// messages. Never commits ahead of the lowest in-flight offset.
    /// </summary>
    BatchCount,

    /// <summary>
    /// Wolverine commits the contiguous offset watermark once at least the configured interval has
    /// elapsed since the previous commit. Never commits ahead of the lowest in-flight offset.
    /// </summary>
    BatchInterval,

    /// <summary>
    /// Persist the contiguous offset watermark to the application's own database through an
    /// <see cref="IKafkaOffsetStore"/> instead of committing it to the broker, and seek to the stored
    /// position when partitions are assigned. Broker auto-commit is disabled and Wolverine issues no
    /// broker offset commits in this mode. This is database-held offsets, at-least-once: the offset is
    /// written after the handlers finish, on its own path, so a crash can redeliver. It is not the
    /// exactly-once leg of GH-3478, which needs the offset in the handler's own transaction. Durable
    /// (inbox-backed) endpoints already deduplicate, so this mode is mainly for Buffered/Inline
    /// endpoints that want database-held progress without Kafka transactions.
    /// </summary>
    Database
}
