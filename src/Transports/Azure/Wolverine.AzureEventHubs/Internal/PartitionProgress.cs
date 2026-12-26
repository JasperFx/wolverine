using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Processor;

namespace Wolverine.AzureEventHubs.Internal;

/// <summary>
/// One event handed to the receiver, and the partition assignment it was read under
/// </summary>
internal sealed class EventHubDelivery(PartitionProgress progress, CheckpointPosition position)
{
    public PartitionProgress Progress { get; } = progress;
    public CheckpointPosition Position { get; } = position;

    // Guarded by the progress's lock
    public bool IsFinished { get; set; }
}

/// <summary>
/// How far one assignment of a partition has got. The position to save is the last event before the first one still in
/// flight, whatever order the handlers finish in.
///
/// <para>A partition that is lost and assigned again gets a new instance. Each delivery belongs to the instance it was read
/// under, so a handler that finishes late can only reach an assignment that is already released.</para>
/// </summary>
internal sealed class PartitionProgress(string partitionId)
{
    private readonly object _lock = new();

    // In the order they were read. Finished ones leave from the front only
    private readonly Queue<EventHubDelivery> _deliveries = new();

    private CheckpointPosition? _finished;
    private CheckpointPosition? _saved;
    private int _finishedSinceSave;
    private bool _released;

    public string PartitionId { get; } = partitionId;

    /// <summary>
    /// Held while a checkpoint is written, so writes for one partition cannot overtake each other
    /// </summary>
    public SemaphoreSlim Writing { get; } = new(1, 1);

    /// <summary>
    /// How many events have finished since the position to save was last taken
    /// </summary>
    public int FinishedSinceSave
    {
        get
        {
            lock (_lock) return _finishedSinceSave;
        }
    }

    public EventHubDelivery Track(EventData data)
    {
        var delivery = new EventHubDelivery(this, CheckpointPosition.FromEvent(data));
        lock (_lock) _deliveries.Enqueue(delivery);
        return delivery;
    }

    /// <summary>
    /// Returns true when this moved the position to save
    /// </summary>
    public bool Finish(EventHubDelivery delivery)
    {
        lock (_lock)
        {
            if (_released || delivery.IsFinished) return false;

            delivery.IsFinished = true;
            _finishedSinceSave++;

            var advanced = false;
            while (_deliveries.TryPeek(out var first) && first.IsFinished)
            {
                _finished = first.Position;
                _deliveries.Dequeue();
                advanced = true;
            }

            return advanced;
        }
    }

    /// <summary>
    /// Takes the position to save, and starts counting finished events afresh
    /// </summary>
    public bool TryGetUnsaved(out CheckpointPosition position)
    {
        lock (_lock)
        {
            _finishedSinceSave = 0;
            position = _finished.GetValueOrDefault();
            return !_released && _finished.HasValue && _finished != _saved;
        }
    }

    public void MarkSaved(CheckpointPosition position)
    {
        lock (_lock) _saved = position;
    }

    /// <summary>
    /// This node no longer owns the partition, so nothing more may be saved: it could move the new owner back
    /// </summary>
    public void Release()
    {
        lock (_lock)
        {
            _released = true;
            _deliveries.Clear();
        }
    }
}
