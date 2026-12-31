using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Oracle.ManagedDataAccess.Client;
using Weasel.Oracle;
using Wolverine.Configuration;
using Wolverine.Oracle.Util;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Transport;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;

namespace Wolverine.Oracle.Transport;

internal record UnconfirmedPop(Guid[] Ids, int NodeNumber);

internal class OracleQueueListener : IListener, IFencedListener, IReportGlobalPartitionReads
{
    // GH-6340: null unless this is an exclusive queue and DurabilitySettings.FenceExclusiveDatabaseQueueListeners
    // is on. Every pop then runs through the connection that holds the queue's session lock.
    private readonly OracleQueueFence? _fence;

    internal OracleQueueFence? Fence => _fence;

    /// <summary>
    ///     GH-6340. Test seam: runs at the start of every poll, after the fence (if any) has been entered and
    ///     before the pop, so a test can freeze a poll while the listener holds its lock.
    /// </summary>
    internal Func<CancellationToken, Task>? BeforePollForTesting { get; set; }

    public ListenerFenceStatus FenceStatus => _fence?.Status ?? ListenerFenceStatus.NotFenced;
    public string? FenceDescription => _fence?.Description;

    /// <summary>
    ///     GH-7020 / GH-7056. Set on a global partition slot's listener: every read of the queue is reported, so the node
    ///     that has just taken the slot knows when it has read everything that was waiting
    /// </summary>
    public GlobalPartitionCatchUp? CatchUp { get; set; }

    // GH-7126. Ends the pause before the next read at once. One permit at most: a wake while reading makes the next
    // pause end at once, one extra read
    private readonly SemaphoreSlim _readAgain = new(0, 1);

    /// <summary>
    ///     GH-7126. Ends the wait for the next read at once
    /// </summary>
    public void ReadAgain()
    {
        // Nothing to read while another node holds the database lock
        if (!FenceStatus.AllowsExclusiveWork()) return;

        try
        {
            if (_readAgain.CurrentCount == 0) _readAgain.Release();
        }
        catch (SemaphoreFullException)
        {
            // There is a wake-up pending already
        }
        catch (ObjectDisposedException)
        {
            // The listener is gone
        }
    }

    // The pause before the next read, which ReadAgain() ends early. False once the listener is stopping
    private async Task<bool> pauseBeforeNextReadAsync(TimeSpan time)
    {
        try
        {
            await _readAgain.WaitAsync(time, _cancellation.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public async Task<bool> QueueIsEmptyAsync(CancellationToken token)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(token);
        try
        {
            await using var cmd = conn.CreateCommand($"SELECT COUNT(*) FROM {_queueTableName} WHERE ROWNUM = 1");
            var count = await cmd.ExecuteScalarAsync(token);
            return Convert.ToInt64(count) == 0;
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    private readonly CancellationTokenSource _cancellation = new();
    private readonly OracleQueue _queue;
    private readonly IReceiver _receiver;
    private readonly OracleDataSource _dataSource;
    private readonly string? _databaseName;
    private readonly ILogger<OracleQueueListener> _logger;
    private Task? _task;
    private readonly DurabilitySettings _settings;
    private Task? _scheduledTask;
    private readonly OracleQueueSender _sender;
    private string _tryPopMessagesDirectlySql = null!;
    private readonly string _queueTableName;
    private readonly string _queueName;
    private readonly string _schemaName;
    private readonly string _scheduledTableName;
    private readonly TimeSpan _pollingInterval;

    // GH-7113: an actor slot reads its queue often, but a node waiting for the slot's lock does not
    private readonly TimeSpan _lockRetryInterval;
    private readonly TimeSpan _scheduledPollingInterval;
    private bool _deterministicQueueOrdering;
    private string _queueOrderBy = null!;
    private string _scheduledOrderBy = null!;

    // GH-5015: ids of a durable pop whose COMMIT failed with an unknown outcome and could not be released yet
    private UnconfirmedPop? _unconfirmedPop;

    /// <summary>
    ///     The resolved interval between passes of the scheduled message loop
    /// </summary>
    internal TimeSpan ScheduledPollingInterval => _scheduledPollingInterval;

    /// <summary>
    ///     The resolved interval between reads of the queue while it does not fill a batch
    /// </summary>
    internal TimeSpan PollingInterval => _pollingInterval;

    /// <summary>
    ///     The resolved interval between attempts to take the queue's lock while another node holds it
    /// </summary>
    internal TimeSpan LockRetryInterval => _lockRetryInterval;

    public OracleQueueListener(OracleQueue queue, IWolverineRuntime runtime, IReceiver receiver,
        OracleDataSource dataSource, string? databaseName)
    {
        Address = OracleQueue.ToUri(queue.Name, databaseName);
        _queue = queue;
        _receiver = receiver;
        _dataSource = dataSource;
        _databaseName = databaseName;
        _logger = runtime.LoggerFactory.CreateLogger<OracleQueueListener>();
        _settings = runtime.DurabilitySettings;
        (_pollingInterval, _lockRetryInterval, _scheduledPollingInterval) = DatabaseQueuePolling.For(queue,
            queue.PollingInterval, queue.ScheduledMessagePollingInterval, _settings);

        _sender = new OracleQueueSender(queue, _dataSource, databaseName);

        _queueTableName = _queue.QueueTable.Identifier.QualifiedName;
        _scheduledTableName = _queue.ScheduledTable.Identifier.QualifiedName;
        _schemaName = _queue.Parent.MessageStorageSchemaName;
        _queueName = _queue.Name;

        // GH-7056: an actor slot is fenced by default in Balanced mode
        if (_settings.FencesListenerOn(queue) && queue.ListenerScope != ListenerScope.CompetingConsumers)
        {
            _fence = new OracleQueueFence(queue, dataSource, _logger, _settings.DrainTimeout);
        }
        useQueueOrdering(queue.Parent.EnableDeterministicQueueOrdering);
    }

    // GH-5192: the configured value is only a first guess. StartAsync swaps in what this database's queue tables
    // really have, because 7.0 adopts an existing table without queue_order as it stands.
    private void useQueueOrdering(bool deterministicQueueOrdering)
    {
        _deterministicQueueOrdering = deterministicQueueOrdering;

        // The identity tie-breaker is only referenced when its schema is enabled
        _queueOrderBy = _deterministicQueueOrdering
            ? $"timestamp, {QueueTable.QueueOrderColumn}"
            : "timestamp";
        _scheduledOrderBy = _deterministicQueueOrdering
            ? $"{DatabaseConstants.ExecutionTime}, {QueueTable.QueueOrderColumn}"
            : DatabaseConstants.ExecutionTime;

        // Oracle refuses ORDER BY + FETCH FIRST + FOR UPDATE (ORA-02014), so the batch size is
        // enforced by reading at most :count rows instead. With SKIP LOCKED, Oracle locks rows
        // as they are fetched rather than when the cursor opens, so this still only claims the
        // rows the batch takes (plus at most one prefetch buffer, released at commit).
        _tryPopMessagesDirectlySql =
            $"SELECT {DatabaseConstants.Id}, {DatabaseConstants.Body} FROM {_queueTableName} " +
            $"ORDER BY {_queueOrderBy} FOR UPDATE SKIP LOCKED";
    }

    public IHandlerPipeline? Pipeline => _receiver.Pipeline;

    public ValueTask CompleteAsync(Envelope envelope)
    {
        return ValueTask.CompletedTask;
    }

    public async ValueTask DeferAsync(Envelope envelope)
    {
        // GH-5087. Not the listener's token: ListeningAgent stops the listener BEFORE it latches and drains the
        // receiver, and the drain hands every envelope the receiver still holds back through here. With the
        // stop token every one of those sends failed, and a buffered queue had already deleted the row.
        await _sender.SendAsync(envelope, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await stopWorkersAsync();
    }

    public Uri Address { get; }

    public async ValueTask StopAsync()
    {
        await stopWorkersAsync();
    }

    /// <summary>
    /// GH-5087. Cancels both polling workers and waits for them to finish, up to
    /// <see cref="DurabilitySettings.DrainTimeout" />, the same bound the SQL Server and PostgreSQL listeners
    /// put on their receive loops. <c>SafeDispose()</c> on a Task joins nothing, so StopAsync used to return
    /// while the dequeue worker could still be handing envelopes to the receiver. Every pause in both workers
    /// observes the token, so an idle listener stops at once; the bound only matters for a worker that is
    /// really busy, inside the receiver or a database call.
    /// </summary>
    private async Task stopWorkersAsync()
    {
        if (!_cancellation.IsCancellationRequested)
        {
            await _cancellation.CancelAsync();
        }

        var workers = new[] { _task, _scheduledTask }.OfType<Task>().ToArray();
        if (workers.Length == 0)
        {
            return;
        }

        try
        {
            // We own both tasks (created in StartAsync)
#pragma warning disable VSTHRD003
            await Task.WhenAll(workers).WaitAsync(_settings.DrainTimeout);
#pragma warning restore VSTHRD003
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "The polling workers for Oracle queue {Queue} did not stop within {Timeout} during shutdown",
                _queueName, _settings.DrainTimeout);
        }
        catch (OperationCanceledException)
        {
            // A worker cancelled before Task.Run ever started it
        }
        catch (Exception e)
        {
            _logger.LogError(e, "A polling worker for Oracle queue {Queue} terminated unexpectedly", _queueName);
        }

        // GH-6340: only once the polling workers have stopped, so no pop is still running on the lock's connection
        if (_fence != null)
        {
            await _fence.ReleaseAsync();
        }
    }

    /// <summary>
    /// GH-5087. A pause that ends early when the listener stops. Returns false once it is stopping, which ends
    /// the calling loop.
    /// </summary>
    private async Task<bool> pauseAsync(TimeSpan time)
    {
        try
        {
            await Task.Delay(time, _cancellation.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task lookForScheduledMessagesAsync()
    {
        if (!await pauseAsync(_settings.ScheduledJobFirstExecution))
        {
            return;
        }

        var failedCount = 0;

        while (!_cancellation.Token.IsCancellationRequested)
        {
            try
            {
                var count = await MoveScheduledToReadyQueueAsync(_cancellation.Token);
                if (count > 0)
                {
                    _logger.LogInformation("Propagated {Number} scheduled messages to Oracle-backed queue {Queue}", count, _queueName);
                }

                await DeleteExpiredAsync(_cancellation.Token);

                failedCount = 0;
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                failedCount++;
                var pauseTime = failedCount > 5 ? 1.Seconds() : (failedCount * 100).Milliseconds();

                _logger.LogError(e, "Error while trying to propagate scheduled messages from Oracle Queue {Name}",
                    _queueName);

                if (!await pauseAsync(pauseTime))
                {
                    break;
                }

                continue;
            }

            if (!await pauseAsync(_scheduledPollingInterval))
            {
                break;
            }
        }
    }

    public async Task<long> MoveScheduledToReadyQueueAsync(CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        long count = 0;

        try
        {
            await using var transaction = await conn.BeginTransactionAsync(cancellationToken);

            OracleCommand CreateCmd(string sql)
            {
                var cmd = conn.CreateCommand(sql);
                cmd.Transaction = (OracleTransaction)transaction;
                return cmd;
            }

            // Select scheduled messages that are ready and lock them. The rows are inserted into the
            // ready queue one at a time in this order, so their timestamps (and the identity
            // tie-breaker when it is enabled) preserve the scheduled order. GH-6181: ready as the application's clock
            // reads it, the clock every scheduled time was computed from, rather than the database's SYSTIMESTAMP
            await using var selectCmd = CreateCmd(
                $"SELECT id, body, message_type, keep_until FROM {_scheduledTableName} " +
                $"WHERE {DatabaseConstants.ExecutionTime} <= :now " +
                $"ORDER BY {_scheduledOrderBy} FOR UPDATE SKIP LOCKED");
            selectCmd.Parameters.Add(new OracleParameter("now", OracleDbType.TimeStampTZ)
                { Value = _settings.Clock.GetUtcNow() });

            var idsToMove = new List<Guid>();
            var bodies = new List<byte[]>();
            var messageTypes = new List<string>();
            var keepUntils = new List<DateTimeOffset?>();

            await using (var reader = await selectCmd.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    idsToMove.Add(await OracleEnvelopeReader.ReadGuidAsync(reader, 0, cancellationToken));
                    bodies.Add((byte[])reader.GetValue(1));
                    messageTypes.Add(await reader.GetFieldValueAsync<string>(2, cancellationToken));
                    keepUntils.Add(await reader.IsDBNullAsync(3, cancellationToken) ? null : await reader.GetFieldValueAsync<DateTimeOffset>(3, cancellationToken));
                }
            }

            for (int i = 0; i < idsToMove.Count; i++)
            {
                // Insert into queue (skip if already exists)
                try
                {
                    await using var insertCmd = CreateCmd(
                        $"INSERT INTO {_queueTableName} (id, body, message_type, keep_until) VALUES (:id, :body, :type, :keepUntil)");
                    insertCmd.With("id", idsToMove[i]);
                    insertCmd.Parameters.Add(new OracleParameter("body", OracleDbType.Blob) { Value = bodies[i] });
                    insertCmd.With("type", messageTypes[i]);
                    insertCmd.Parameters.Add(new OracleParameter("keepUntil", OracleDbType.TimeStampTZ) { Value = (object?)keepUntils[i] ?? DBNull.Value });
                    await insertCmd.ExecuteNonQueryAsync(cancellationToken);
                }
                catch (OracleException ex) when (ex.Number == 1)
                {
                    // Already exists in queue, skip
                }

                // Delete from scheduled
                await using var deleteCmd = CreateCmd(
                    $"DELETE FROM {_scheduledTableName} WHERE id = :id");
                deleteCmd.With("id", idsToMove[i]);
                await deleteCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            count = idsToMove.Count;

            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            await conn.CloseAsync();
        }

        return count;
    }

    // Null when nothing was read because this node does not hold the queue's lock
    private async Task<PoppedBatch?> popAsync(CancellationToken token)
    {
        if (_fence == null)
        {
            if (BeforePollForTesting != null) await BeforePollForTesting(token);

            return await readAsync(null, token);
        }

        // GH-6340. No lock, no poll: another session holds it, most likely the node that owned this listener
        // before, and it may still be reading the queue. The lock retry interval paces the next attempt.
        var connection = await _fence.EnterAsync(token);
        if (connection == null) return null;

        Exception? failure = null;
        try
        {
            if (BeforePollForTesting != null) await BeforePollForTesting(token);

            // Through the lock's own session: if that session has died, its lock has gone with it, and so has
            // any chance of this pop running
            return await readAsync(connection, token);
        }
        catch (Exception e)
        {
            failure = e;
            throw;
        }
        finally
        {
            await _fence.ExitAsync(failure);
        }
    }

    // GH-7020 / GH-7056. One read of the queue, reported to the slot's catch-up when there is one
    private async Task<PoppedBatch> readAsync(OracleConnection? fencedConnection, CancellationToken token)
    {
        var count = _queue.MaximumMessagesToReceive;
        var catchUp = CatchUp;

        // GH-7132. Nothing is read while the old owner of the slot may still hand messages back, nor until they have been
        // recovered: they run first. A slot's listener also reads nothing before its agent has begun the catch-up, which is
        // just after the listener starts. A fenced listener still asks its lock's session, so it notices a lost lock
        if (catchUp is { HoldsReads: true } || (catchUp == null && _queue.GlobalPartitionCatchUpPending))
        {
            if (fencedConnection != null) await _fence!.PingAsync(fencedConnection, token);
            return PoppedBatch.Empty;
        }

        var started = catchUp?.StartRead(count) ?? 0;

        var popped = _queue.Mode == EndpointMode.Durable
            ? await tryPopDurablyAsync(count, _settings, _logger, fencedConnection, token)
            : await tryPopAsync(count, _logger, fencedConnection, token);

        catchUp?.FinishRead(started, popped.RowCount);
        return popped;
    }

    private async Task listenForMessagesAsync()
    {
        var failedCount = 0;

        while (!_cancellation.Token.IsCancellationRequested)
        {
            try
            {
                if (_unconfirmedPop != null)
                {
                    await ReleaseUnconfirmedPopAsync(_cancellation.Token);
                }

                var popped = await popAsync(_cancellation.Token);

                failedCount = 0;

                // GH-7113: another session holds the queue's lock, so nothing was read. Tried again after the interval the
                // application polls at, whether the slot is an actor's, or is still catching up, or neither
                if (popped == null)
                {
                    if (!await pauseAsync(_lockRetryInterval)) break;
                    continue;
                }

                if (popped.Envelopes.Count > 0)
                {
                    // GH-5087. The whole batch goes to the receiver even if a stop arrives part way through:
                    // these rows have already left the queue table. StopAsync waits for this, and the receiver
                    // is not latched until it returns, so a shutdown drain defers whatever it is still holding.
                    await _receiver.ReceivedAsync(this, popped.Envelopes.ToArray());
                }

                // GH-5413: a full batch means more is probably waiting, so poll again without the polling interval.
                // GH-6777: counted by the rows that left the queue, so a discarded duplicate does not make a full
                // batch look like the last one, and paced by the handlers rather than a flat 250ms after each batch
                if (popped.RowCount >= _queue.MaximumMessagesToReceive)
                {
                    await FullBatchPacing.PaceAfterFullBatchAsync(_receiver, _queue.BufferingLimits,
                        _cancellation.Token);
                }
                // Slow down if this is a periodically used queue. GH-7020: a slot catching up reads again soon, so it
                // finds the queue empty, and switches to the shortcut, as soon as it has read what waited
                else if (!await pauseBeforeNextReadAsync(CatchUp is { IsCaughtUp: false } && _pollingInterval > GlobalPartitionCatchUp.ReadAgainAfter
                             ? GlobalPartitionCatchUp.ReadAgainAfter
                             : _pollingInterval))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                failedCount++;
                var pauseTime = failedCount > 5 ? 1.Seconds() : (failedCount * 100).Milliseconds();

                _logger.LogError(e, "Error while trying to retrieve messages from Oracle Queue {Name}",
                    _queueName);

                if (!await pauseAsync(pauseTime))
                {
                    break;
                }
            }
        }
    }

    public async Task<IReadOnlyList<Envelope>> TryPopDurablyAsync(int count, DurabilitySettings settings,
        ILogger logger, CancellationToken cancellationToken)
    {
        return (await tryPopDurablyAsync(count, settings, logger, null, cancellationToken)).Envelopes;
    }

    private async Task<PoppedBatch> tryPopDurablyAsync(int count, DurabilitySettings settings,
        ILogger logger, OracleConnection? fencedConnection, CancellationToken cancellationToken)
    {
        // GH-6340: a fenced pop runs on the lock's connection, which outlives the pop
        var conn = fencedConnection ?? await _dataSource.OpenConnectionAsync(cancellationToken);

        try
        {
            await using var transaction = await conn.BeginTransactionAsync(cancellationToken);

            OracleCommand CreateCmd(string sql)
            {
                var cmd = conn.CreateCommand(sql);
                cmd.Transaction = (OracleTransaction)transaction;
                return cmd;
            }

            // GH-6778: there used to be a delete here of every queue row whose id the inbox already held for this
            // address. Nothing serves received_at alone, so it scanned the whole inbox, Handled rows included, on
            // every poll. The GH-5411 probe below finds the same rows by looking up only this batch's ids.

            // Select messages to process with lock. See the constructor for why this reads at most
            // `count` rows rather than using FETCH FIRST
            await using var selectCmd = CreateCmd(
                $"SELECT id, body, message_type, keep_until FROM {_queueTableName} " +
                $"ORDER BY {_queueOrderBy} FOR UPDATE SKIP LOCKED");

            var ids = new List<Guid>();
            var bodyList = new List<byte[]>();
            var messageTypeList = new List<string>();
            var keepUntilList = new List<DateTimeOffset?>();

            await using (var reader = await selectCmd.ExecuteReaderAsync(cancellationToken))
            {
                limitPrefetch(reader, count);
                while (ids.Count < count && await reader.ReadAsync(cancellationToken))
                {
                    ids.Add(await OracleEnvelopeReader.ReadGuidAsync(reader, 0, cancellationToken));
                    bodyList.Add((byte[])reader.GetValue(1));
                    messageTypeList.Add(await reader.GetFieldValueAsync<string>(2, cancellationToken));
                    keepUntilList.Add(await reader.IsDBNullAsync(3, cancellationToken) ? null : await reader.GetFieldValueAsync<DateTimeOffset>(3, cancellationToken));
                }
            }

            if (ids.Count == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                return PoppedBatch.Empty;
            }

            var list = new List<Envelope>();
            var inserted = new List<Guid>();

            // GH-6787: one DELETE, one probe and one INSERT ALL for the batch, where each envelope took three round
            // trips of its own. Chunked for Oracle's 1,000-entry IN list, though a batch is MaximumMessagesToReceive
            for (var start = 0; start < ids.Count; start += MaximumIdsPerStatement)
            {
                var chunk = Enumerable.Range(start, Math.Min(MaximumIdsPerStatement, ids.Count - start)).ToList();

                await using (var deleteCmd = CreateCmd(
                                 $"DELETE FROM {_queueTableName} WHERE id IN ({placeholders("id", chunk.Count)})"))
                {
                    deleteCmd.BindByName = true;
                    for (var i = 0; i < chunk.Count; i++) deleteCmd.With("id" + i, ids[chunk[i]]);
                    await deleteCmd.ExecuteNonQueryAsync(cancellationToken);
                }

                // GH-5411: an envelope the inbox already holds (say, handled after being received at another
                // address) would fail the INSERT below with ORA-00001 and roll the whole batch back onto the queue on
                // every poll. It has left the queue; skip it. Matches the inbox's identity, where received_at counts
                // only under IdAndDestination
                var held = new HashSet<Guid>();
                await using (var heldCmd = CreateCmd(
                                 $"SELECT id FROM {_schemaName}.{DatabaseConstants.IncomingTable} WHERE id IN ({placeholders("id", chunk.Count)})" +
                                 (_settings.MessageIdentity == MessageIdentity.IdAndDestination
                                     ? $" AND {DatabaseConstants.ReceivedAt} = :receivedAt"
                                     : "")))
                {
                    heldCmd.BindByName = true;
                    for (var i = 0; i < chunk.Count; i++) heldCmd.With("id" + i, ids[chunk[i]]);
                    if (_settings.MessageIdentity == MessageIdentity.IdAndDestination)
                    {
                        heldCmd.With("receivedAt", Address.ToString());
                    }

                    await using var reader = await heldCmd.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        held.Add(await OracleEnvelopeReader.ReadGuidAsync(reader, 0, cancellationToken));
                    }
                }

                var fresh = new List<int>(chunk.Count);
                foreach (var index in chunk)
                {
                    if (held.Contains(ids[index]))
                    {
                        logger.LogInformation(
                            "Discarding a duplicate delivery of envelope {EnvelopeId} at {Uri}, which the inbox already holds",
                            ids[index], Address);
                        continue;
                    }

                    fresh.Add(index);
                }

                if (fresh.Count == 0) continue;

                var insertSql = new System.Text.StringBuilder("INSERT ALL");
                for (var i = 0; i < fresh.Count; i++)
                {
                    insertSql.Append(
                        $" INTO {_schemaName}.{DatabaseConstants.IncomingTable} (id, status, owner_id, body, message_type, received_at, keep_until) " +
                        $"VALUES (:id{i}, 'Incoming', :ownerId, :body{i}, :messageType{i}, :receivedAt, :keepUntil{i})");
                }

                insertSql.Append(" SELECT 1 FROM DUAL");

                await using (var insertCmd = CreateCmd(insertSql.ToString()))
                {
                    insertCmd.BindByName = true;
                    insertCmd.With("ownerId", settings.AssignedNodeNumber);
                    insertCmd.With("receivedAt", Address.ToString());
                    for (var i = 0; i < fresh.Count; i++)
                    {
                        var index = fresh[i];
                        insertCmd.With("id" + i, ids[index]);
                        insertCmd.Parameters.Add(new OracleParameter("body" + i, OracleDbType.Blob) { Value = bodyList[index] });
                        insertCmd.With("messageType" + i, messageTypeList[index]);
                        insertCmd.Parameters.Add(new OracleParameter("keepUntil" + i, OracleDbType.TimeStampTZ)
                            { Value = (object?)keepUntilList[index] ?? DBNull.Value });
                    }

                    await insertCmd.ExecuteNonQueryAsync(cancellationToken);
                }

                foreach (var index in fresh)
                {
                    inserted.Add(ids[index]);

                    try
                    {
                        list.Add(EnvelopeSerializer.Deserialize(bodyList[index]));
                    }
                    catch (Exception e)
                    {
                        logger.LogError(e, "Error trying to deserialize Envelope data in Oracle Transport Queue {Queue}, discarding", _queueName);
                        list.Add(Envelope.ForPing(Address));
                    }
                }
            }

            try
            {
                await transaction.CommitAsync(cancellationToken);
            }
            catch (Exception e)
            {
                // GH-5015: a COMMIT that fails on the wire may still have committed, leaving the envelopes in the
                // inbox owned by this live node and in no listener's memory -- recovery only reclaims
                // owner_id = 0. Nothing is handed to the receiver (if the move rolled back, the rows are back in
                // the queue and would run twice), so release whatever did commit to recovery instead.
                await releaseAfterFailedCommitAsync(inserted, settings.AssignedNodeNumber, e, logger);
                throw;
            }

            // The rows that left the queue, duplicates included, which is what the listener paces on
            return new PoppedBatch(list, ids.Count);
        }
        finally
        {
            if (fencedConnection == null)
            {
                await conn.DisposeAsync();
            }
        }
    }

    // The most entries Oracle takes in one IN list (ORA-01795)
    private const int MaximumIdsPerStatement = 1000;

    private static string placeholders(string prefix, int count)
    {
        var text = new System.Text.StringBuilder();
        for (var i = 0; i < count; i++)
        {
            if (i > 0) text.Append(", ");
            text.Append(':').Append(prefix).Append(i);
        }

        return text.ToString();
    }

    private async Task releaseAfterFailedCommitAsync(List<Guid> ids, int nodeNumber, Exception commitFailure,
        ILogger logger)
    {
        if (ids.Count == 0) return;

        logger.LogError(commitFailure,
            "The commit of a durable pop of {Count} envelope(s) from Oracle queue {Queue} failed with an unknown outcome. Releasing them to recovery",
            ids.Count, _queueName);

        _unconfirmedPop = new UnconfirmedPop(ids.ToArray(), nodeNumber);
        try
        {
            await ReleaseUnconfirmedPopAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogError(e,
                "Unable to release {Count} envelope(s) of an unconfirmed durable pop from Oracle queue {Queue}. Retrying on the next poll",
                ids.Count, _queueName);
        }
    }

    /// <summary>
    /// GH-5015: hand the envelopes of a pop whose COMMIT outcome is unknown to recovery (owner_id = 0). The
    /// SELECT ... FOR UPDATE locks the popped ids in the queue table, which waits out the original transaction
    /// if it is somehow still in flight; once that returns, the move has either committed (the update releases
    /// the inbox rows) or rolled back (the rows are back in the queue and the update matches nothing).
    /// </summary>
    internal async Task ReleaseUnconfirmedPopAsync(CancellationToken cancellationToken)
    {
        if (_unconfirmedPop is not { } pop) return;

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var transaction = await conn.BeginTransactionAsync(cancellationToken);

            var idParameters = pop.Ids.Select((_, i) => ":id" + i).ToArray();
            var ids = string.Join(", ", idParameters);

            OracleCommand createCmd(string sql)
            {
                var cmd = conn.CreateCommand(sql);
                cmd.Transaction = (OracleTransaction)transaction;
                for (var i = 0; i < pop.Ids.Length; i++)
                {
                    cmd.With("id" + i, pop.Ids[i]);
                }

                return cmd;
            }

            await using (var lockCmd = createCmd($"SELECT id FROM {_queueTableName} WHERE id IN ({ids}) FOR UPDATE"))
            {
                await using var reader = await lockCmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                }
            }

            await using (var releaseCmd = createCmd(
                             $"UPDATE {_schemaName}.{DatabaseConstants.IncomingTable} SET {DatabaseConstants.OwnerId} = 0 WHERE id IN ({ids}) AND {DatabaseConstants.OwnerId} = :node AND {DatabaseConstants.Status} = '{EnvelopeStatus.Incoming}'"))
            {
                releaseCmd.With("node", pop.NodeNumber);
                await releaseCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            _unconfirmedPop = null;
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    internal bool HasUnconfirmedPop => _unconfirmedPop != null;

    public async Task<IReadOnlyList<Envelope>> TryPopAsync(int count, ILogger logger,
        CancellationToken cancellationToken)
    {
        return (await tryPopAsync(count, logger, null, cancellationToken)).Envelopes;
    }

    private async Task<PoppedBatch> tryPopAsync(int count, ILogger logger,
        OracleConnection? fencedConnection, CancellationToken cancellationToken)
    {
        // GH-6340: a fenced pop runs on the lock's connection, which outlives the pop
        var conn = fencedConnection ?? await _dataSource.OpenConnectionAsync(cancellationToken);

        try
        {
            await using var transaction = await conn.BeginTransactionAsync(cancellationToken);

            OracleCommand CreateCmd(string sql)
            {
                var cmd = conn.CreateCommand(sql);
                cmd.Transaction = (OracleTransaction)transaction;
                return cmd;
            }

            var idsToDelete = new List<Guid>();
            var list = new List<Envelope>();

            await using var selectCmd = CreateCmd(_tryPopMessagesDirectlySql);
            await using (var reader = await selectCmd.ExecuteReaderAsync(cancellationToken))
            {
                limitPrefetch(reader, count);
                while (idsToDelete.Count < count && await reader.ReadAsync(cancellationToken))
                {
                    var id = await OracleEnvelopeReader.ReadGuidAsync(reader, 0, cancellationToken);
                    var data = (byte[])reader.GetValue(1);

                    idsToDelete.Add(id);

                    try
                    {
                        var e = EnvelopeSerializer.Deserialize(data);
                        list.Add(e);
                    }
                    catch (Exception e)
                    {
                        logger.LogError(e, "Error trying to deserialize Envelope data in Oracle Transport Queue {Queue}, discarding", _queueName);
                        var ping = Envelope.ForPing(Address);
                        list.Add(ping);
                    }
                }
            }

            // Delete the messages we just read
            foreach (var id in idsToDelete)
            {
                await using var deleteCmd = CreateCmd($"DELETE FROM {_queueTableName} WHERE id = :id");
                deleteCmd.With("id", id);
                await deleteCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);

            return PoppedBatch.Of(list);
        }
        finally
        {
            if (fencedConnection == null)
            {
                await conn.DisposeAsync();
            }
        }
    }

    // FOR UPDATE SKIP LOCKED locks rows as the client fetches them, and ODP.NET prefetches by
    // bytes. Size the prefetch to the batch so a pop does not lock (and hide from other pollers)
    // many more rows than it is going to take.
    private static void limitPrefetch(System.Data.Common.DbDataReader reader, int count)
    {
        if (reader is OracleDataReader oracleReader && oracleReader.RowSize > 0)
        {
            oracleReader.FetchSize = oracleReader.RowSize * Math.Max(count, 1);
        }
    }

    public async Task DeleteExpiredAsync(CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        try
        {
            // GH-6821: keep_until is computed from the application's clock (envelope.DeliverBy), so it expires as
            // that clock reads it rather than as SYSTIMESTAMP does
            var now = _settings.Clock.GetUtcNow();

            await using var cmd1 = conn.CreateCommand(
                $"DELETE FROM {_queueTableName} WHERE {DatabaseConstants.KeepUntil} IS NOT NULL AND {DatabaseConstants.KeepUntil} <= :now");
            cmd1.Parameters.Add(new OracleParameter("now", OracleDbType.TimeStampTZ) { Value = now });
            await cmd1.ExecuteNonQueryAsync(cancellationToken);

            await using var cmd2 = conn.CreateCommand(
                $"DELETE FROM {_scheduledTableName} WHERE {DatabaseConstants.KeepUntil} IS NOT NULL AND {DatabaseConstants.KeepUntil} <= :now");
            cmd2.Parameters.Add(new OracleParameter("now", OracleDbType.TimeStampTZ) { Value = now });
            await cmd2.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    public async Task StartAsync()
    {
        if (_queue.Parent.AutoProvision)
        {
            await _queue.EnsureSchemaExists(_databaseName ?? string.Empty, _dataSource);
        }

        useQueueOrdering(await _queue.UsesQueueOrderingAsync(_databaseName ?? string.Empty, _dataSource));

        _task = Task.Run(listenForMessagesAsync, _cancellation.Token);
        _scheduledTask = Task.Run(lookForScheduledMessagesAsync, _cancellation.Token);
    }
}
