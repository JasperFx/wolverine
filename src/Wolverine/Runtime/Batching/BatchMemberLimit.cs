using ImTools;
using Wolverine.Configuration;
using Wolverine.Transports;

namespace Wolverine.Runtime.Batching;

/// <summary>
/// GH-7118. How many messages one listener may have waiting in batches, by its <see cref="BufferingLimits"/>. Only for the
/// modes that settle a delivery after handling it (NativeAck and Inline), and for a transport without back pressure
/// (SignalR), see <see cref="Endpoint.LimitsMessagesInBatches"/>. In those modes a batched message is acknowledged as it
/// enters its batch, so the broker's own limit on unsettled deliveries does not see it, and the batches could grow until
/// the memory was full. When the listener has its share, the next message waits in front of its batch, unacknowledged,
/// until a batch is finished, and the broker's limit does the rest.
/// </summary>
/// <remarks>
/// Owned by the endpoint, so the places stay counted when its listener or receiver is rebuilt.
/// </remarks>
internal sealed class BatchMemberLimit
{
    private readonly Endpoint _endpoint;
    private readonly object _lock = new();

    // GH-7130: a queue of its own instead of a SemaphoreSlim, which cannot take places away. Nobody waits here while
    // there is room
    private readonly LinkedList<TaskCompletionSource<bool>> _queue = new();
    private ImHashMap<Type, int> _batchSizes = ImHashMap<Type, int>.Empty;
    private int _totalBatchSize;
    private int _maximum;
    private int _held;

    public BatchMemberLimit(Endpoint endpoint)
    {
        _endpoint = endpoint;
        _maximum = Math.Max(1, endpoint.BufferingLimits.Maximum);
    }

    /// <summary>
    /// The listener's <see cref="BufferingLimits.Maximum"/>, or the batch sizes of everything it batches together if that
    /// is more. With less room than that, messages of one type could keep a batch of another from ever filling up
    /// </summary>
    public int Maximum => Volatile.Read(ref _maximum);

    /// <summary>Messages in front of a batch right now, waiting for room</summary>
    public int Waiting
    {
        get
        {
            lock (_lock) return _queue.Count;
        }
    }

    /// <summary>
    /// Messages inside a batch, from entering it until the batch is finished. More than <see cref="Maximum"/> for a while
    /// after the limit was lowered
    /// </summary>
    public int Held => Volatile.Read(ref _held);

    /// <summary>
    /// Take a place for this message, waiting for one if need be. False if <paramref name="stopping"/> or
    /// <paramref name="shutdown"/> ended the wait: the message then has no place and must go back to its broker
    /// </summary>
    public ValueTask<bool> TryEnterAsync(Envelope envelope, BatchingOptions batch, CancellationToken stopping,
        CancellationToken shutdown)
    {
        // A message that runs again already has its place
        if (envelope.BatchPlace != null) return ValueTask.FromResult(true);

        if (!_batchSizes.TryFind(batch.ElementType, out _)) countBatchSize(batch);

        LinkedListNode<TaskCompletionSource<bool>> waiting;
        lock (_lock)
        {
            if (_held < _maximum)
            {
                _held++;
                envelope.BatchPlace = this;
                return ValueTask.FromResult(true);
            }

            waiting = _queue.AddLast(
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        return waitForRoomAsync(envelope, waiting, stopping, shutdown);
    }

    private async ValueTask<bool> waitForRoomAsync(Envelope envelope,
        LinkedListNode<TaskCompletionSource<bool>> waiting, CancellationToken stopping, CancellationToken shutdown)
    {
        await using var stopped = stopping.Register(() => giveUp(waiting)).ConfigureAwait(false);
        await using var shutDown = shutdown.Register(() => giveUp(waiting)).ConfigureAwait(false);

        if (!await waiting.Value.Task.ConfigureAwait(false)) return false;

        envelope.BatchPlace = this;
        return true;
    }

    private void giveUp(LinkedListNode<TaskCompletionSource<bool>> waiting)
    {
        lock (_lock)
        {
            // It has just been given a place, or gave up already
            if (waiting.List == null) return;

            _queue.Remove(waiting);
            waiting.Value.SetResult(false);
        }
    }

    internal void Release()
    {
        lock (_lock)
        {
            _held--;
            letIn();
        }
    }

    /// <summary>
    /// GH-7130. Follow the endpoint's current <see cref="BufferingLimits"/>. A higher limit lets waiting messages in at
    /// once. With a lower one the messages in batches keep their places, and the next ones wait until enough are finished
    /// </summary>
    internal void Refresh()
    {
        lock (_lock) resize();
    }

    // Reads the limits under the lock, so that of two changes at once the last one counts
    private void resize()
    {
        Volatile.Write(ref _maximum, Math.Max(Math.Max(1, _endpoint.BufferingLimits.Maximum), _totalBatchSize));
        letIn();
    }

    private void letIn()
    {
        while (_held < _maximum && _queue.First is { } next)
        {
            _queue.RemoveFirst();
            _held++;
            next.Value.SetResult(true);
        }
    }

    private void countBatchSize(BatchingOptions batch)
    {
        lock (_lock)
        {
            if (_batchSizes.TryFind(batch.ElementType, out _)) return;

            _batchSizes = _batchSizes.AddOrUpdate(batch.ElementType, batch.BatchSize);
            _totalBatchSize += batch.BatchSize;
            resize();
        }
    }
}
