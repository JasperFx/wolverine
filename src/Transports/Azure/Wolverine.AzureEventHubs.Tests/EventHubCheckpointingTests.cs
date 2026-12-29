using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Consumer;
using Azure.Messaging.EventHubs.Primitives;
using Azure.Messaging.EventHubs.Processor;
using Azure.Messaging.EventHubs.Producer;
using Bobcat;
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
        (await SpecAssert.ContinuallyAsync("theStore.Saved.Count", () => theStore.Saved.Count, writes, 100.Milliseconds(),
                cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("theStore.Saved.Count stays writes for 100.Milliseconds()");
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

    // An event that stays unfinished, such as one that cannot be dead lettered, must not hold on to all that follow
    [Fact]
    public async Task finished_events_behind_an_unfinished_one_are_not_kept()
    {
        await using var checkpointer = this.checkpointer(CheckpointMode.PerMessage);
        var events = track(checkpointer, Enumerable.Range(1, 1000).Select(x => (long)x).ToArray());

        foreach (var delivery in events.Skip(1)) await checkpointer.FinishAsync(delivery);
        checkpointer.ProgressFor("0")!.UnfinishedCount.ShouldBe(1);
        theStore.Saved.ShouldBeEmpty();

        await checkpointer.FinishAsync(events[0]);
        checkpointer.ProgressFor("0")!.UnfinishedCount.ShouldBe(0);
        theStore.Saved.ShouldBe([1000]);
    }

    [Fact]
    public async Task the_checkpoint_stops_before_the_oldest_unfinished_event()
    {
        await using var checkpointer = this.checkpointer(CheckpointMode.PerMessage);
        var events = track(checkpointer, 10, 20, 30, 40, 50);

        await checkpointer.FinishAsync(events[2]);
        theStore.Saved.ShouldBeEmpty();

        await checkpointer.FinishAsync(events[0]);
        theStore.Saved.ShouldBe([10]);

        await checkpointer.FinishAsync(events[4]);
        theStore.Saved.ShouldBe([10]);

        await checkpointer.FinishAsync(events[1]);
        theStore.Saved.ShouldBe([10, 30]);

        await checkpointer.FinishAsync(events[3]);
        theStore.Saved.ShouldBe([10, 30, 50]);

        // What is read next continues from there
        var later = track(checkpointer, 60, 70);
        await checkpointer.FinishAsync(later[1]);
        theStore.Saved.ShouldBe([10, 30, 50]);
        await checkpointer.FinishAsync(later[0]);
        theStore.Saved.ShouldBe([10, 30, 50, 70]);
    }

    // The partition may be quiet by the time storage is back
    [Theory]
    [InlineData(CheckpointMode.PerMessage)]
    [InlineData(CheckpointMode.BatchCount)]
    public async Task a_failed_save_is_repeated_without_another_event(CheckpointMode mode)
    {
        await using var checkpointer = this.checkpointer(mode, 1, 20.Milliseconds());
        checkpointer.Start();
        var events = track(checkpointer, 1);

        theStore.Failure = new IOException("storage is down");
        await checkpointer.FinishAsync(events[0]);
        theStore.Saved.ShouldBeEmpty();
        theProblems.Current.ShouldHaveSingleItem();
        theStore.Failure = null;

        await theStore.WaitForAsync(1);
        for (var i = 0; i < 500 && theProblems.Current.Any(); i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        theProblems.Current.ShouldBeEmpty();

        // And only until it worked
        (await SpecAssert.ContinuallyAsync(() => theStore.Saved.SequenceEqual(new long[] { 1 }), 100.Milliseconds(),
                cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("theStore.Saved stays [1] for 100.Milliseconds()");
    }

    [Fact]
    public async Task the_timer_saves_nothing_ahead_of_the_count()
    {
        await using var checkpointer = this.checkpointer(CheckpointMode.BatchCount, 3, 20.Milliseconds());
        checkpointer.Start();

        foreach (var delivery in track(checkpointer, 1, 2)) await checkpointer.FinishAsync(delivery);

        (await SpecAssert.ContinuallyAsync(() => !theStore.Saved.Any(), 150.Milliseconds(),
                cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("theStore.Saved stays empty for 150.Milliseconds()");
    }

    [Fact]
    public async Task the_end_at_startup_is_the_first_checkpoint_of_a_partition_that_has_none()
    {
        theStore.Existing.Add("1");
        await using var checkpointer = this.checkpointer(CheckpointMode.BatchInterval);

        // Nothing is saved for a partition this node does not own
        await checkpointer.ReadStartingPositionsAsync(new ThreePartitions(), CancellationToken.None);
        theStore.Saved.ShouldBeEmpty();

        // Partition 3 was added to the hub after the start
        foreach (var partitionId in new[] { "0", "1", "2", "3" })
        {
            await checkpointer.SaveStartingPositionIfMissingAsync(partitionId, CancellationToken.None);
        }

        theStore.Saved.ShouldBe([-1, 102]);
        theStore.Offsets.ShouldBe(["-1", "o102"]);

        // Assigned again later, when its checkpoint may be gone for whatever reason
        theStore.Existing.Clear();
        await checkpointer.SaveStartingPositionIfMissingAsync("2", CancellationToken.None);
        theStore.Saved.ShouldBe([-1, 102]);
    }

    // When every starting node saved the end it saw, the later one could pass events the owner had not finished yet
    [Fact]
    public async Task a_node_that_starts_later_does_not_move_the_checkpoint_of_the_owner()
    {
        await using var first = checkpointer(CheckpointMode.PerMessage);
        await using var second = checkpointer(CheckpointMode.PerMessage);

        await first.ReadStartingPositionsAsync(new ThreePartitions(), CancellationToken.None);
        await second.ReadStartingPositionsAsync(new ThreePartitions { Arrived = 50 }, CancellationToken.None);

        await first.SaveStartingPositionIfMissingAsync("2", CancellationToken.None);
        theStore.Saved.ShouldBe([102]);

        // Even when the partition moves to it
        await second.SaveStartingPositionIfMissingAsync("2", CancellationToken.None);
        theStore.Saved.ShouldBe([102]);
    }

    // Reading on regardless would begin at the first event the partition holds
    [Fact]
    public async Task a_starting_position_that_cannot_be_saved_fails_the_assignment_and_is_tried_again()
    {
        await using var checkpointer = this.checkpointer(CheckpointMode.BatchInterval);
        await checkpointer.ReadStartingPositionsAsync(new ThreePartitions(), CancellationToken.None);

        theStore.Failure = new IOException("storage is down");
        await Should.ThrowAsync<IOException>(() =>
            checkpointer.SaveStartingPositionIfMissingAsync("2", CancellationToken.None));
        theStore.Failure = null;

        await checkpointer.SaveStartingPositionIfMissingAsync("2", CancellationToken.None);
        theStore.Saved.ShouldBe([102]);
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
        /// <summary>
        /// How many events have arrived in each partition that is not empty since
        /// </summary>
        public long Arrived { get; init; }

        public override Task<string[]> GetPartitionIdsAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<string[]>(["0", "1", "2"]);
        }

        public override Task<PartitionProperties> GetPartitionPropertiesAsync(string partitionId,
            CancellationToken cancellationToken = default)
        {
            var isEmpty = partitionId == "0";
            var last = isEmpty ? -1 : 100 + long.Parse(partitionId) + Arrived;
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
            lock (_lock)
            {
                _saved.Add(startingPosition);
                Existing.Add(partitionId);
            }

            return Task.CompletedTask;
        }

        public override Task<EventProcessorCheckpoint> GetCheckpointAsync(string fullyQualifiedNamespace,
            string eventHubName, string consumerGroup, string partitionId, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                return Task.FromResult(Existing.Contains(partitionId)
                    ? new EventProcessorCheckpoint { PartitionId = partitionId, StartingPosition = EventPosition.Earliest }
                    : null!);
            }
        }

        public override Task<IEnumerable<EventProcessorPartitionOwnership>> ListOwnershipAsync(
            string fullyQualifiedNamespace, string eventHubName, string consumerGroup,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public override Task<IEnumerable<EventProcessorPartitionOwnership>> ClaimOwnershipAsync(
            IEnumerable<EventProcessorPartitionOwnership> desiredOwnership,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
