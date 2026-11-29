using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Xunit;

namespace CoreTests.Persistence.Durability;

/// <summary>
///     GH-6002. The stopping rules of the drain loop each message store's scheduled job poll runs. The stores'
///     own compliance tests show a burst drains in one poll; these pin when a poll stops short of that
/// </summary>
public class scheduled_message_drain_6002
{
    private const int BatchSize = 10;

    private static readonly Uri theQueue = "local://scheduled-drain".ToUri();

    private readonly DurabilitySettings theSettings = new()
    {
        RecoveryBatchSize = BatchSize,
        ScheduledJobPollingTime = 1.Hours(),
        ScheduledJobMaxBatchesPerPoll = 100
    };

    private readonly IWolverineRuntime theRuntime = Substitute.For<IWolverineRuntime>();
    private readonly IListenerCircuit theCircuit = Substitute.For<IListenerCircuit>();
    private int theBatchesTaken;

    public scheduled_message_drain_6002()
    {
        var queue = new LocalQueue("scheduled-drain") { BufferingLimits = new BufferingLimits(100, 50) };
        theCircuit.Endpoint.Returns(queue);
        theCircuit.Status.Returns(ListeningStatus.Accepting);
        theCircuit.QueueCount.Returns(0);
        theRuntime.Endpoints.FindListenerCircuit(theQueue).Returns(theCircuit);
    }

    // A store with `due` rows due, taking a batch at a time
    private Func<CancellationToken, Task<ScheduledBatch>> storeWith(int due, TimeSpan? eachBatchTakes = null)
    {
        var remaining = due;
        return async _ =>
        {
            theBatchesTaken++;
            if (eachBatchTakes.HasValue) await Task.Delay(eachBatchTakes.Value, TestContext.Current.CancellationToken);

            var count = Math.Min(BatchSize, remaining);
            remaining -= count;

            var promoted = Enumerable.Range(0, count).Select(_ =>
            {
                var envelope = ObjectMother.Envelope();
                envelope.Destination = theQueue;
                return envelope;
            }).ToList();

            return new ScheduledBatch(count, promoted);
        };
    }

    private Task drainAsync(Func<CancellationToken, Task<ScheduledBatch>> store)
    {
        return drainUntilCancelledAsync(store, TestContext.Current.CancellationToken);
    }

    private Task drainUntilCancelledAsync(Func<CancellationToken, Task<ScheduledBatch>> store,
        CancellationToken token)
    {
        return ScheduledMessageDrain.DrainAsync(theRuntime, theSettings, BatchSize, NullLogger.Instance, store, token);
    }

    [Fact]
    public async Task takes_batches_until_one_comes_back_short()
    {
        await drainAsync(storeWith(BatchSize * 4 + 3));

        // Four full batches, then the short one that says nothing is left
        theBatchesTaken.ShouldBe(5);
    }

    [Fact]
    public async Task an_exact_multiple_of_the_batch_size_takes_one_empty_batch_to_find_the_end()
    {
        await drainAsync(storeWith(BatchSize * 3));

        theBatchesTaken.ShouldBe(4);
    }

    [Fact]
    public async Task stops_at_the_max_batches_per_poll()
    {
        theSettings.ScheduledJobMaxBatchesPerPoll = 3;

        await drainAsync(storeWith(BatchSize * 10));

        theBatchesTaken.ShouldBe(3);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task one_or_less_is_one_batch_per_poll_as_before_7_0(int maxBatches)
    {
        theSettings.ScheduledJobMaxBatchesPerPoll = maxBatches;

        await drainAsync(storeWith(BatchSize * 10));

        theBatchesTaken.ShouldBe(1);
    }

    [Fact]
    public async Task stops_once_the_poll_has_run_for_the_scheduled_job_polling_time()
    {
        theSettings.ScheduledJobPollingTime = 100.Milliseconds();

        await drainAsync(storeWith(BatchSize * 100, eachBatchTakes: 60.Milliseconds()));

        // 60ms each against a 100ms budget: the second batch runs past it (or the first, on a slow box)
        theBatchesTaken.ShouldBeInRange(1, 2);
    }

    [Fact]
    public async Task stops_when_a_local_queue_it_fed_is_at_its_buffering_limit()
    {
        theCircuit.QueueCount.Returns(100);

        await drainAsync(storeWith(BatchSize * 10));

        theBatchesTaken.ShouldBe(1);
    }

    [Theory]
    [InlineData(ListeningStatus.TooBusy)]
    [InlineData(ListeningStatus.Stopped)]
    [InlineData(ListeningStatus.GloballyLatched)]
    [InlineData(ListeningStatus.Paused)]
    public async Task stops_when_a_local_queue_it_fed_is_not_accepting(ListeningStatus status)
    {
        theCircuit.Status.Returns(status);

        await drainAsync(storeWith(BatchSize * 10));

        theBatchesTaken.ShouldBe(1);
    }

    [Fact]
    public async Task keeps_going_while_the_local_queue_has_room()
    {
        theCircuit.QueueCount.Returns(99);

        await drainAsync(storeWith(BatchSize * 5 + 1));

        theBatchesTaken.ShouldBe(6);
    }

    [Fact]
    public async Task a_forwarded_destination_with_no_listener_on_this_node_does_not_stop_the_drain()
    {
        var external = "rabbitmq://queue/elsewhere".ToUri();
        var remaining = BatchSize * 3;
        Task<ScheduledBatch> forwarded(CancellationToken _)
        {
            theBatchesTaken++;
            var count = Math.Min(BatchSize, remaining);
            remaining -= count;
            var promoted = Enumerable.Range(0, count).Select(_ =>
            {
                var envelope = ObjectMother.Envelope();
                envelope.Destination = external;
                return envelope;
            }).ToList();
            return Task.FromResult(new ScheduledBatch(count, promoted));
        }

        theRuntime.Endpoints.FindListeningAgent(external).Returns((IListeningAgent?)null);

        await drainAsync(forwarded);

        theBatchesTaken.ShouldBe(4);
    }

    [Fact]
    public async Task a_batch_that_could_not_take_the_lock_ends_the_poll()
    {
        await drainAsync(_ =>
        {
            theBatchesTaken++;
            return Task.FromResult(ScheduledBatch.None);
        });

        theBatchesTaken.ShouldBe(1);
    }

    [Fact]
    public async Task a_full_batch_of_superseded_rows_that_promoted_nothing_still_goes_on()
    {
        // Partitioned inboxes discard superseded rows rather than promoting them, so a batch can read a full page
        // and promote none of it. There may still be due rows behind it
        var batches = new Queue<ScheduledBatch>([new ScheduledBatch(BatchSize, []), new ScheduledBatch(3, [])]);

        await drainAsync(_ =>
        {
            theBatchesTaken++;
            return Task.FromResult(batches.Dequeue());
        });

        theBatchesTaken.ShouldBe(2);
    }

    [Fact]
    public async Task stops_when_cancelled()
    {
        using var cancellation = new CancellationTokenSource();
        var store = storeWith(BatchSize * 10);

        await drainUntilCancelledAsync(async token =>
        {
            var batch = await store(token);
            if (theBatchesTaken == 2) await cancellation.CancelAsync();
            return batch;
        }, cancellation.Token);

        theBatchesTaken.ShouldBe(2);
    }
}
