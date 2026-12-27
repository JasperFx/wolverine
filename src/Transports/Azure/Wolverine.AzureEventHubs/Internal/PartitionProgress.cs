using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Processor;

namespace Wolverine.AzureEventHubs.Internal;

/// <summary>
/// One event handed to the receiver, and the partition assignment it was read under
/// </summary>
internal sealed class EventHubDelivery(PartitionProgress progress, CheckpointPosition position, CheckpointPosition? previous)
{
    public PartitionProgress Progress { get; } = progress;
    public CheckpointPosition Position { get; } = position;

    /// <summary>
    /// The event read just before this one under the same assignment. While this is the oldest unfinished event, that
    /// is the position to save
    /// </summary>
    public CheckpointPosition? Previous { get; } = previous;

    // Guarded by the progress's lock
    public bool IsFinished { get; set; }
    public LinkedListNode<EventHubDelivery>? Unfinished { get; set; }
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

    // Only the events still in flight, in the order they were read. A finished one is let go at once, so an event that
    // stays unfinished for long holds on to nothing that came after it
    private readonly LinkedList<EventHubDelivery> _unfinished = new();

    private CheckpointPosition? _lastTracked;
    private CheckpointPosition? _finished;
    private CheckpointPosition? _saved;
    private int _finishedSinceSave;
    private bool _saveFailed;
    private bool _released;

    public string PartitionId { get; } = partitionId;

    /// <summary>
    /// Held while a checkpoint is written, so writes for one partition cannot overtake each other
    /// </summary>
    public SemaphoreSlim Writing { get; } = new(1, 1);

    /// <summary>
    /// True once this node no longer owns the partition under this assignment
    /// </summary>
    public bool IsReleased
    {
        get
        {
            lock (_lock) return _released;
        }
    }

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

    /// <summary>
    /// How many events are still in flight
    /// </summary>
    public int UnfinishedCount
    {
        get
        {
            lock (_lock) return _unfinished.Count;
        }
    }

    /// <summary>
    /// True while the last attempt to save this partition's position failed
    /// </summary>
    public bool SaveFailed
    {
        get
        {
            lock (_lock) return _saveFailed;
        }
    }

    public EventHubDelivery Track(EventData data)
    {
        var position = CheckpointPosition.FromEvent(data);
        lock (_lock)
        {
            var delivery = new EventHubDelivery(this, position, _lastTracked);
            delivery.Unfinished = _unfinished.AddLast(delivery);
            _lastTracked = position;
            return delivery;
        }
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

            var node = delivery.Unfinished!;
            var wasOldest = node == _unfinished.First;
            _unfinished.Remove(node);
            delivery.Unfinished = null;
            if (!wasOldest) return false;

            // Everything read before the oldest unfinished event is finished
            _finished = _unfinished.First is { } oldest ? oldest.Value.Previous : _lastTracked;
            return true;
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
        lock (_lock)
        {
            _saved = position;
            _saveFailed = false;
        }
    }

    public void MarkSaveFailed()
    {
        lock (_lock) _saveFailed = true;
    }

    /// <summary>
    /// This node no longer owns the partition, so nothing more may be saved: it could move the new owner back
    /// </summary>
    public void Release()
    {
        lock (_lock)
        {
            _released = true;
            _unfinished.Clear();
        }
    }
}
