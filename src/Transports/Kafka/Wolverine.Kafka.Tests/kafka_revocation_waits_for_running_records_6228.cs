using System.Collections.Concurrent;
using System.Text;
using Dekaf;
using Dekaf.Consumer;
using Dekaf.Producer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Kafka.Internals;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-6228. librdkafka served a rebalance from inside the poll, so an inline listener let a partition go only once its
/// running handler returned. Dekaf delivers the revocation on its heartbeat path, and the revocation committed what had
/// finished and let go at once: the next owner started from the last committed offset and ran the record that was
/// still running on the first node. A revocation now waits, bounded, for the records still running on the partitions
/// it takes away, then commits them.
/// </summary>
public class kafka_revocation_waits_for_running_records_6228
{
    private static readonly TimeSpan theWait = TimeSpan.FromSeconds(30);
    private static readonly TopicPartition thePartition = new("t", 1);

    private readonly IKafkaConsumer<string, byte[]> theConsumer = Substitute.For<IKafkaConsumer<string, byte[]>>();

    private KafkaOffsetCommitter committerFor(CommitMode mode, TimeSpan wait)
    {
        var config = new KafkaConsumerOptions();
        KafkaOffsetCommitter.ApplyTo(config, mode);
        return new KafkaOffsetCommitter(theConsumer, config, mode, 100, TimeSpan.FromSeconds(5), NullLogger.Instance,
            wait);
    }

    private Task didNotCommitAsync() => theConsumer.DidNotReceive()
        .CommitAsync(Arg.Any<IEnumerable<TopicPartitionOffset>>(), Arg.Any<CancellationToken>()).AsTask();

    private Task committedAsync(long offset) => theConsumer.Received(1).CommitAsync(
        Arg.Is<IEnumerable<TopicPartitionOffset>>(list => list.Single().Partition == 1 && list.Single().Offset == offset),
        Arg.Any<CancellationToken>()).AsTask();

    [Theory]
    [InlineData(CommitMode.PerMessage)]
    [InlineData(CommitMode.StoreThenAutoFlush)]
    [InlineData(CommitMode.BatchCount)]
    public async Task the_revocation_waits_for_the_running_record_then_commits_it(CommitMode mode)
    {
        var committer = committerFor(mode, theWait);
        committer.Track("t", 1, 5);

        var revoking = committer.PartitionsRevokedAsync([thePartition]).AsTask();

        // Nothing has finished, so the partition is not let go
        revoking.IsCompleted.ShouldBeFalse();
        await didNotCommitAsync();

        // The handler returns
        committer.Complete("t", 1, 5);
        await revoking.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await committedAsync(6);
    }

    [Fact]
    public async Task the_revocation_waits_for_every_running_record_of_its_partitions()
    {
        var committer = committerFor(CommitMode.PerMessage, theWait);
        committer.Track("t", 1, 5);
        committer.Track("t", 1, 6);

        var revoking = committer.PartitionsRevokedAsync([thePartition]).AsTask();

        committer.Complete("t", 1, 6);

        // Woken by the completion of 6, it goes back to waiting for 5
        revoking.IsCompleted.ShouldBeFalse();

        committer.Complete("t", 1, 5);
        await revoking.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await committedAsync(7);
    }

    [Fact]
    public async Task a_record_running_on_a_partition_that_stays_does_not_hold_the_revocation()
    {
        var committer = committerFor(CommitMode.PerMessage, theWait);
        committer.Track("t", 2, 9);
        committer.Track("t", 1, 5);
        committer.Complete("t", 1, 5);

        var revoking = committer.PartitionsRevokedAsync([thePartition]).AsTask();

        revoking.IsCompleted.ShouldBeTrue();
        await revoking;
        await committedAsync(6);
    }

    [Fact]
    public async Task a_record_that_outlasts_the_wait_is_left_to_the_next_owner()
    {
        var committer = committerFor(CommitMode.PerMessage, TimeSpan.FromMilliseconds(50));
        committer.Track("t", 1, 5);

        await committer.PartitionsRevokedAsync([thePartition])
            .AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await didNotCommitAsync();

        // It finishes after the partition has gone, so it is not committed either
        committer.Complete("t", 1, 5);
        await committer.CommitCompletedAsync();
        await didNotCommitAsync();
    }

    [Fact]
    public async Task closing_the_consumer_ends_a_waiting_revocation()
    {
        var committer = committerFor(CommitMode.PerMessage, theWait);
        committer.Track("t", 1, 5);

        var revoking = committer.PartitionsRevokedAsync([thePartition]).AsTask();
        revoking.IsCompleted.ShouldBeFalse();

        committer.StopWaitingOnRevocations();

        await revoking.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await didNotCommitAsync();
    }

    [Fact]
    public async Task the_close_s_own_revocation_does_not_wait()
    {
        var committer = committerFor(CommitMode.PerMessage, theWait);
        committer.Track("t", 1, 5);
        committer.StopWaitingOnRevocations();

        var revoking = committer.PartitionsRevokedAsync([thePartition]).AsTask();

        revoking.IsCompleted.ShouldBeTrue();
        await revoking;
    }

    [Fact]
    public void the_wait_stays_inside_the_broker_s_default_session_timeout()
    {
        committerFor(CommitMode.PerMessage, TimeSpan.FromMinutes(5)).RevocationWait
            .ShouldBe(KafkaOffsetCommitter.MaximumRevocationWait);

        committerFor(CommitMode.PerMessage, TimeSpan.FromSeconds(10)).RevocationWait
            .ShouldBe(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task the_relay_hands_the_revocation_to_the_waiting_committer()
    {
        var committer = committerFor(CommitMode.PerMessage, theWait);
        var relay = new KafkaRebalanceRelay { Committer = committer };
        committer.Track("t", 1, 5);

        var revoking = relay.OnPartitionsRevokedAsync([thePartition], CancellationToken.None).AsTask();
        revoking.IsCompleted.ShouldBeFalse();

        committer.Complete("t", 1, 5);
        await revoking.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await committedAsync(6);
    }
}

/// <summary>
/// GH-6228 against the broker, as the issue reproduced it: two nodes of one service in one consumer group. The first
/// node is running the records of a two-partition topic when the second one joins, and the partition that moves to the
/// second node must not reach it until the first node has finished the record it is running there.
/// </summary>
public class kafka_rebalance_waits_for_running_records_6228
{
    public enum ListenerShape
    {
        // Both records are in handlers at once, so whichever partition moves, its record is still running
        Buffered,

        // The issue's shape: one record at a time, on the consume loop
        Inline
    }

    private static Task<IHost> nodeAsync(string topic, string groupId, RevocationProbeNode node, ListenerShape shape) =>
        WolverineHost.ForAsync(opts =>
        {
            opts.UseKafka(KafkaContainerFixture.ConnectionString).AutoProvision();
            var listener = opts.ListenToKafkaTopic(topic)
                .ReceiveRawJson<RevocationProbe>()
                .Specification(x => x.NumPartitions = 2)
                .ConfigureConsumer(x =>
                {
                    x.GroupId = groupId;
                    x.AutoOffsetReset = AutoOffsetReset.Earliest;
                });

            if (shape == ListenerShape.Inline)
            {
                listener.ProcessInline();
            }
            else
            {
                listener.BufferedInMemory();
            }

            opts.Services.AddSingleton(node);
            opts.Discovery.DisableConventionalDiscovery().IncludeType<RevocationProbeHandler>();
        });

    [Theory]
    [InlineData(ListenerShape.Buffered)]
    [InlineData(ListenerShape.Inline)]
    public async Task the_partition_that_moves_waits_for_its_running_record(ListenerShape shape)
    {
        var topic = "rbl-" + Guid.NewGuid().ToString("N");
        var groupId = Guid.NewGuid().ToString("N");

        var first = new RevocationProbeNode(blocks: true);
        var second = new RevocationProbeNode(blocks: false);

        try
        {
            using var firstHost = await nodeAsync(topic, groupId, first, shape);

            await using (var producer = await Dekaf.Kafka.CreateProducer<string, byte[]>()
                             .WithBootstrapServers(KafkaContainerFixture.ConnectionString)
                             .BuildAsync(TestContext.Current.CancellationToken))
            {
                foreach (var partition in new[] { 0, 1 })
                {
                    await producer.ProduceAsync(new ProducerMessage<string, byte[]>
                    {
                        Topic = topic,
                        Partition = partition,
                        Key = "r" + partition,
                        Value = Encoding.UTF8.GetBytes($"{{\"Id\":\"r{partition}\"}}")
                    }, TestContext.Current.CancellationToken);
                }
            }

            // The first node is inside the handler of every record it has taken: both of them when buffered, one when
            // inline, which handles one record at a time
            var expected = shape == ListenerShape.Buffered ? 2 : 1;
            await waitForAsync(() => first.Started.Count == expected, () => $"first started [{first.Describe()}]");
            var running = first.Started.ToArray();

            var committer = kafkaListener(firstHost).Committer;

            using var secondHost = await nodeAsync(topic, groupId, second, shape);

            // The second node joins the group, and one partition moves to it. Either the first node's revocation is
            // waiting for that partition's running record, or the partition had no running record and the second
            // node starts on it
            await waitForAsync(() => committer.IsWaitingOnRevocation || !second.Started.IsEmpty,
                () => $"first started [{first.Describe()}], second started [{second.Describe()}]");

            // Before GH-6228 the partition moved at once and the second node ran the record the first was still in
            second.Started.ShouldNotContain(x => running.Contains(x));

            first.Release();

            await waitForAsync(() => first.Finished.Union(second.Finished).Distinct().Count() == 2,
                () => $"first finished [{string.Join(", ", first.Finished)}], second finished [{string.Join(", ", second.Finished)}]");

            // Each record ran on one node only
            second.Started.ShouldNotContain(x => running.Contains(x));
            first.Started.Concat(second.Started).OrderBy(x => x).ShouldBe(["r0", "r1"]);
        }
        finally
        {
            first.Release();
        }
    }

    private static KafkaListener kafkaListener(IHost host)
    {
        var agent = host.GetRuntime().Endpoints.ActiveListeners().OfType<ListeningAgent>()
            .Single(x => x.Endpoint is KafkaTopic);
        return agent.Listener.ShouldBeOfType<KafkaListener>();
    }

    private static async Task waitForAsync(Func<bool> condition, Func<string> describe)
    {
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(60);
        while (DateTimeOffset.UtcNow < cutoff)
        {
            if (condition()) return;
            await Task.Delay(100);
        }

        throw new TimeoutException("Timed out: " + describe());
    }
}

public record RevocationProbe(string Id);

public class RevocationProbeNode(bool blocks)
{
    private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConcurrentQueue<string> Started { get; } = new();
    public ConcurrentQueue<string> Finished { get; } = new();

    public async Task HandleAsync(string id)
    {
        Started.Enqueue(id);
        if (blocks) await _gate.Task;
        Finished.Enqueue(id);
    }

    public void Release() => _gate.TrySetResult();

    public string Describe() => string.Join(", ", Started);
}

public class RevocationProbeHandler
{
    public Task Handle(RevocationProbe message, RevocationProbeNode node) => node.HandleAsync(message.Id);
}
