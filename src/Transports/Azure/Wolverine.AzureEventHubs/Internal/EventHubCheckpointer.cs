using System.Collections.Concurrent;
using Azure.Messaging.EventHubs.Primitives;
using Azure.Messaging.EventHubs.Producer;
using Azure.Messaging.EventHubs.Processor;
using Microsoft.Extensions.Logging;

namespace Wolverine.AzureEventHubs.Internal;

/// <summary>
/// The group of consumers a checkpoint belongs to
/// </summary>
internal record EventHubSubscription(string FullyQualifiedNamespace, string HubName, string ConsumerGroup);

/// <summary>
/// Saves how far a listener has got in each partition it owns
/// </summary>
internal sealed class EventHubCheckpointer : IAsyncDisposable
{
    private const int MaximumParallelPartitions = 10;

    private readonly CheckpointStore _store;
    private readonly EventHubSubscription _subscription;
    private readonly string _clientIdentifier;
    private readonly CheckpointMode _mode;
    private readonly int _batchCount;
    private readonly TimeSpan _interval;
    private readonly ILogger _logger;
    private readonly EventHubProblems _problems;

    private readonly ConcurrentDictionary<string, PartitionProgress> _partitions = new();

    // Where each partition ended when this listener started. Kept until the partition has a checkpoint
    private readonly ConcurrentDictionary<string, CheckpointPosition> _startingPositions = new();
    private readonly CancellationTokenSource _cancellation = new();
    private Task _timer = Task.CompletedTask;

    public EventHubCheckpointer(CheckpointStore store, EventHubSubscription subscription, string clientIdentifier,
        CheckpointMode mode, int batchCount, TimeSpan interval, ILogger logger, EventHubProblems problems)
    {
        _store = store;
        _subscription = subscription;
        _clientIdentifier = clientIdentifier;
        _mode = mode;
        _batchCount = batchCount;
        _interval = interval;
        _logger = logger;
        _problems = problems;
    }

    /// <summary>
    /// Starts the timer. In <see cref="CheckpointMode.BatchInterval" /> it saves whatever advanced. In the other modes
    /// it only repeats a save that failed, so a partition that went quiet after the failure is not left behind
    /// </summary>
    public void Start()
    {
        _timer = Task.Run(saveOnIntervalAsync);
    }

    /// <summary>
    /// Remembers where each partition ends now, for a listener that begins at the latest event. Nothing is saved yet:
    /// see <see cref="SaveStartingPositionIfMissingAsync" />
    /// </summary>
    public async Task ReadStartingPositionsAsync(EventHubProducerClient client, CancellationToken token)
    {
        var partitionIds = await client.GetPartitionIdsAsync(token);

        await Parallel.ForEachAsync(partitionIds,
            new ParallelOptions { MaxDegreeOfParallelism = MaximumParallelPartitions, CancellationToken = token },
            async (partitionId, t) =>
            {
                // An empty partition reports -1 for both, which reads back as the beginning
                var partition = await client.GetPartitionPropertiesAsync(partitionId, t);
                _startingPositions[partitionId] =
                    new CheckpointPosition(partition.LastEnqueuedOffsetString, partition.LastEnqueuedSequenceNumber);
            });
    }

    /// <summary>
    /// Saves where the partition ended at startup as its first checkpoint, when it has none. A listener that begins at
    /// the latest event then misses nothing: neither what arrives before the SDK opens the partition, which on Azure can
    /// be seconds after the start, nor what arrives in a partition that stayed empty until this application went down.
    ///
    /// <para>Call this once the node owns the partition and before anything is read from it. Only the owner writes, so a
    /// node that starts later cannot move the checkpoint past events the owner is still handling. Throws when the
    /// position cannot be saved: reading on would begin at the first event the partition holds.</para>
    /// </summary>
    public async Task SaveStartingPositionIfMissingAsync(string partitionId, CancellationToken token)
    {
        if (!_startingPositions.TryGetValue(partitionId, out var position)) return;

        var existing = await _store.GetCheckpointAsync(_subscription.FullyQualifiedNamespace, _subscription.HubName,
            _subscription.ConsumerGroup, partitionId, token);
        if (existing == null) await writeAsync(partitionId, position, token);

        // From here on the checkpoint in the store is what counts
        _startingPositions.TryRemove(partitionId, out _);
    }

    public void PartitionAssigned(string partitionId)
    {
        _partitions.AddOrUpdate(partitionId, id => new PartitionProgress(id), (id, previous) =>
        {
            previous.Release();
            return new PartitionProgress(id);
        });
    }

    public void PartitionLost(string partitionId)
    {
        if (_partitions.TryRemove(partitionId, out var progress)) progress.Release();
    }

    public IEnumerable<string> PartitionIds => _partitions.Keys;

    public PartitionProgress? ProgressFor(string partitionId)
    {
        return _partitions.GetValueOrDefault(partitionId);
    }

    public async ValueTask FinishAsync(EventHubDelivery delivery)
    {
        var progress = delivery.Progress;
        if (!progress.Finish(delivery)) return;

        if (_mode == CheckpointMode.PerMessage ||
            (_mode == CheckpointMode.BatchCount && progress.FinishedSinceSave >= _batchCount))
        {
            await saveAsync(progress);
        }
    }

    public Task SaveAllAsync() => saveAsync(_partitions.Values);

    private Task saveAsync(IEnumerable<PartitionProgress> partitions)
    {
        return Parallel.ForEachAsync(partitions,
            new ParallelOptions { MaxDegreeOfParallelism = MaximumParallelPartitions },
            async (progress, _) => await saveAsync(progress));
    }

    private async Task saveOnIntervalAsync()
    {
        using var timer = new PeriodicTimer(_interval);
        try
        {
            while (await timer.WaitForNextTickAsync(_cancellation.Token))
            {
                if (_mode == CheckpointMode.BatchInterval)
                {
                    await SaveAllAsync();
                }
                else
                {
                    await saveAsync(_partitions.Values.Where(x => x.SaveFailed));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped
        }
    }

    // Never throws. A position that could not be saved is still unsaved, so the next attempt includes it
    private async Task saveAsync(PartitionProgress progress)
    {
        try
        {
            await progress.Writing.WaitAsync(_cancellation.Token);
            try
            {
                // Read after the wait, so a write that queued behind others covers what they did not
                if (!progress.TryGetUnsaved(out var position)) return;

                await writeAsync(progress.PartitionId, position, _cancellation.Token);
                progress.MarkSaved(position);
                _problems.Succeeded(EventHubActivity.SaveCheckpoint, progress.PartitionId);
            }
            finally
            {
                progress.Writing.Release();
            }
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
            // Stopped
        }
        catch (Exception e)
        {
            progress.MarkSaveFailed();
            _problems.Failed(EventHubActivity.SaveCheckpoint, progress.PartitionId, e);
            _logger.LogWarning(e,
                "Could not save the checkpoint of partition {PartitionId} of event hub {HubName} for consumer group {ConsumerGroup}",
                progress.PartitionId, _subscription.HubName, _subscription.ConsumerGroup);
        }
    }

    private Task writeAsync(string partitionId, CheckpointPosition position, CancellationToken token)
    {
        return _store.UpdateCheckpointAsync(_subscription.FullyQualifiedNamespace, _subscription.HubName,
            _subscription.ConsumerGroup, partitionId, _clientIdentifier, position, token);
    }

    /// <summary>
    /// Saves nothing itself. Call <see cref="SaveAllAsync" /> first, while the partitions are still owned
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        foreach (var partitionId in _partitions.Keys) PartitionLost(partitionId);

        await _cancellation.CancelAsync();
#pragma warning disable VSTHRD003 // this checkpointer started the timer loop, and joining it is the point
        await _timer;
#pragma warning restore VSTHRD003
    }
}
