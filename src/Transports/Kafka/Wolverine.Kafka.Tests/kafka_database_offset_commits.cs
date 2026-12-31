using Dekaf;
using Dekaf.Consumer;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.Kafka.Internals;

namespace Wolverine.Kafka.Tests;

// GH-3478 leg 1: CommitMode.Database persists the offset watermark to an IKafkaOffsetStore instead of
// committing to the broker, and seeks to the stored position on partition assignment. No broker needed.
public class kafka_database_offset_commits
{
    private readonly IKafkaConsumer<string, byte[]> theConsumer = Substitute.For<IKafkaConsumer<string, byte[]>>();
    private readonly RecordingOffsetStore theStore = new();

    private KafkaOffsetCommitter committerFor(IKafkaOffsetStore? store = null, string? groupId = "orders-group",
        KafkaConsumerOptions? config = null)
    {
        config ??= new KafkaConsumerOptions { GroupId = groupId };
        KafkaOffsetCommitter.ApplyTo(config, CommitMode.Database);
        return new KafkaOffsetCommitter(theConsumer, config, CommitMode.Database, 100,
            TimeSpan.FromSeconds(5), NullLogger.Instance, default, store ?? theStore);
    }

    [Fact]
    public void database_mode_resolves_to_database_strategy_even_with_explicit_autocommit()
    {
        KafkaOffsetCommitter.ResolveStrategy(
                new KafkaConsumerOptions { OffsetCommitMode = OffsetCommitMode.Auto }, CommitMode.Database)
            .ShouldBe(KafkaOffsetCommitter.Strategy.Database);
    }

    [Fact]
    public void apply_to_database_wires_manual_and_disables_offset_store()
    {
        var config = new KafkaConsumerOptions { OffsetCommitMode = OffsetCommitMode.Auto };
        KafkaOffsetCommitter.ApplyTo(config, CommitMode.Database);

        config.OffsetCommitMode.ShouldBe(OffsetCommitMode.Manual);
        config.EnableAutoOffsetStore.ShouldBe(false);
    }

    [Fact]
    public void database_mode_without_a_store_fails_fast()
    {
        var config = new KafkaConsumerOptions { GroupId = "orders-group" };
        Should.Throw<InvalidOperationException>(() => new KafkaOffsetCommitter(theConsumer, config,
            CommitMode.Database, 100, TimeSpan.FromSeconds(5), NullLogger.Instance));
    }

    [Fact]
    public void database_mode_without_a_group_id_fails_fast()
    {
        var config = new KafkaConsumerOptions();
        Should.Throw<InvalidOperationException>(() => new KafkaOffsetCommitter(theConsumer, config,
            CommitMode.Database, 100, TimeSpan.FromSeconds(5), NullLogger.Instance, default, theStore));
    }

    [Fact]
    public async Task completions_persist_the_watermark_and_never_touch_the_broker()
    {
        var committer = committerFor();

        committer.Track("orders", 0, 9);
        committer.Complete("orders", 0, 9);
        committer.Track("orders", 1, 4);
        committer.Complete("orders", 1, 4);
        await committer.CommitCompletedAsync();

        theStore.Stored.Count.ShouldBe(1);
        theStore.Stored[0].GroupId.ShouldBe("orders-group");
        theStore.Stored[0].Offsets.OrderBy(x => x.Partition).ShouldBe(
            [new KafkaStoredOffset("orders", 0, 10), new KafkaStoredOffset("orders", 1, 5)]);

        await theConsumer.DidNotReceive()
            .CommitAsync(Arg.Any<IEnumerable<TopicPartitionOffset>>(), Arg.Any<CancellationToken>());
        theConsumer.DidNotReceive().StoreOffset(Arg.Any<TopicPartitionOffset>());
    }

    [Fact]
    public async Task the_watermark_never_persists_past_an_in_flight_offset()
    {
        var committer = committerFor();

        committer.Track("orders", 0, 10);
        committer.Track("orders", 0, 11);
        committer.Complete("orders", 0, 11);
        await committer.CommitCompletedAsync();

        // 10 is still running, so nothing past it can be stored yet
        theStore.Stored.ShouldBeEmpty();

        committer.Complete("orders", 0, 10);
        await committer.CommitCompletedAsync();

        theStore.Stored[^1].Offsets.ShouldBe([new KafkaStoredOffset("orders", 0, 12)]);
    }

    [Fact]
    public async Task a_revocation_flushes_to_the_store_not_the_broker()
    {
        var committer = committerFor();

        committer.Track("orders", 1, 5);
        committer.Complete("orders", 1, 5);
        await committer.PartitionsRevokedAsync([new TopicPartition("orders", 1)]);

        theStore.Stored.SelectMany(x => x.Offsets).ShouldBe([new KafkaStoredOffset("orders", 1, 6)]);
        await theConsumer.DidNotReceive()
            .CommitAsync(Arg.Any<IEnumerable<TopicPartitionOffset>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task assignment_seeks_only_partitions_with_a_stored_position()
    {
        theStore.Seed(new KafkaStoredOffset("orders", 0, 42));
        var committer = committerFor();

        await committer.PartitionsAssignedAsync(
            [new TopicPartition("orders", 0), new TopicPartition("orders", 1)], CancellationToken.None);

        theConsumer.Positions.Received(1).Seek(Arg.Is<TopicPartitionOffset>(
            x => x.Topic == "orders" && x.Partition == 0 && x.Offset == 42));
        theConsumer.Positions.DidNotReceive().Seek(Arg.Is<TopicPartitionOffset>(x => x.Partition == 1));
    }

    [Fact]
    public async Task assignment_in_a_broker_strategy_does_not_seek_or_load()
    {
        var config = new KafkaConsumerOptions { GroupId = "orders-group" };
        KafkaOffsetCommitter.ApplyTo(config, CommitMode.PerMessage);
        var committer = new KafkaOffsetCommitter(theConsumer, config, CommitMode.PerMessage, 100,
            TimeSpan.FromSeconds(5), NullLogger.Instance);

        await committer.PartitionsAssignedAsync([new TopicPartition("orders", 0)], CancellationToken.None);

        theConsumer.Positions.DidNotReceive().Seek(Arg.Any<TopicPartitionOffset>());
        theStore.Loads.ShouldBe(0);
    }

    [Fact]
    public async Task a_failing_store_does_not_fail_the_rebalance()
    {
        var committer = committerFor(new ThrowingOffsetStore());

        // Must not throw: the consumer falls back to the broker position
        await committer.PartitionsAssignedAsync([new TopicPartition("orders", 0)], CancellationToken.None);
    }

    private sealed class RecordingOffsetStore : IKafkaOffsetStore
    {
        private readonly Dictionary<(string, int), long> _positions = new();
        public List<(string GroupId, KafkaStoredOffset[] Offsets)> Stored { get; } = [];
        public int Loads { get; private set; }

        public void Seed(KafkaStoredOffset offset) => _positions[(offset.Topic, offset.Partition)] = offset.NextOffset;

        public ValueTask<IReadOnlyList<KafkaStoredOffset>> LoadAsync(string groupId,
            IReadOnlyCollection<(string Topic, int Partition)> partitions, CancellationToken cancellationToken)
        {
            Loads++;
            IReadOnlyList<KafkaStoredOffset> result = partitions
                .Where(p => _positions.ContainsKey(p))
                .Select(p => new KafkaStoredOffset(p.Topic, p.Partition, _positions[p]))
                .ToArray();
            return ValueTask.FromResult(result);
        }

        public ValueTask StoreAsync(string groupId, IReadOnlyCollection<KafkaStoredOffset> offsets,
            CancellationToken cancellationToken)
        {
            Stored.Add((groupId, offsets.ToArray()));
            foreach (var offset in offsets)
            {
                _positions[(offset.Topic, offset.Partition)] = offset.NextOffset;
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingOffsetStore : IKafkaOffsetStore
    {
        public ValueTask<IReadOnlyList<KafkaStoredOffset>> LoadAsync(string groupId,
            IReadOnlyCollection<(string Topic, int Partition)> partitions, CancellationToken cancellationToken)
            => throw new InvalidOperationException("database is down");

        public ValueTask StoreAsync(string groupId, IReadOnlyCollection<KafkaStoredOffset> offsets,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("database is down");
    }
}
