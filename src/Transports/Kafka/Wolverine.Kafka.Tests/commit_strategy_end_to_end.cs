using System.Collections.Concurrent;
using Bobcat;
using Dekaf.Consumer;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.ComplianceTests;

namespace Wolverine.Kafka.Tests;

// GH-3150: end-to-end proof that the default StoreThenAutoFlush commit strategy actually commits the
// processed offsets — a second consumer in the same group resumes past them rather than reprocessing.
public class commit_strategy_end_to_end
{
    private readonly BrokerName brokerName = new("commit3150");

    private Task<IHost> publisherAsync(string topicName) => WolverineHost.ForAsync(opts =>
    {
        opts.AddNamedKafkaBroker(brokerName, KafkaContainerFixture.ConnectionString).AutoProvision();
        opts.PublishAllMessages().ToKafkaTopicOnNamedBroker(brokerName, topicName).SendInline();
    });

    private Task<IHost> receiverAsync(string topicName, string groupId) => WolverineHost.ForAsync(opts =>
    {
        opts.AddNamedKafkaBroker(brokerName, KafkaContainerFixture.ConnectionString).AutoProvision();
        opts.ListenToKafkaTopicOnNamedBroker(brokerName, topicName)
            .ProcessInline()
            // Default CommitMode (StoreThenAutoFlush) — not overridden.
            .ConfigureConsumer(x =>
            {
                x.GroupId = groupId;
                x.AutoOffsetReset = AutoOffsetReset.Earliest;
            });

        opts.Discovery.DisableConventionalDiscovery().IncludeType<CommitResumeHandler>();
    });

    [Fact]
    public async Task second_consumer_in_same_group_resumes_past_committed_offsets()
    {
        var topic = Guid.NewGuid().ToString();
        var groupId = Guid.NewGuid().ToString();

        using var publisher = await publisherAsync(topic);

        // --- Phase 1: first consumer processes the initial batch, then shuts down gracefully ---
        var firstBatch = new ConcurrentBag<string>();
        CommitResumeState.Sink = firstBatch;

        var first = await receiverAsync(topic, groupId);
        for (var i = 0; i < 5; i++)
        {
            await publisher.SendAsync(new CommitResumeMessage { Id = "first-" + i });
        }

        await waitForCountAsync(firstBatch, 5);

        // Graceful shutdown flushes/commits the stored offsets (StoreThenAutoFlush + clean Close).
        await first.StopAsync(TestContext.Current.CancellationToken);
        first.Dispose();

        // --- Phase 2: a fresh consumer in the SAME group should only see the new messages ---
        var secondBatch = new ConcurrentBag<string>();
        CommitResumeState.Sink = secondBatch;

        using var second = await receiverAsync(topic, groupId);
        for (var i = 0; i < 3; i++)
        {
            await publisher.SendAsync(new CommitResumeMessage { Id = "second-" + i });
        }

        await waitForCountAsync(secondBatch, 3);

        // Watch for any (incorrect) redelivery of the first batch
        (await SpecAssert.ContinuallyAsync(() => !secondBatch.Any(x => x.StartsWith("first-")), TimeSpan.FromSeconds(1),
                cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("The second consumer reprocessed already-committed messages — offsets were not committed/flushed");
        secondBatch.Count(x => x.StartsWith("second-")).ShouldBe(3);
    }

    private Task<IHost> databaseReceiverAsync(string topicName, string groupId, IKafkaOffsetStore store) =>
        WolverineHost.ForAsync(opts =>
        {
            opts.AddNamedKafkaBroker(brokerName, KafkaContainerFixture.ConnectionString).AutoProvision();
            opts.ListenToKafkaTopicOnNamedBroker(brokerName, topicName)
                .ProcessInline()
                // GH-3478: database-held offsets, at-least-once. No broker commits in this mode, so a
                // restart can only resume from the store.
                .CommitOffsetsToDatabase(store)
                .ConfigureConsumer(x =>
                {
                    x.GroupId = groupId;
                    x.AutoOffsetReset = AutoOffsetReset.Earliest;
                });

            opts.Discovery.DisableConventionalDiscovery().IncludeType<CommitResumeHandler>();
        });

    [Fact]
    public async Task database_mode_restart_resumes_from_the_stored_offset()
    {
        var topic = Guid.NewGuid().ToString();
        var groupId = Guid.NewGuid().ToString();
        var store = new InMemoryKafkaOffsetStore();

        using var publisher = await publisherAsync(topic);

        var firstBatch = new ConcurrentBag<string>();
        CommitResumeState.Sink = firstBatch;

        var first = await databaseReceiverAsync(topic, groupId, store);
        for (var i = 0; i < 5; i++)
        {
            await publisher.SendAsync(new CommitResumeMessage { Id = "first-" + i });
        }

        await waitForCountAsync(firstBatch, 5);
        await first.StopAsync(TestContext.Current.CancellationToken);
        first.Dispose();

        store.Positions.Values.ShouldContain(5);

        var secondBatch = new ConcurrentBag<string>();
        CommitResumeState.Sink = secondBatch;

        using var second = await databaseReceiverAsync(topic, groupId, store);
        for (var i = 0; i < 3; i++)
        {
            await publisher.SendAsync(new CommitResumeMessage { Id = "second-" + i });
        }

        await waitForCountAsync(secondBatch, 3);
        await Task.Delay(1000, TestContext.Current.CancellationToken);

        secondBatch.ShouldNotContain(x => x.StartsWith("first-"),
            "The restarted consumer reprocessed messages instead of resuming from the stored offset");
        secondBatch.Count(x => x.StartsWith("second-")).ShouldBe(3);
    }

    private static async Task waitForCountAsync(ConcurrentBag<string> bag, int count, int timeoutMs = 30000)
    {
        var cutoff = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < cutoff)
        {
            if (bag.Count >= count) return;
            await Task.Delay(100);
        }

        throw new TimeoutException($"Only received {bag.Count} of {count} expected messages within {timeoutMs}ms");
    }
    [Fact]
    public async Task postgresql_database_mode_restart_resumes_from_the_stored_offset()
    {
        var topic = Guid.NewGuid().ToString();
        var groupId = Guid.NewGuid().ToString();
        var schemaName = "kafka_offsets_" + Guid.NewGuid().ToString("N")[..16];
        var store = new Wolverine.Kafka.Postgresql.PostgresqlKafkaOffsetStore(IntegrationTests.Servers.PostgresConnectionString, schemaName);

        using var publisher = await publisherAsync(topic);

        var firstBatch = new ConcurrentBag<string>();
        CommitResumeState.Sink = firstBatch;

        var first = await databaseReceiverAsync(topic, groupId, store);
        for (var i = 0; i < 5; i++)
        {
            await publisher.SendAsync(new CommitResumeMessage { Id = "first-" + i });
        }

        await waitForCountAsync(firstBatch, 5);
        await first.StopAsync(TestContext.Current.CancellationToken);
        first.Dispose();


        var secondBatch = new ConcurrentBag<string>();
        CommitResumeState.Sink = secondBatch;

        using var second = await databaseReceiverAsync(topic, groupId, new Wolverine.Kafka.Postgresql.PostgresqlKafkaOffsetStore(IntegrationTests.Servers.PostgresConnectionString, schemaName));
        for (var i = 0; i < 3; i++)
        {
            await publisher.SendAsync(new CommitResumeMessage { Id = "second-" + i });
        }

        await waitForCountAsync(secondBatch, 3);
        await Task.Delay(1000, TestContext.Current.CancellationToken);

        secondBatch.ShouldNotContain(x => x.StartsWith("first-"),
            "The restarted consumer reprocessed messages instead of resuming from the stored offset");
        secondBatch.Count(x => x.StartsWith("second-")).ShouldBe(3);
    }

}

public class CommitResumeMessage
{
    public string Id { get; set; } = string.Empty;
}

public static class CommitResumeState
{
    public static ConcurrentBag<string>? Sink;
}

public class CommitResumeHandler
{
    public static void Handle(CommitResumeMessage message)
    {
        CommitResumeState.Sink?.Add(message.Id);
    }
}

// GH-3478: in-memory IKafkaOffsetStore for the database-mode restart test
public sealed class InMemoryKafkaOffsetStore : IKafkaOffsetStore
{
    public ConcurrentDictionary<(KafkaOffsetStoreKey Key, string Topic, int Partition), long> Positions { get; } =
        new();

    public ValueTask<IReadOnlyList<KafkaStoredOffset>> LoadAsync(KafkaOffsetStoreKey key,
        IReadOnlyCollection<(string Topic, int Partition)> partitions, CancellationToken cancellationToken)
    {
        IReadOnlyList<KafkaStoredOffset> result = partitions
            .Where(p => Positions.ContainsKey((key, p.Topic, p.Partition)))
            .Select(p => new KafkaStoredOffset(p.Topic, p.Partition, Positions[(key, p.Topic, p.Partition)]))
            .ToArray();
        return ValueTask.FromResult(result);
    }

    public ValueTask StoreAsync(KafkaOffsetStoreKey key, IReadOnlyCollection<KafkaStoredOffset> offsets,
        CancellationToken cancellationToken)
    {
        foreach (var offset in offsets)
        {
            Positions.AddOrUpdate((key, offset.Topic, offset.Partition), offset.NextOffset,
                (_, current) => Math.Max(current, offset.NextOffset));
        }

        return ValueTask.CompletedTask;
    }
}
