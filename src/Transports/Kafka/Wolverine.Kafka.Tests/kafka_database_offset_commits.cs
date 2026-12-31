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
    private readonly IRebalanceConsumer theRebalanceConsumer = Substitute.For<IRebalanceConsumer>();
    private readonly RecordingOffsetStore theStore = new();

    public kafka_database_offset_commits()
    {
        theRebalanceConsumer.Paused.Returns(new HashSet<TopicPartition>());
        theConsumer.Paused.Returns(new HashSet<TopicPartition>());
        theConsumer.Assignment.Returns(new HashSet<TopicPartition> { new("orders", 0), new("orders", 1) });
    }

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
        theStore.Stored[0].Key.ShouldBe(new KafkaOffsetStoreKey("kafka", null, "orders-group"));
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

        await committer.PartitionsAssignedAsync(theRebalanceConsumer,
            [new TopicPartition("orders", 0), new TopicPartition("orders", 1)], CancellationToken.None);

        // The seek goes through the callback-scoped consumer, and the partitions resume after it
        theRebalanceConsumer.Received(1).Pause(Arg.Any<TopicPartition[]>());
        theRebalanceConsumer.Received(1).Seek(Arg.Is<TopicPartitionOffset>(
            x => x.Topic == "orders" && x.Partition == 0 && x.Offset == 42));
        theRebalanceConsumer.DidNotReceive().Seek(Arg.Is<TopicPartitionOffset>(x => x.Partition == 1));
        theRebalanceConsumer.Received(1).Resume(Arg.Any<TopicPartition[]>());
        theConsumer.Positions.DidNotReceive().Seek(Arg.Any<TopicPartitionOffset>());
    }

    [Fact]
    public async Task assignment_in_a_broker_strategy_does_not_seek_or_load()
    {
        var config = new KafkaConsumerOptions { GroupId = "orders-group" };
        KafkaOffsetCommitter.ApplyTo(config, CommitMode.PerMessage);
        var committer = new KafkaOffsetCommitter(theConsumer, config, CommitMode.PerMessage, 100,
            TimeSpan.FromSeconds(5), NullLogger.Instance);

        await committer.PartitionsAssignedAsync(theRebalanceConsumer, [new TopicPartition("orders", 0)],
            CancellationToken.None);

        theRebalanceConsumer.DidNotReceive().Seek(Arg.Any<TopicPartitionOffset>());
        theStore.Loads.ShouldBe(0);
    }

    [Fact]
    public async Task a_failing_store_pauses_the_partition_and_never_falls_back_to_the_broker()
    {
        var committer = committerFor(new ThrowingOffsetStore());
        committer.OffsetLoadRetryDelay = TimeSpan.FromMilliseconds(10);

        // Must not throw, and must not consume from the broker position this mode never commits to:
        // the partition stays paused while the load is retried
        await committer.PartitionsAssignedAsync(theRebalanceConsumer, [new TopicPartition("orders", 0)],
            CancellationToken.None);

        theRebalanceConsumer.Received(1).Pause(Arg.Any<TopicPartition[]>());
        theRebalanceConsumer.DidNotReceive().Resume(Arg.Any<TopicPartition[]>());
        theRebalanceConsumer.DidNotReceive().Seek(Arg.Any<TopicPartitionOffset>());
        committer.StopWaitingOnRevocations();
    }

    [Fact]
    public async Task a_store_that_recovers_inside_the_callback_seeks_and_resumes()
    {
        theStore.Seed(new KafkaStoredOffset("orders", 0, 42));
        var committer = committerFor(new FlakyOffsetStore(theStore, failures: 2));
        committer.OffsetLoadRetryDelay = TimeSpan.FromMilliseconds(10);

        await committer.PartitionsAssignedAsync(theRebalanceConsumer, [new TopicPartition("orders", 0)],
            CancellationToken.None);

        theRebalanceConsumer.Received(1).Seek(Arg.Is<TopicPartitionOffset>(x => x.Offset == 42));
        theRebalanceConsumer.Received(1).Resume(Arg.Any<TopicPartition[]>());
    }

    [Fact]
    public async Task a_store_that_recovers_later_resumes_the_paused_partition()
    {
        theStore.Seed(new KafkaStoredOffset("orders", 0, 42));
        // Fails through the callback retries, then recovers for the background retry
        var committer = committerFor(new FlakyOffsetStore(theStore, failures: 3));
        committer.OffsetLoadRetryDelay = TimeSpan.FromMilliseconds(10);

        await committer.PartitionsAssignedAsync(theRebalanceConsumer, [new TopicPartition("orders", 0)],
            CancellationToken.None);
        theRebalanceConsumer.DidNotReceive().Resume(Arg.Any<TopicPartition[]>());

        var cutoff = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < cutoff &&
               !theConsumer.Partitions.ReceivedCalls().Any(x => x.GetMethodInfo().Name == "Resume"))
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        theConsumer.Positions.Received(1).Seek(Arg.Is<TopicPartitionOffset>(x => x.Offset == 42));
        theConsumer.Partitions.Received(1).Resume(Arg.Any<TopicPartition[]>());
        committer.StopWaitingOnRevocations();
    }

    [Fact]
    public async Task assignment_does_not_clear_the_revoked_set_in_any_commit_mode()
    {
        // GH-6228 regression: a partition revoked with offsets 10 and 11 running and handed straight back
        // must not let the old run of 11 commit past the redelivered 10
        var config = new KafkaConsumerOptions { GroupId = "orders-group" };
        KafkaOffsetCommitter.ApplyTo(config, CommitMode.PerMessage);
        var committer = new KafkaOffsetCommitter(theConsumer, config, CommitMode.PerMessage, 100,
            TimeSpan.FromSeconds(5), NullLogger.Instance);

        committer.Track("orders", 0, 10);
        committer.Track("orders", 0, 11);
        await committer.PartitionsRevokedAsync([new TopicPartition("orders", 0)]);
        await committer.PartitionsAssignedAsync(theRebalanceConsumer, [new TopicPartition("orders", 0)],
            CancellationToken.None);

        committer.Complete("orders", 0, 11);
        await committer.CommitCompletedAsync();
        await theConsumer.DidNotReceive()
            .CommitAsync(Arg.Any<IEnumerable<TopicPartitionOffset>>(), Arg.Any<CancellationToken>());

        committer.Track("orders", 0, 10);
        committer.Complete("orders", 0, 10);
        await committer.CommitCompletedAsync();
        await theConsumer.Received(1).CommitAsync(
            Arg.Is<IEnumerable<TopicPartitionOffset>>(x => x.Single().Offset == 11),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task stored_offsets_are_keyed_by_broker_tenant_and_group()
    {
        var config = new KafkaConsumerOptions { GroupId = "orders-group" };
        KafkaOffsetCommitter.ApplyTo(config, CommitMode.Database);
        var key = new KafkaOffsetStoreKey("kafka", "tenant-a", "orders-group");
        var committer = new KafkaOffsetCommitter(theConsumer, config, CommitMode.Database, 100,
            TimeSpan.FromSeconds(5), NullLogger.Instance, default, theStore, key);

        committer.Track("orders", 0, 9);
        committer.Complete("orders", 0, 9);
        await committer.CommitCompletedAsync();
        await committer.PartitionsAssignedAsync(theRebalanceConsumer, [new TopicPartition("orders", 0)],
            CancellationToken.None);

        theStore.Stored[0].Key.ShouldBe(key);
        theStore.LoadedKeys.ShouldBe([key]);
    }

    private sealed class RecordingOffsetStore : IKafkaOffsetStore
    {
        private readonly Dictionary<(string, int), long> _positions = new();
        public List<(KafkaOffsetStoreKey Key, KafkaStoredOffset[] Offsets)> Stored { get; } = [];
        public List<KafkaOffsetStoreKey> LoadedKeys { get; } = [];
        public int Loads { get; private set; }

        public void Seed(KafkaStoredOffset offset) => _positions[(offset.Topic, offset.Partition)] = offset.NextOffset;

        public ValueTask<IReadOnlyList<KafkaStoredOffset>> LoadAsync(KafkaOffsetStoreKey key,
            IReadOnlyCollection<(string Topic, int Partition)> partitions, CancellationToken cancellationToken)
        {
            Loads++;
            LoadedKeys.Add(key);
            IReadOnlyList<KafkaStoredOffset> result = partitions
                .Where(p => _positions.ContainsKey(p))
                .Select(p => new KafkaStoredOffset(p.Topic, p.Partition, _positions[p]))
                .ToArray();
            return ValueTask.FromResult(result);
        }

        public ValueTask StoreAsync(KafkaOffsetStoreKey key, IReadOnlyCollection<KafkaStoredOffset> offsets,
            CancellationToken cancellationToken)
        {
            Stored.Add((key, offsets.ToArray()));
            foreach (var offset in offsets)
            {
                _positions[(offset.Topic, offset.Partition)] = offset.NextOffset;
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class FlakyOffsetStore : IKafkaOffsetStore
    {
        private readonly IKafkaOffsetStore _inner;
        private int _failures;

        public FlakyOffsetStore(IKafkaOffsetStore inner, int failures)
        {
            _inner = inner;
            _failures = failures;
        }

        public ValueTask<IReadOnlyList<KafkaStoredOffset>> LoadAsync(KafkaOffsetStoreKey key,
            IReadOnlyCollection<(string Topic, int Partition)> partitions, CancellationToken cancellationToken)
        {
            if (_failures-- > 0) throw new InvalidOperationException("database is down");
            return _inner.LoadAsync(key, partitions, cancellationToken);
        }

        public ValueTask StoreAsync(KafkaOffsetStoreKey key, IReadOnlyCollection<KafkaStoredOffset> offsets,
            CancellationToken cancellationToken)
            => _inner.StoreAsync(key, offsets, cancellationToken);
    }

    private sealed class ThrowingOffsetStore : IKafkaOffsetStore
    {
        public ValueTask<IReadOnlyList<KafkaStoredOffset>> LoadAsync(KafkaOffsetStoreKey key,
            IReadOnlyCollection<(string Topic, int Partition)> partitions, CancellationToken cancellationToken)
            => throw new InvalidOperationException("database is down");

        public ValueTask StoreAsync(KafkaOffsetStoreKey key, IReadOnlyCollection<KafkaStoredOffset> offsets,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("database is down");
    }
}
