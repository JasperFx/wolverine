using System.Collections.Concurrent;
using System.Diagnostics;
using Dekaf;
using Dekaf.Consumer;
using Microsoft.Extensions.Logging;

namespace Wolverine.Kafka.Internals;

/// <summary>
/// Encapsulates the offset-commit strategy for a single Kafka consumer (GH-3150). Commits the
/// *specific* TopicPartitionOffset of each completed message (never the consumer's global position)
/// and respects the user's OffsetCommitMode/EnableAutoOffsetStore configuration.
///
/// All three manual strategies (PerMessage, Store, Batch) route through a per-partition
/// <see cref="OffsetWatermark"/> so that under concurrent, out-of-order handler completion the
/// committed/stored position can never move past an offset that is still in flight (GH-3161). The
/// watermark is seeded by <see cref="Track"/> at consume time (offsets arrive in order per partition)
/// and advanced as each message finishes; the committable position is the lowest still-in-flight
/// delivered offset, or the high-water consumed offset + 1 when nothing is in flight, which also
/// tolerates the offset gaps a compacted or transactional (read_committed) topic produces.
///
/// Handlers only queue their completions through <see cref="Complete"/>. The consume loop applies them and
/// commits or stores offsets in <see cref="CommitCompletedAsync"/>, so handler threads never call the consumer.
/// Revocations arrive on Dekaf's rebalance task; they apply the queue themselves and share one commit gate with
/// the loop, so an offset is never taken by one and committed after the other has handed the partition off.
/// </summary>
internal sealed class KafkaOffsetCommitter
{
    internal enum Strategy
    {
        /// User opted into Kafka's own auto-commit; Wolverine issues no offset calls.
        Automatic,

        /// Store each completed offset; Kafka's background committer flushes it.
        Store,

        /// Commit completed offsets on every pass of the consume loop.
        PerMessage,

        /// Commit the contiguous watermark after N messages / T elapsed.
        Batch,

        /// Persist the contiguous watermark to an IKafkaOffsetStore; no broker offset calls (GH-3478).
        Database
    }

    private readonly IKafkaConsumer<string, byte[]> _consumer;
    private readonly ILogger _logger;
    private readonly CommitMode _mode;
    private readonly int _batchCount;
    private readonly TimeSpan _batchInterval;
    private readonly Strategy _strategy;
    private readonly IKafkaOffsetStore? _offsetStore;
    private readonly KafkaOffsetStoreKey? _offsetStoreKey;

    // GH-3478. Assigned partitions whose stored position could not be loaded yet. They stay paused while a
    // background retry loads and seeks them, rather than consuming from the broker position this mode never
    // commits to. The generation tells a retry apart from a later assignment of the same partition.
    private readonly Dictionary<TopicPartition, int> _pendingOffsetLoads = new();
    private int _offsetLoadGeneration;
    private CancellationTokenSource? _offsetLoadRetryCancellation;
    private Task? _offsetLoadRetryTask;

    /// <summary>GH-3478. First retry delay for a failed stored-offset load; doubles up to 30 seconds.</summary>
    internal TimeSpan OffsetLoadRetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    // Completed offsets, queued by handler threads until the loop or a revocation applies them
    private readonly ConcurrentQueue<TopicPartitionOffset> _completed = new();

    // Held from taking a committable offset until its commit or store returns
    private readonly SemaphoreSlim _commitGate = new(1, 1);

    private readonly object _lock = new();
    private readonly Dictionary<TopicPartition, OffsetWatermark> _watermarks = new();

    // Partitions taken away by a rebalance, until this consumer is delivered one of their records again. A completion
    // that lands in between is not committed: the partition's new owner reads from the committed position, and a
    // late commit could move it.
    private readonly HashSet<TopicPartition> _revoked = new();
    private int _sinceLastCommit;
    private long _lastCommitTimestamp;

    /// <summary>
    /// GH-6228. The longest a revocation waits for the records still running on the partitions it takes away. Dekaf
    /// sends no heartbeat until the revocation callback returns, so the wait has to stay well inside the broker's
    /// <c>group.consumer.session.timeout.ms</c> (45 seconds by default), or the member is fenced and loses every
    /// partition rather than the revoked ones.
    /// </summary>
    internal static readonly TimeSpan MaximumRevocationWait = TimeSpan.FromSeconds(30);

    // GH-6228. How long a revocation waits for in-flight records of the revoked partitions. Zero waits for nothing
    private readonly TimeSpan _revocationWait;

    // GH-6228. Set while a revocation waits for in-flight records; a completion completes it. Null otherwise, so the
    // completion hot path pays one volatile read
    private TaskCompletionSource? _revocationSignal;

    // GH-6228. Set once the consumer closes: a revocation then waits for nothing, since the listener's own drain has
    // already had its chance and a record still running is redelivered by the group
    private volatile bool _closing;

    public KafkaOffsetCommitter(IKafkaConsumer<string, byte[]> consumer, KafkaConsumerOptions config, CommitMode mode,
        int batchCount, TimeSpan batchInterval, ILogger logger, TimeSpan revocationWait = default,
        IKafkaOffsetStore? offsetStore = null, KafkaOffsetStoreKey? offsetStoreKey = null)
    {
        _consumer = consumer;
        _logger = logger;
        _mode = mode;
        _batchCount = batchCount < 1 ? 1 : batchCount;
        _batchInterval = batchInterval;
        _strategy = ResolveStrategy(config, mode);
        _offsetStore = offsetStore;
        _offsetStoreKey = offsetStoreKey ??
                          (config.GroupId == null ? null : new KafkaOffsetStoreKey("kafka", null, config.GroupId));

        if (_strategy == Strategy.Database)
        {
            // GH-3478: database-held offsets are keyed by consumer group and need somewhere to live.
            // Fail at listener build rather than consuming with progress silently going nowhere.
            if (_offsetStore == null)
            {
                throw new InvalidOperationException(
                    "CommitMode.Database requires an IKafkaOffsetStore. Register one in the service collection " +
                    "or pass it to CommitOffsetsToDatabase(store) on the listener configuration.");
            }

            if (_offsetStoreKey == null || string.IsNullOrEmpty(_offsetStoreKey.GroupId))
            {
                throw new InvalidOperationException(
                    "CommitMode.Database requires a consumer GroupId: stored offsets are keyed by consumer group.");
            }
        }
        _lastCommitTimestamp = Stopwatch.GetTimestamp();
        _revocationWait = revocationWait < MaximumRevocationWait ? revocationWait : MaximumRevocationWait;
    }

    internal TimeSpan RevocationWait => _revocationWait;

    /// <summary>
    /// GH-6228. Whether a revocation is waiting for records still running on the partitions it takes away
    /// </summary>
    internal bool IsWaitingOnRevocation => Volatile.Read(ref _revocationSignal) != null;

    /// <summary>
    /// GH-6228. The consumer is about to close. A revocation from here on, the close's own included, waits for no
    /// in-flight record, and one already waiting stops now
    /// </summary>
    public void StopWaitingOnRevocations()
    {
        _closing = true;
        Volatile.Read(ref _revocationSignal)?.TrySetResult();
        _offsetLoadRetryCancellation?.Cancel();
    }

    internal Strategy ResolvedStrategy => _strategy;

    /// <summary>
    /// Determine the effective commit behavior by reconciling the requested <see cref="CommitMode"/>
    /// with the consumer configuration. An explicit <c>OffsetCommitMode.Auto</c> always suppresses
    /// Wolverine's manual commits (GH-3150 acceptance #1).
    /// </summary>
    internal static Strategy ResolveStrategy(KafkaConsumerOptions config, CommitMode mode)
    {
        // GH-3478: database mode owns the position outright. A broker auto-commit running beside it
        // would move the group position independently of the stored watermark, so it wins over an
        // explicit OffsetCommitMode.Auto (ApplyTo wires the client Manual for this mode).
        if (mode == CommitMode.Database)
        {
            return Strategy.Database;
        }

        if (config.OffsetCommitMode == OffsetCommitMode.Auto)
        {
            // The user (or StoreThenAutoFlush wiring) turned on Kafka's background committer. If offset
            // storage is manual we still store each completed offset; otherwise stay fully hands-off.
            return config.EnableAutoOffsetStore == false ? Strategy.Store : Strategy.Automatic;
        }

        return mode switch
        {
            CommitMode.PerMessage => Strategy.PerMessage,
            CommitMode.BatchCount => Strategy.Batch,
            CommitMode.BatchInterval => Strategy.Batch,
            // StoreThenAutoFlush requires OffsetCommitMode.Auto to flush; if that wasn't wired the
            // stored offsets would never flush, so fall back to per-message commits rather than silently
            // never committing.
            _ => Strategy.PerMessage
        };
    }

    /// <summary>
    /// Mutate <paramref name="config"/> so the Kafka client is wired for the requested mode. Called
    /// once at listener-build time. Leaves an explicit user OffsetCommitMode.Auto choice untouched.
    /// </summary>
    internal static void ApplyTo(KafkaConsumerOptions config, CommitMode mode)
    {
        if (mode == CommitMode.Database)
        {
            // GH-3478: no broker commits at all in database mode, explicit auto-commit included
            config.OffsetCommitMode = OffsetCommitMode.Manual;
            config.EnableAutoOffsetStore = false;
            return;
        }

        if (config.OffsetCommitMode == OffsetCommitMode.Auto)
        {
            return; // respect the user's explicit auto-commit choice
        }

        switch (mode)
        {
            case CommitMode.StoreThenAutoFlush:
                config.OffsetCommitMode = OffsetCommitMode.Auto;
                config.EnableAutoOffsetStore = false;
                break;

            case CommitMode.PerMessage:
            case CommitMode.BatchCount:
            case CommitMode.BatchInterval:
                config.OffsetCommitMode = OffsetCommitMode.Manual;
                break;
        }
    }

    /// <summary>
    /// Record that a message has been *delivered* to a handler (read off the partition, in order) so the
    /// watermark knows it is in flight. Called from the consume loop before dispatch so the committable
    /// position can never advance past a delivered-but-incomplete offset, even when an earlier message
    /// finishes after a later one (GH-3161).
    /// </summary>
    public void Track(string topic, int partition, long offset)
    {
        if (_strategy == Strategy.Automatic)
        {
            return;
        }

        var tp = new TopicPartition(topic, partition);
        lock (_lock)
        {
            _revoked.Remove(tp);
            watermarkFor(tp).Track(offset);
        }
    }

    /// <summary>
    /// Record that the message at these coordinates finished. Safe from any thread: the offset is committed or
    /// stored by the next <see cref="CommitCompletedAsync"/> or revocation.
    /// </summary>
    public void Complete(string topic, int partition, long offset)
    {
        if (_strategy != Strategy.Automatic)
        {
            _completed.Enqueue(new TopicPartitionOffset(topic, partition, offset));

            // GH-6228. Wakes a revocation waiting for its partitions' in-flight records
            Volatile.Read(ref _revocationSignal)?.TrySetResult();
        }
    }

    /// <summary>
    /// Applies the queued completions and commits or stores what the strategy calls for. Called by the consume loop
    /// before each consume, so only the loop thread commits during normal operation.
    /// </summary>
    public ValueTask CommitCompletedAsync()
    {
        if (_strategy == Strategy.Automatic || (_completed.IsEmpty && !batchIntervalElapsed()))
        {
            return ValueTask.CompletedTask;
        }

        return commitCompletedAsync(force: false);
    }

    /// <summary>
    /// Commit or store everything completed so far. Called on graceful shutdown, after the consume loop has stopped
    /// and before the consumer closes, so a clean stop doesn't lose progress (GH-3150 acceptance #4).
    /// </summary>
    public ValueTask FlushAsync()
    {
        return _strategy == Strategy.Automatic ? ValueTask.CompletedTask : commitCompletedAsync(force: true);
    }

    /// <summary>
    /// The consumer group is taking these partitions away. Waits, bounded, for the records still running on them,
    /// then commits what has finished on them while this consumer still owns them, so the next owner does not
    /// process it again, then stops tracking them.
    ///
    /// <para>GH-6228. librdkafka served a rebalance from inside the poll, so an inline listener let a partition go only
    /// once its running handler returned. Dekaf delivers the revocation on its heartbeat path, so without the wait the
    /// partition moved at once and the next owner ran the same record at the same time.</para>
    /// </summary>
    public async ValueTask PartitionsRevokedAsync(IEnumerable<TopicPartition> partitions)
    {
        if (_strategy == Strategy.Automatic)
        {
            return;
        }

        var revoking = partitions as IReadOnlyCollection<TopicPartition> ?? partitions.ToArray();
        partitions = revoking;

        await waitForInFlightRecordsAsync(revoking);

        await _commitGate.WaitAsync();
        try
        {
            List<TopicPartitionOffset>? toCommit = null;
            lock (_lock)
            {
                applyCompleted();

                foreach (var tp in partitions)
                {
                    // Dekaf has already committed the stored offsets, so a Store watermark only has what finished
                    // since its last store
                    if (_watermarks.Remove(tp, out var watermark) && watermark.TryTakeCommittable(out var nextOffset))
                    {
                        (toCommit ??= []).Add(new TopicPartitionOffset(tp.Topic, tp.Partition, nextOffset));
                    }

                    _revoked.Add(tp);
                    _pendingOffsetLoads.Remove(tp);
                }
            }

            if (toCommit != null)
            {
                await commitOrPersistAsync(toCommit);
            }
        }
        finally
        {
            _commitGate.Release();
        }
    }

    /// <summary>
    /// GH-3478. Partitions were assigned to this consumer. In database mode, seek each partition that has
    /// a stored position to that next offset, so consumption resumes from the database-held watermark
    /// rather than the broker-committed position. Partitions without a stored position keep the
    /// consumer's normal starting position. Other strategies do nothing: the broker position stands, and
    /// a revoked partition only counts as owned again once one of its records is tracked (GH-6228), so
    /// assignment must not clear the revoked set.
    ///
    /// <para>The seek goes through the callback-scoped <see cref="IRebalanceConsumer"/> Dekaf hands the
    /// rebalance listener, so records already fetched from the old position are discarded. The assigned
    /// partitions are paused while the stored positions load: if the store fails, falling back to the
    /// broker position would skip messages (auto.offset.reset=Latest) or replay everything (Earliest),
    /// because this mode never commits to the broker. A failed load is retried in the callback, then in
    /// the background with the partitions still paused, and only a successful load resumes them.</para>
    /// </summary>
    public async ValueTask PartitionsAssignedAsync(IRebalanceConsumer? rebalanceConsumer,
        IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
    {
        var assigned = partitions as IReadOnlyCollection<TopicPartition> ?? partitions.ToArray();

        if (_strategy != Strategy.Database || assigned.Count == 0)
        {
            return;
        }

        var assignedArray = assigned.ToArray();
        var pausedBefore = rebalanceConsumer?.Paused ?? _consumer.Paused ?? new HashSet<TopicPartition>();
        pausePartitions(rebalanceConsumer, assignedArray);

        var generation = Interlocked.Increment(ref _offsetLoadGeneration);
        lock (_lock)
        {
            foreach (var tp in assigned) _pendingOffsetLoads[tp] = generation;
        }

        Exception? failure = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(OffsetLoadRetryDelay * attempt, cancellationToken);
            }

            try
            {
                var stored = await loadStoredOffsetsAsync(assigned, cancellationToken);
                if (!stillPending(assigned, generation)) return;

                foreach (var offset in stored)
                {
                    seek(rebalanceConsumer,
                        new TopicPartitionOffset(offset.Topic, offset.Partition, offset.NextOffset));
                }

                clearPending(assigned, generation);
                resumePartitions(rebalanceConsumer,
                    assignedArray.Where(tp => !pausedBefore.Contains(tp)).ToArray());
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                failure = e;
            }
        }

        _logger.LogWarning(failure,
            "Error loading stored Kafka offsets for {Key}; partitions {Partitions} stay paused and the load " +
            "will be retried", _offsetStoreKey, assignedArray);
        startOffsetLoadRetry();
    }

    private ValueTask<IReadOnlyList<KafkaStoredOffset>> loadStoredOffsetsAsync(
        IReadOnlyCollection<TopicPartition> partitions, CancellationToken cancellationToken)
    {
        return _offsetStore!.LoadAsync(_offsetStoreKey!,
            partitions.Select(tp => (tp.Topic, tp.Partition)).ToArray(), cancellationToken);
    }

    private bool stillPending(IReadOnlyCollection<TopicPartition> partitions, int generation)
    {
        lock (_lock)
        {
            return partitions.All(tp =>
                _pendingOffsetLoads.TryGetValue(tp, out var current) && current == generation);
        }
    }

    private void clearPending(IReadOnlyCollection<TopicPartition> partitions, int generation)
    {
        lock (_lock)
        {
            foreach (var tp in partitions)
            {
                if (_pendingOffsetLoads.TryGetValue(tp, out var current) && current == generation)
                {
                    _pendingOffsetLoads.Remove(tp);
                }
            }
        }
    }

    private void pausePartitions(IRebalanceConsumer? rebalanceConsumer, TopicPartition[] partitions)
    {
        if (rebalanceConsumer != null) rebalanceConsumer.Pause(partitions);
        else _consumer.Partitions.Pause(partitions);
    }

    private void resumePartitions(IRebalanceConsumer? rebalanceConsumer, TopicPartition[] partitions)
    {
        if (partitions.Length == 0) return;
        if (rebalanceConsumer != null) rebalanceConsumer.Resume(partitions);
        else _consumer.Partitions.Resume(partitions);
    }

    private void seek(IRebalanceConsumer? rebalanceConsumer, TopicPartitionOffset offset)
    {
        if (rebalanceConsumer != null) rebalanceConsumer.Seek(offset);
        else _consumer.Positions.Seek(offset);
    }

    // GH-3478. Retries a failed stored-offset load with the partitions still paused. The callback-scoped
    // consumer view is gone by now, so the seek and resume go through the outer consumer; the partitions
    // have not fetched anything while paused, so there is no fetched record to discard.
    private void startOffsetLoadRetry()
    {
        lock (_lock)
        {
            if (_offsetLoadRetryTask is { IsCompleted: false }) return;
            _offsetLoadRetryCancellation = new CancellationTokenSource();
            _offsetLoadRetryTask = retryOffsetLoadsAsync(_offsetLoadRetryCancellation.Token);
        }
    }

    private async Task retryOffsetLoadsAsync(CancellationToken cancellationToken)
    {
        var delay = OffsetLoadRetryDelay;
        while (!cancellationToken.IsCancellationRequested && !_closing)
        {
            try
            {
                await Task.Delay(delay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            KeyValuePair<TopicPartition, int>[] pending;
            lock (_lock)
            {
                pending = _pendingOffsetLoads.ToArray();
            }

            if (pending.Length == 0) return;

            var partitions = pending.Select(x => x.Key).ToArray();
            try
            {
                var stored = await loadStoredOffsetsAsync(partitions, cancellationToken);

                foreach (var offset in stored)
                {
                    var tp = new TopicPartition(offset.Topic, offset.Partition);
                    if (stillPending([tp], pending.First(x => x.Key.Equals(tp)).Value) &&
                        _consumer.Assignment.Contains(tp))
                    {
                        _consumer.Positions.Seek(
                            new TopicPartitionOffset(offset.Topic, offset.Partition, offset.NextOffset));
                    }
                }

                var toResume = pending
                    .Where(x => stillPending([x.Key], x.Value) && _consumer.Assignment.Contains(x.Key))
                    .Select(x => x.Key)
                    .ToArray();
                foreach (var (tp, generation) in pending) clearPending([tp], generation);
                if (toResume.Length > 0) _consumer.Partitions.Resume(toResume);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                _logger.LogWarning(e,
                    "Error loading stored Kafka offsets for {Key}; partitions {Partitions} stay paused and " +
                    "the load will be retried", _offsetStoreKey, partitions);
                delay = delay < TimeSpan.FromSeconds(30) ? delay * 2 : delay;
            }
        }
    }

    // GH-6228. Waits until no record delivered on these partitions is still running, or the revocation wait runs out.
    // Woken by every completion, so it never polls
    private async ValueTask waitForInFlightRecordsAsync(IReadOnlyCollection<TopicPartition> partitions)
    {
        if (_revocationWait <= TimeSpan.Zero || _closing) return;

        var started = Stopwatch.GetTimestamp();
        try
        {
            while (true)
            {
                TaskCompletionSource signal;
                lock (_lock)
                {
                    // Published before the queue is applied, so a completion queued after the apply always sees it
                    signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    Volatile.Write(ref _revocationSignal, signal);

                    applyCompleted();
                    if (_closing || !hasInFlightRecords(partitions)) return;
                }

                var remaining = _revocationWait - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero || !await waitAsync(signal.Task, remaining))
                {
                    logRecordsStillInFlight(partitions);
                    return;
                }
            }
        }
        finally
        {
            Volatile.Write(ref _revocationSignal, null);
        }
    }

    private static async Task<bool> waitAsync(Task signal, TimeSpan timeout)
    {
        try
        {
            await signal.WaitAsync(timeout);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    // Called under _lock
    private bool hasInFlightRecords(IReadOnlyCollection<TopicPartition> partitions)
    {
        foreach (var tp in partitions)
        {
            if (_watermarks.TryGetValue(tp, out var watermark) && watermark.InFlightCount > 0) return true;
        }

        return false;
    }

    private void logRecordsStillInFlight(IReadOnlyCollection<TopicPartition> partitions)
    {
        List<string> stillRunning = [];
        lock (_lock)
        {
            foreach (var tp in partitions)
            {
                if (_watermarks.TryGetValue(tp, out var watermark) && watermark.InFlightCount > 0)
                {
                    stillRunning.Add($"{tp.Topic}-{tp.Partition}@{watermark.LowestInFlight}");
                }
            }
        }

        if (stillRunning.Count == 0) return;

        _logger.LogWarning(
            "Kafka partitions are being revoked while records delivered on them are still being handled ({Records}). Waited {Wait} for them; the partitions' next owner will receive those records again",
            string.Join(", ", stillRunning), _revocationWait);
    }

    /// <summary>
    /// The consumer lost these partitions without a revocation (its group membership expired), so a commit would be
    /// rejected. Stops tracking them.
    /// </summary>
    public void PartitionsLost(IEnumerable<TopicPartition> partitions)
    {
        lock (_lock)
        {
            foreach (var tp in partitions)
            {
                _watermarks.Remove(tp);
                _revoked.Add(tp);
                _pendingOffsetLoads.Remove(tp);
            }
        }
    }

    private async ValueTask commitCompletedAsync(bool force)
    {
        await _commitGate.WaitAsync();
        try
        {
            List<TopicPartitionOffset>? taken = null;
            lock (_lock)
            {
                applyCompleted();

                if (_strategy != Strategy.Batch || force || shouldCommitBatch())
                {
                    taken = takeCommittable();
                    _sinceLastCommit = 0;
                    _lastCommitTimestamp = Stopwatch.GetTimestamp();
                }
            }

            if (taken is not { Count: > 0 })
            {
                return;
            }

            if (_strategy == Strategy.Store)
            {
                foreach (var offset in taken) storeOffset(offset);
            }
            else
            {
                await commitOrPersistAsync(taken);
            }
        }
        finally
        {
            _commitGate.Release();
        }
    }

    // Called under _lock
    private void applyCompleted()
    {
        while (_completed.TryDequeue(out var completed))
        {
            var tp = new TopicPartition(completed.Topic, completed.Partition);
            if (_revoked.Contains(tp))
            {
                continue;
            }

            watermarkFor(tp).Complete(completed.Offset);
            _sinceLastCommit++;
        }
    }

    private OffsetWatermark watermarkFor(TopicPartition tp)
    {
        if (!_watermarks.TryGetValue(tp, out var watermark))
        {
            watermark = new OffsetWatermark();
            _watermarks[tp] = watermark;
        }

        return watermark;
    }

    private bool shouldCommitBatch()
    {
        if (_mode == CommitMode.BatchCount)
        {
            return _sinceLastCommit >= _batchCount;
        }

        // BatchInterval: commit once at least the interval has elapsed since the last commit
        return Stopwatch.GetElapsedTime(_lastCommitTimestamp) >= _batchInterval;
    }

    // Lets the loop commit a BatchInterval watermark once the interval passes, even with no new completions
    private bool batchIntervalElapsed()
    {
        return _strategy == Strategy.Batch && _mode != CommitMode.BatchCount && Volatile.Read(ref _sinceLastCommit) > 0
               && Stopwatch.GetElapsedTime(Volatile.Read(ref _lastCommitTimestamp)) >= _batchInterval;
    }

    private List<TopicPartitionOffset> takeCommittable()
    {
        var list = new List<TopicPartitionOffset>();
        foreach (var (tp, watermark) in _watermarks)
        {
            if (watermark.TryTakeCommittable(out var nextOffset))
            {
                list.Add(new TopicPartitionOffset(tp.Topic, tp.Partition, nextOffset));
            }
        }

        return list;
    }

    // GH-3478: one exit point for a taken watermark — broker commit for the broker strategies,
    // offset-store persistence for database mode, which never touches the broker position
    private async ValueTask commitOrPersistAsync(List<TopicPartitionOffset> offsets)
    {
        if (_strategy == Strategy.Database)
        {
            try
            {
                await _offsetStore!.StoreAsync(_offsetStoreKey!,
                    offsets.Select(o => new KafkaStoredOffset(o.Topic, o.Partition, o.Offset)).ToArray(),
                    CancellationToken.None);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Error persisting Kafka offsets {Offsets} for {Key}", offsets,
                    _offsetStoreKey);
            }

            return;
        }

        try
        {
            await _consumer.CommitAsync(offsets, CancellationToken.None);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Error committing Kafka offsets {Offsets}", offsets);
        }
    }

    private void storeOffset(TopicPartitionOffset offset)
    {
        try
        {
            _consumer.StoreOffset(offset);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Error storing Kafka offset {Offset}", offset);
        }
    }

    /// <summary>
    /// Tracks the safe commit position for a single partition so the committed offset never moves past
    /// an offset that is still in flight, even under concurrent out-of-order completion (GH-3161).
    ///
    /// <para><see cref="Track"/> records each delivered offset (consume order) as in-flight;
    /// <see cref="Complete"/> clears it on success. The committable position is the lowest still
    /// in-flight delivered offset, or the high-water consumed offset + 1 once nothing is in flight. This
    /// makes no assumption that offsets are gap-free, so it also behaves correctly on compacted or
    /// transactional (read_committed) topics where the broker hands out non-contiguous offsets, and it
    /// self-heals across a rebalance because the in-flight set drains as handlers finish.</para>
    ///
    /// <para>The reported position is monotonic: a re-seek that re-delivers an already-passed offset
    /// will not move the committed position backwards.</para>
    /// </summary>
    internal sealed class OffsetWatermark
    {
        private readonly SortedSet<long> _inflight = new(); // delivered but not yet completed
        private long _highWater = -1; // highest delivered offset seen, or -1 before anything is seen
        private bool _seen;
        private bool _tracked; // whether any offset has been delivered through Track
        private long _lastCommittable = -1; // last next-offset reported, to keep the position monotonic

        // GH-6228. Records delivered on this partition and not finished yet
        public int InFlightCount => _inflight.Count;

        public long LowestInFlight => _inflight.Min;

        public void Track(long offset)
        {
            _tracked = true;
            _inflight.Add(offset);
            Observe(offset);
        }

        public void Complete(long offset)
        {
            // Once records are tracked, a completion of an offset this watermark never delivered comes from before a
            // rebalance handed the partition back, and must not move the position past records delivered since
            if (!_inflight.Remove(offset) && _tracked)
            {
                return;
            }

            Observe(offset);
        }

        private void Observe(long offset)
        {
            if (!_seen)
            {
                _highWater = offset;
                // Seed the baseline resume position at the first delivered offset so we only ever
                // commit/store once progress advances past it — never a redundant baseline write.
                _lastCommittable = offset;
                _seen = true;
                return;
            }

            if (offset > _highWater)
            {
                _highWater = offset;
            }
        }

        /// <summary>
        /// If the safe commit position has advanced since the last take, return the next offset to
        /// commit/store (the lowest in-flight offset, or high-water + 1 when nothing is in flight).
        /// </summary>
        public bool TryTakeCommittable(out long nextOffset)
        {
            if (!_seen)
            {
                nextOffset = default;
                return false;
            }

            var candidate = _inflight.Count == 0 ? _highWater + 1 : _inflight.Min;
            if (candidate > _lastCommittable)
            {
                _lastCommittable = candidate;
                nextOffset = candidate;
                return true;
            }

            nextOffset = default;
            return false;
        }
    }
}
