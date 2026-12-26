using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Consumer;
using Azure.Messaging.EventHubs.Primitives;
using Azure.Messaging.EventHubs.Processor;
using Azure.Messaging.EventHubs.Producer;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine.AzureEventHubs.Internal;
using Xunit;

namespace Wolverine.AzureEventHubs.Tests;

public class EventHubCheckpointingTests
{
    private readonly RecordingStore theStore = new();
    private readonly EventHubProblems theProblems = new(TimeProvider.System);

    private EventHubCheckpointer checkpointer(CheckpointMode mode, int count = 100, TimeSpan? interval = null)
    {
        var checkpointer = new EventHubCheckpointer(theStore, new EventHubSubscription("ns", "orders", "group"), "me",
            mode, count, interval ?? 1.Hours(), NullLogger.Instance, theProblems);
        checkpointer.PartitionAssigned("0");
        return checkpointer;
    }

    // Sequence numbers with gaps, because nothing promises there are none
    private static EventHubDelivery[] track(EventHubCheckpointer checkpointer, params long[] sequenceNumbers)
    {
        var progress = checkpointer.ProgressFor("0")!;
        return sequenceNumbers.Select(x => progress.Track(EventHubsModelFactory.EventData(new BinaryData("x"),
            sequenceNumber: x, offsetString: "o" + x))).ToArray();
    }

    [Fact]
    public async Task never_passes_an_event_still_in_flight()
    {
        await using var checkpointer = this.checkpointer(CheckpointMode.PerMessage);
        var events = track(checkpointer, 10, 20, 30, 40);

        await checkpointer.FinishAsync(events[1]);
        await checkpointer.FinishAsync(events[2]);
        theStore.Saved.ShouldBeEmpty();

        await checkpointer.FinishAsync(events[0]);
        theStore.Saved.ShouldBe([30]);
        theStore.Offsets.ShouldBe(["o30"]);

        await checkpointer.FinishAsync(events[3]);
        theStore.Saved.ShouldBe([30, 40]);
    }

    [Fact]
    public async Task finishing_an_event_twice_counts_once()
    {
        await using var checkpointer = this.checkpointer(CheckpointMode.BatchCount, 2);
        var events = track(checkpointer, 1, 2);

        await checkpointer.FinishAsync(events[0]);
        await checkpointer.FinishAsync(events[0]);
        theStore.Saved.ShouldBeEmpty();

        await checkpointer.FinishAsync(events[1]);
        theStore.Saved.ShouldBe([2]);
    }

    [Fact]
    public async Task saves_after_every_count()
    {
        await using var checkpointer = this.checkpointer(CheckpointMode.BatchCount, 3);

        foreach (var delivery in track(checkpointer, 1, 2, 3, 4, 5, 6, 7)) await checkpointer.FinishAsync(delivery);

        theStore.Saved.ShouldBe([3, 6]);

        // The rest goes with the final save of a graceful stop
        await checkpointer.SaveAllAsync();
        await checkpointer.SaveAllAsync();
        theStore.Saved.ShouldBe([3, 6, 7]);
    }

    [Fact]
    public async Task saves_on_the_interval_only_when_there_is_progress()
    {
        await using var checkpointer = this.checkpointer(CheckpointMode.BatchInterval, interval: 20.Milliseconds());
        checkpointer.Start();
        var events = track(checkpointer, 1, 2);

        await checkpointer.FinishAsync(events[0]);
        await checkpointer.FinishAsync(events[1]);

        await theStore.WaitForAsync(2);
        var writes = theStore.Saved.Count;
        await Task.Delay(100, TestContext.Current.CancellationToken);
        theStore.Saved.Count.ShouldBe(writes);
    }

    [Fact]
    public async Task a_failed_save_is_made_up_for_by_the_next()
    {
        await using var checkpointer = this.checkpointer(CheckpointMode.PerMessage);
        var events = track(checkpointer, 1, 2);

        theStore.Failure = new IOException("storage is down");
        await checkpointer.FinishAsync(events[0]);
        theStore.Failure = null;
        theStore.Saved.ShouldBeEmpty();
        theProblems.Current.Single().ToString().ShouldBe("could not save the checkpoint of partition 0: storage is down");

        await checkpointer.SaveAllAsync();
        theStore.Saved.ShouldBe([1]);
        theProblems.Current.ShouldBeEmpty();
    }

    // A late write would move the new owner back
    [Fact]
    public async Task saves_nothing_for_a_partition_that_was_lost()
    {
        await using var checkpointer = this.checkpointer(CheckpointMode.PerMessage);
        var before = track(checkpointer, 1, 2);
        await checkpointer.FinishAsync(before[0]);

        checkpointer.PartitionLost("0");
        await checkpointer.FinishAsync(before[1]);
        theStore.Saved.ShouldBe([1]);

        // Back again, reading from its checkpoint. The first copy of event 2 still finishes before the second does
        checkpointer.PartitionAssigned("0");
        var after = track(checkpointer, 2, 3);
        await checkpointer.FinishAsync(before[1]);
        await checkpointer.FinishAsync(after[1]);
        theStore.Saved.ShouldBe([1]);

        await checkpointer.FinishAsync(after[0]);
        theStore.Saved.ShouldBe([1, 3]);
    }

    [Fact]
    public async Task saves_the_end_of_partitions_without_a_checkpoint()
    {
        theStore.Existing.Add("1");
        await using var checkpointer = this.checkpointer(CheckpointMode.BatchInterval);

        await checkpointer.SaveMissingStartingPositionsAsync(new ThreePartitions(), CancellationToken.None);

        theStore.Saved.Order().ShouldBe([-1, 102]);
        theStore.Offsets.Order().ShouldBe(["-1", "o102"]);
    }

    [Fact]
    public void derived_ids_are_stable_and_distinct()
    {
        var time = new DateTimeOffset(2026, 1, 2, 3, 4, 5, 678, TimeSpan.Zero);
        var identity = new EventHubRecordIdentity("eventhubs", "orders", "group");
        var id = identity.IdFor("1", 23, time);

        // Pinned. A different value would have retained inbox rows handled again after an upgrade
        id.ShouldBe(new Guid("bf4e9e35-c626-526a-8cf6-96e5e21e1f60"));
        id.ShouldBe(new EventHubRecordIdentity("eventhubs", "orders", "group").IdFor("1", 23, time));
        id.Version.ShouldBe(5);

        new[]
        {
            id,
            identity.IdFor("1", 24, time),

            // The same place in a hub that was deleted and created again
            identity.IdFor("1", 23, time.AddMilliseconds(1)),
            identity.IdFor("12", 3, time),
            identity.IdFor("2", 23, time),
            new EventHubRecordIdentity("eventhubs", "orders", "group2").IdFor("1", 23, time),
            new EventHubRecordIdentity("eventhubs", "ordersg", "roup").IdFor("1", 23, time),
            new EventHubRecordIdentity("other", "orders", "group").IdFor("1", 23, time)
        }.Distinct().Count().ShouldBe(8);
    }

    // Partition 0 is empty, and the others end at 101 and 102
    private class ThreePartitions : EventHubProducerClient
    {
        public override Task<string[]> GetPartitionIdsAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<string[]>(["0", "1", "2"]);
        }

        public override Task<PartitionProperties> GetPartitionPropertiesAsync(string partitionId,
            CancellationToken cancellationToken = default)
        {
            var isEmpty = partitionId == "0";
            var last = isEmpty ? -1 : 100 + long.Parse(partitionId);
            return Task.FromResult(EventHubsModelFactory.PartitionProperties("orders", partitionId, isEmpty, 0, last,
                isEmpty ? "-1" : "o" + last, DateTimeOffset.UtcNow));
        }
    }

    private class RecordingStore : CheckpointStore
    {
        private readonly object _lock = new();
        private readonly List<CheckpointPosition> _saved = [];

        public HashSet<string> Existing { get; } = [];
        public Exception? Failure { get; set; }

        public IReadOnlyList<long> Saved
        {
            get
            {
                lock (_lock) return _saved.Select(x => x.SequenceNumber).ToArray();
            }
        }

        public IReadOnlyList<string> Offsets
        {
            get
            {
                lock (_lock) return _saved.Select(x => x.OffsetString).ToArray();
            }
        }

        public async Task WaitForAsync(long sequenceNumber)
        {
            for (var i = 0; i < 500 && !Saved.Contains(sequenceNumber); i++) await Task.Delay(10);
            Saved.ShouldContain(sequenceNumber);
        }

        public override Task UpdateCheckpointAsync(string fullyQualifiedNamespace, string eventHubName,
            string consumerGroup, string partitionId, string clientIdentifier, CheckpointPosition startingPosition,
            CancellationToken cancellationToken)
        {
            if (Failure != null) return Task.FromException(Failure);
            lock (_lock) _saved.Add(startingPosition);
            return Task.CompletedTask;
        }

        public override Task<EventProcessorCheckpoint> GetCheckpointAsync(string fullyQualifiedNamespace,
            string eventHubName, string consumerGroup, string partitionId, CancellationToken cancellationToken)
        {
            return Task.FromResult(Existing.Contains(partitionId)
                ? new EventProcessorCheckpoint { PartitionId = partitionId, StartingPosition = EventPosition.Earliest }
                : null!);
        }

        public override Task<IEnumerable<EventProcessorPartitionOwnership>> ListOwnershipAsync(
            string fullyQualifiedNamespace, string eventHubName, string consumerGroup,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public override Task<IEnumerable<EventProcessorPartitionOwnership>> ClaimOwnershipAsync(
            IEnumerable<EventProcessorPartitionOwnership> desiredOwnership,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
