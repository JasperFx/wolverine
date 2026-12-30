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
    private readonly SemaphoreSlim _room;
    private readonly object _lock = new();
    private ImHashMap<Type, int> _batchSizes = ImHashMap<Type, int>.Empty;
    private int _totalBatchSize;
    private int _maximum;
    private int _waiting;

    public BatchMemberLimit(BufferingLimits limits)
    {
        _maximum = Math.Max(1, limits.Maximum);
        _room = new SemaphoreSlim(_maximum);
    }

    /// <summary>
    /// The listener's <see cref="BufferingLimits.Maximum"/>, or the batch sizes of everything it batches together if that
    /// is more. With less room than that, messages of one type could keep a batch of another from ever filling up
    /// </summary>
    public int Maximum => Volatile.Read(ref _maximum);

    /// <summary>Messages in front of a batch right now, waiting for room</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    /// <summary>Messages inside a batch, from entering it until the batch is finished</summary>
    public int Held => Maximum - _room.CurrentCount;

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

#pragma warning disable VSTHRD103 // with a timeout of 0 it never blocks, and WaitAsync() would allocate for each message
        if (_room.Wait(0))
#pragma warning restore VSTHRD103
        {
            envelope.BatchPlace = this;
            return ValueTask.FromResult(true);
        }

        return waitForRoomAsync(envelope, stopping, shutdown);
    }

    private async ValueTask<bool> waitForRoomAsync(Envelope envelope, CancellationToken stopping,
        CancellationToken shutdown)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(stopping, shutdown);

        Interlocked.Increment(ref _waiting);
        try
        {
            await _room.WaitAsync(ending.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }

        envelope.BatchPlace = this;
        return true;
    }

    internal void Release() => _room.Release();

    private void countBatchSize(BatchingOptions batch)
    {
        lock (_lock)
        {
            if (_batchSizes.TryFind(batch.ElementType, out _)) return;

            _batchSizes = _batchSizes.AddOrUpdate(batch.ElementType, batch.BatchSize);
            _totalBatchSize += batch.BatchSize;

            var missing = _totalBatchSize - _maximum;
            if (missing <= 0) return;

            Volatile.Write(ref _maximum, _totalBatchSize);
            _room.Release(missing);
        }
    }
}
