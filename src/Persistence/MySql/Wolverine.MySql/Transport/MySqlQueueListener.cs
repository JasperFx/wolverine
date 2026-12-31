using JasperFx.Core;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using Weasel.Core;
using Weasel.MySql;
using Wolverine.Configuration;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Transport;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;

namespace Wolverine.MySql.Transport;

// The ids are kept as read back, whatever type the connector's GuidFormat maps CHAR(36) to
internal record UnconfirmedPop(object[] Ids, int NodeNumber);

internal class MySqlQueueListener : IListener, IFencedListener, IReportGlobalPartitionReads
{
    // GH-6340: null unless this is an exclusive queue and DurabilitySettings.FenceExclusiveDatabaseQueueListeners
    // is on. Every pop then runs through the connection that holds the queue's session lock.
    private readonly MySqlQueueFence? _fence;

    internal MySqlQueueFence? Fence => _fence;

    /// <summary>
    ///     GH-6340. Test seam: runs at the start of every poll, after the fence (if any) has been entered and
    ///     before the pop, so a test can freeze a poll while the listener holds its lock.
    /// </summary>
    internal Func<CancellationToken, Task>? BeforePollForTesting { get; set; }

    public ListenerFenceStatus FenceStatus => _fence?.Status ?? ListenerFenceStatus.NotFenced;
    public string? FenceDescription => _fence?.Description;

    /// <summary>
    ///     GH-7020 / GH-7046. Set on a global partition slot's listener: every read of the queue is reported, so the node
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
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"select exists (select 1 from {_queueTableName})";
            var exists = await cmd.ExecuteScalarAsync(token);
            return Convert.ToInt64(exists) == 0;
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    private readonly CancellationTokenSource _cancellation = new();
    private readonly MySqlQueue _queue;
    private readonly IReceiver _receiver;
    private readonly MySqlDataSource _dataSource;
    private readonly string? _databaseName;
    private readonly ILogger<MySqlQueueListener> _logger;
    private Task? _task;
    private readonly DurabilitySettings _settings;
    private Task? _scheduledTask;
    private readonly MySqlQueueSender _sender;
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
    private readonly string _tempPopTable;
    private readonly string _tempMoveTable;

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

    public MySqlQueueListener(MySqlQueue queue, IWolverineRuntime runtime, IReceiver receiver,
        MySqlDataSource dataSource, string? databaseName)
    {
        Address = MySqlQueue.ToUri(queue.Name, databaseName);
        _queue = queue;
        _receiver = receiver;
        _dataSource = dataSource;
        _databaseName = databaseName;
        _logger = runtime.LoggerFactory.CreateLogger<MySqlQueueListener>();
        _settings = runtime.DurabilitySettings;
        (_pollingInterval, _lockRetryInterval, _scheduledPollingInterval) = DatabaseQueuePolling.For(queue,
            queue.PollingInterval, queue.ScheduledMessagePollingInterval, _settings);

        _sender = new MySqlQueueSender(queue, _dataSource, databaseName);

        // GH-3859: resolved against this listener's own data source -- on a multi-tenanted host each
        // tenant's queue tables live in that tenant's database.
        _queueTableName = _queue.QueueTableFor(dataSource).Identifier.QualifiedName;
        _scheduledTableName = _queue.ScheduledTableFor(dataSource).Identifier.QualifiedName;
        _schemaName = _queue.Parent.MessageStorageSchemaName;
        _queueName = _queue.Name;

        // GH-7056: an actor slot is fenced by default in Balanced mode
        if (_settings.FencesListenerOn(queue) && queue.ListenerScope != ListenerScope.CompetingConsumers)
        {
            _fence = new MySqlQueueFence(queue, dataSource, _logger, _settings.DrainTimeout);
        }

        // These temporary tables carry the ordering columns so the batch can be read back in order. They
        // have new names because a pooled connection keeps the temporary tables of an earlier session,
        // and CREATE TEMPORARY TABLE IF NOT EXISTS would silently reuse the older temp_pop_* /
        // temp_move_* shape that has no ordering columns.
        _tempPopTable = MySqlIdentifier.Shorten($"temp_pop_ordered_{_queueName}");
        _tempMoveTable = MySqlIdentifier.Shorten($"temp_move_ordered_{_queueName}");

        useQueueOrdering(queue.Parent.EnableDeterministicQueueOrdering);
    }

    // GH-5192: the configured value is only a first guess. StartAsync swaps in what this database's queue tables
    // really have, because 7.0 adopts an existing table without queue_order as it stands.
    private void useQueueOrdering(bool deterministicQueueOrdering)
    {
        // GH-4862: the queue_order tie-breaker is only referenced when its schema is enabled. Without it,
        // rows are still handed over in timestamp (and execution_time) order, but ties stay arbitrary.
        _deterministicQueueOrdering = deterministicQueueOrdering;
        var tieBreaker = _deterministicQueueOrdering ? $", {QueueOrdering.QueueOrderColumn}" : string.Empty;
        _queueOrderBy = $"timestamp{tieBreaker}";
        _scheduledOrderBy = $"{DatabaseConstants.ExecutionTime}{tieBreaker}";

        // MySQL doesn't have CTID, so we use a different approach:
        // Select rows with FOR UPDATE SKIP LOCKED, delete them, and return the bodies
        _tryPopMessagesDirectlySql = $@"
SELECT {DatabaseConstants.Id}, {DatabaseConstants.Body} FROM {_queueTableName}
ORDER BY {_queueOrderBy} LIMIT @count FOR UPDATE SKIP LOCKED
";
    }

    public IHandlerPipeline? Pipeline => _receiver.Pipeline;

    // The queue_order column only exists once deterministic ordering has been enabled
    private string queueOrderOrNull() => _deterministicQueueOrdering ? QueueOrdering.QueueOrderColumn : "NULL";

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
                "The polling workers for MySQL queue {Queue} did not stop within {Timeout} during shutdown",
                _queueName, _settings.DrainTimeout);
        }
        catch (OperationCanceledException)
        {
            // A worker cancelled before Task.Run ever started it
        }
        catch (Exception e)
        {
            _logger.LogError(e, "A polling worker for MySQL queue {Queue} terminated unexpectedly", _queueName);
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
                    _logger.LogInformation("Propagated {Number} scheduled messages to MySQL-backed queue {Queue}", count, _queueName);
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

                _logger.LogError(e, "Error while trying to propagate scheduled messages from MySQL Queue {Name}",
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
            // MySQL approach: use a transaction with temp table
            await using var transaction = await conn.BeginTransactionAsync(cancellationToken);

            MySqlCommand CreateCmd(string sql)
            {
                var cmd = conn.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = sql;
                return cmd;
            }

            // Create temp table to hold the rows to move, with the columns they are ordered by
            await using var createTempCmd = CreateCmd($@"
CREATE TEMPORARY TABLE IF NOT EXISTS {_tempMoveTable} (
    id CHAR(36) PRIMARY KEY,
    body LONGBLOB,
    message_type VARCHAR(500),
    keep_until DATETIME(6),
    {DatabaseConstants.ExecutionTime} DATETIME(6),
    {QueueOrdering.QueueOrderColumn} BIGINT NULL
)");
            await createTempCmd.ExecuteNonQueryAsync(cancellationToken);

            // Clear any existing data
            // GH-5015: DELETE, not TRUNCATE. TRUNCATE causes an implicit commit, which ended the transaction
            // opened above, so every statement after it auto-committed on its own and the move was durable
            // before the client had read it back.
            await using var truncateCmd = CreateCmd($"DELETE FROM {_tempMoveTable}");
            await truncateCmd.ExecuteNonQueryAsync(cancellationToken);

            // Select scheduled messages that are ready. GH-6181: ready as the application's clock reads it, the clock
            // every scheduled time was computed from, rather than the database's UTC_TIMESTAMP(6)
            await using var selectCmd = CreateCmd($@"
INSERT INTO {_tempMoveTable} (id, body, message_type, keep_until, {DatabaseConstants.ExecutionTime}, {QueueOrdering.QueueOrderColumn})
SELECT id, body, message_type, keep_until, {DatabaseConstants.ExecutionTime}, {queueOrderOrNull()}
FROM {_scheduledTableName}
WHERE {DatabaseConstants.ExecutionTime} <= @now
AND id NOT IN (SELECT id FROM {_queueTableName})
ORDER BY {_scheduledOrderBy}
FOR UPDATE SKIP LOCKED");
            selectCmd.Parameters.AddWithValue("@now", _settings.Clock.GetUtcNow());
            await selectCmd.ExecuteNonQueryAsync(cancellationToken);

            // Insert into queue table in execution order. INSERT ... SELECT ... ORDER BY assigns
            // AUTO_INCREMENT values in that order, so the ready table's queue_order keeps it.
            await using var insertCmd = CreateCmd($@"
INSERT INTO {_queueTableName} (id, body, message_type, keep_until)
SELECT id, body, message_type, keep_until FROM {_tempMoveTable}
ORDER BY {_scheduledOrderBy}");
            await insertCmd.ExecuteNonQueryAsync(cancellationToken);

            // Delete from scheduled table
            await using var deleteCmd = CreateCmd($@"
DELETE FROM {_scheduledTableName}
WHERE id IN (SELECT id FROM {_tempMoveTable})");
            await deleteCmd.ExecuteNonQueryAsync(cancellationToken);

            // Get count
            await using var countCmd = CreateCmd($"SELECT COUNT(*) FROM {_tempMoveTable}");
            var countResult = await countCmd.ExecuteScalarAsync(cancellationToken);
            count = Convert.ToInt64(countResult);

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

    // GH-7020 / GH-7046. One read of the queue, reported to the slot's catch-up when there is one
    private async Task<PoppedBatch> readAsync(MySqlConnection? fencedConnection, CancellationToken token)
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

                _logger.LogError(e, "Error while trying to retrieve messages from MySQL Queue {Name}",
                    _queueName);

                if (!await pauseAsync(pauseTime))
                {
                    break;
                }
            }
        }
    }

    private async Task discardEnvelopesTheInboxHoldsAsync(Func<string, MySqlCommand> createCmd, ILogger logger,
        CancellationToken cancellationToken)
    {
        // Matches the inbox's identity: received_at is part of it only under IdAndDestination
        var identity = _settings.MessageIdentity == MessageIdentity.IdAndDestination
            ? $" AND existing.{DatabaseConstants.ReceivedAt} = @receivedAt"
            : "";
        var held = $"SELECT existing.id FROM {_schemaName}.{DatabaseConstants.IncomingTable} existing WHERE existing.id = popped.id{identity}";

        var duplicates = new List<object>();
        await using (var findCmd = createCmd($"SELECT popped.id FROM {_tempPopTable} popped WHERE EXISTS ({held})"))
        {
            findCmd.Parameters.AddWithValue("@receivedAt", Address.ToString());
            await using var reader = await findCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) duplicates.Add(reader.GetValue(0));
        }

        if (duplicates.Count == 0) return;

        foreach (var id in duplicates)
        {
            logger.LogInformation(
                "Discarding a duplicate delivery of envelope {EnvelopeId} at {Uri}, which the inbox already holds",
                id, Address);
        }

        await using var deleteCmd = createCmd($"DELETE popped FROM {_tempPopTable} popped WHERE EXISTS ({held})");
        deleteCmd.Parameters.AddWithValue("@receivedAt", Address.ToString());
        await deleteCmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Envelope>> TryPopDurablyAsync(int count, DurabilitySettings settings,
        ILogger logger, CancellationToken cancellationToken)
    {
        return (await tryPopDurablyAsync(count, settings, logger, null, cancellationToken)).Envelopes;
    }

    private async Task<PoppedBatch> tryPopDurablyAsync(int count, DurabilitySettings settings,
        ILogger logger, MySqlConnection? fencedConnection, CancellationToken cancellationToken)
    {
        // GH-6340: a fenced pop runs on the lock's connection, which outlives the pop
        var conn = fencedConnection ?? await _dataSource.OpenConnectionAsync(cancellationToken);

        try
        {
            await using var transaction = await conn.BeginTransactionAsync(cancellationToken);

            MySqlCommand CreateCmd(string sql)
            {
                var cmd = conn.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = sql;
                return cmd;
            }

            // GH-6778: there used to be a delete here of every queue row whose id the inbox already held for this
            // address. Nothing serves received_at alone, so it scanned the whole inbox, Handled rows included, on
            // every poll. The GH-5411 probe below finds the same rows by looking up only this batch's ids.

            // Create temp table for this operation
            await using var createTempCmd = CreateCmd($@"
CREATE TEMPORARY TABLE IF NOT EXISTS {_tempPopTable} (
    id CHAR(36) PRIMARY KEY,
    body LONGBLOB,
    message_type VARCHAR(500),
    keep_until DATETIME(6),
    timestamp DATETIME(6),
    {QueueOrdering.QueueOrderColumn} BIGINT NULL
)");
            await createTempCmd.ExecuteNonQueryAsync(cancellationToken);

            // Clear temp table
            // GH-5015: DELETE, not TRUNCATE. TRUNCATE causes an implicit commit, which ended the transaction
            // opened above, so every statement after it auto-committed on its own and the move was durable
            // before the client had read it back.
            await using var truncateCmd = CreateCmd($"DELETE FROM {_tempPopTable}");
            await truncateCmd.ExecuteNonQueryAsync(cancellationToken);

            // Select messages to process with lock
            await using var selectCmd = CreateCmd($@"
INSERT INTO {_tempPopTable} (id, body, message_type, keep_until, timestamp, {QueueOrdering.QueueOrderColumn})
SELECT id, body, message_type, keep_until, timestamp, {queueOrderOrNull()}
FROM {_queueTableName}
ORDER BY {_queueOrderBy}
LIMIT @count
FOR UPDATE SKIP LOCKED");
            selectCmd.Parameters.AddWithValue("@count", count);

            // The rows that leave the queue, duplicates included, which is what the listener paces on
            var rowCount = await selectCmd.ExecuteNonQueryAsync(cancellationToken);

            // Delete from queue table
            await using var deleteCmd = CreateCmd($"DELETE FROM {_queueTableName} WHERE id IN (SELECT id FROM {_tempPopTable})");
            await deleteCmd.ExecuteNonQueryAsync(cancellationToken);

            // GH-5411: an envelope the inbox already holds (say, handled after being received at another
            // address) would fail the whole INSERT below with a duplicate key, rolling every envelope of the
            // batch back onto the queue on every poll. It has left the queue above; drop it from the batch too.
            await discardEnvelopesTheInboxHoldsAsync(CreateCmd, logger, cancellationToken);

            // Insert into incoming table
            await using var insertCmd = CreateCmd($@"
INSERT INTO {_schemaName}.{DatabaseConstants.IncomingTable} (id, status, owner_id, body, message_type, received_at, keep_until)
SELECT id, 'Incoming', @ownerId, body, message_type, @receivedAt, keep_until
FROM {_tempPopTable}");
            insertCmd.Parameters.AddWithValue("@ownerId", settings.AssignedNodeNumber);
            insertCmd.Parameters.AddWithValue("@receivedAt", Address.ToString());
            await insertCmd.ExecuteNonQueryAsync(cancellationToken);

            // Read the bodies. GH-4862: without the ORDER BY these came back in the temporary table's
            // primary key (message id) order, not the order they were selected in.
            var ids = new List<object>();
            var list = new List<Envelope>();
            await using var readCmd = CreateCmd($"SELECT id, body FROM {_tempPopTable} ORDER BY {_queueOrderBy}");
            await using var reader = await readCmd.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ids.Add(reader.GetValue(0));
                var data = (byte[])reader.GetValue(1);
                try
                {
                    var e = EnvelopeSerializer.Deserialize(data);
                    list.Add(e);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Error trying to deserialize Envelope data in MySQL Transport Queue {Queue}, discarding", _queueName);
                    var ping = Envelope.ForPing(Address); // just a stand in
                    list.Add(ping);
                }
            }

            await reader.CloseAsync();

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
                await releaseAfterFailedCommitAsync(ids, settings.AssignedNodeNumber, e, logger);
                throw;
            }

            return new PoppedBatch(list, rowCount);
        }
        finally
        {
            if (fencedConnection == null)
            {
                await conn.DisposeAsync();
            }
        }
    }

    private async Task releaseAfterFailedCommitAsync(List<object> ids, int nodeNumber, Exception commitFailure,
        ILogger logger)
    {
        if (ids.Count == 0) return;

        logger.LogError(commitFailure,
            "The commit of a durable pop of {Count} envelope(s) from MySQL queue {Queue} failed with an unknown outcome. Releasing them to recovery",
            ids.Count, _queueName);

        _unconfirmedPop = new UnconfirmedPop(ids.ToArray(), nodeNumber);
        try
        {
            await ReleaseUnconfirmedPopAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogError(e,
                "Unable to release {Count} envelope(s) of an unconfirmed durable pop from MySQL queue {Queue}. Retrying on the next poll",
                ids.Count, _queueName);
        }
    }

    /// <summary>
    /// GH-5015: hand the envelopes of a pop whose COMMIT outcome is unknown to recovery (owner_id = 0). An InnoDB
    /// UPDATE is a locking read, so it waits on the inbox rows the original transaction inserted if that
    /// transaction is somehow still in flight; once it runs, the move has either committed (the rows are
    /// released) or rolled back (the rows are back in the queue and nothing matches).
    /// </summary>
    internal async Task ReleaseUnconfirmedPopAsync(CancellationToken cancellationToken)
    {
        if (_unconfirmedPop is not { } pop) return;

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var cmd = conn.CreateCommand();

            var idParameters = new string[pop.Ids.Length];
            for (var i = 0; i < pop.Ids.Length; i++)
            {
                idParameters[i] = "@id" + i;
                cmd.Parameters.AddWithValue(idParameters[i], pop.Ids[i]);
            }

            cmd.Parameters.AddWithValue("@node", pop.NodeNumber);
            cmd.CommandText =
                $"UPDATE {_schemaName}.{DatabaseConstants.IncomingTable} SET {DatabaseConstants.OwnerId} = 0 WHERE id IN ({string.Join(", ", idParameters)}) AND {DatabaseConstants.OwnerId} = @node AND {DatabaseConstants.Status} = '{EnvelopeStatus.Incoming}'";

            await cmd.ExecuteNonQueryAsync(cancellationToken);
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
        MySqlConnection? fencedConnection, CancellationToken cancellationToken)
    {
        // GH-6340: a fenced pop runs on the lock's connection, which outlives the pop
        var conn = fencedConnection ?? await _dataSource.OpenConnectionAsync(cancellationToken);

        try
        {
            await using var transaction = await conn.BeginTransactionAsync(cancellationToken);

            MySqlCommand CreateCmd(string sql)
            {
                var cmd = conn.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = sql;
                return cmd;
            }

            // Select messages with lock
            var idsToDelete = new List<Guid>();
            var list = new List<Envelope>();

            await using var selectCmd = CreateCmd(_tryPopMessagesDirectlySql);
            selectCmd.Parameters.AddWithValue("@count", count);
            await using (var reader = await selectCmd.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var id = reader.GetGuid(0);
                    var data = (byte[])reader.GetValue(1);

                    idsToDelete.Add(id);

                    try
                    {
                        var e = EnvelopeSerializer.Deserialize(data);
                        list.Add(e);
                    }
                    catch (Exception e)
                    {
                        logger.LogError(e, "Error trying to deserialize Envelope data in MySQL Transport Queue {Queue}, discarding", _queueName);
                        var ping = Envelope.ForPing(Address); // just a stand in
                        list.Add(ping);
                    }
                }
            }

            // Delete the messages we just read
            if (idsToDelete.Any())
            {
                // Build parameterized IN clause
                var paramNames = new string[idsToDelete.Count];
                await using var cmd = CreateCmd("");
                for (int i = 0; i < idsToDelete.Count; i++)
                {
                    paramNames[i] = $"@id{i}";
                    cmd.Parameters.AddWithValue(paramNames[i], idsToDelete[i]);
                }
                cmd.CommandText = $"DELETE FROM {_queueTableName} WHERE id IN ({string.Join(", ", paramNames)})";
                await cmd.ExecuteNonQueryAsync(cancellationToken);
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

    public async Task DeleteExpiredAsync(CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        try
        {
            // GH-6821: keep_until is computed from the application's clock (envelope.DeliverBy), so it expires as
            // that clock reads it rather than as UTC_TIMESTAMP(6) does
            var now = _settings.Clock.GetUtcNow();

            await conn.CreateCommand($@"
DELETE FROM {_queueTableName}
WHERE {DatabaseConstants.KeepUntil} IS NOT NULL
AND {DatabaseConstants.KeepUntil} <= @now")
                .With("now", now)
                .ExecuteNonQueryAsync(cancellationToken);

            await conn.CreateCommand($@"
DELETE FROM {_scheduledTableName}
WHERE {DatabaseConstants.KeepUntil} IS NOT NULL
AND {DatabaseConstants.KeepUntil} <= @now")
                .With("now", now)
                .ExecuteNonQueryAsync(cancellationToken);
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
