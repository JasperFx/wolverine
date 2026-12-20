using System.Runtime.ExceptionServices;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Weasel.Core;
using Weasel.Postgresql;
using Wolverine.Configuration;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;

namespace Wolverine.Postgresql.Transport;

internal record UnconfirmedPop(Guid[] Ids, int NodeNumber);

/// <param name="Envelopes">The envelopes to process</param>
/// <param name="RowCount">The rows that left the queue, which also counts the duplicates that were discarded</param>
internal record PoppedBatch(IReadOnlyList<Envelope> Envelopes, int RowCount);

internal class PostgresqlQueueListener : IListener, IReportReceiveLoopHealth, IFencedListener
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly PostgresqlQueue _queue;
    private readonly IReceiver _receiver;
    private readonly NpgsqlDataSource _dataSource;
    private readonly string? _databaseName;
    private readonly ILogger<PostgresqlQueueListener> _logger;
    // GH-3236: the main poll loop runs on the shared BackgroundReceiveLoop (heartbeat + fault/hung detection).
    private BackgroundReceiveLoop? _loop;
    private readonly DurabilitySettings _settings;
    private Task? _scheduledTask;
    private readonly PostgresqlQueueSender _sender;
    private string _tryPopMessagesDirectlySql = null!;
    private readonly string _queueTableName;
    private readonly string _queueName;
    private readonly string _quotedSchemaName;
    private readonly string _scheduledTableName;
    private readonly TimeSpan _pollingInterval;
    private readonly TimeSpan _scheduledPollingInterval;
    private bool _deterministicQueueOrdering;
    private readonly string _queueNotificationKey;
    private IAsyncDisposable? _notificationRegistration;

    // GH-5015: a pop whose COMMIT outcome was unknown and whose release could not run yet
    private UnconfirmedPop? _unconfirmedPop;

    // GH-6331: null unless this is an exclusive queue and DurabilitySettings.FenceExclusiveDatabaseQueueListeners
    // is on. Every pop then runs through the connection that holds the queue's advisory lock.
    private readonly PostgresqlQueueFence? _fence;

    internal PostgresqlQueueFence? Fence => _fence;

    /// <summary>
    ///     GH-6331. Test seam: runs at the start of every poll, after the fence (if any) has been entered and
    ///     before the pop, so a test can freeze a poll while the listener holds its lock.
    /// </summary>
    internal Func<CancellationToken, Task>? BeforePollForTesting { get; set; }

    public ListenerFenceStatus FenceStatus => _fence?.Status ?? ListenerFenceStatus.NotFenced;
    public string? FenceDescription => _fence?.Description;

    /// <summary>
    ///     The resolved interval between passes of the scheduled message loop
    /// </summary>
    internal TimeSpan ScheduledPollingInterval => _scheduledPollingInterval;

    // GH-5893: lets a test see whether StopAsync waited for the scheduled-message worker
    internal Task? ScheduledWorker => _scheduledTask;

    public PostgresqlQueueListener(PostgresqlQueue queue, IWolverineRuntime runtime, IReceiver receiver,
        NpgsqlDataSource dataSource, string? databaseName)
    {
        Address = PostgresqlQueue.ToUri(queue.Name, databaseName);
        _queue = queue;
        _receiver = receiver;
        _dataSource = dataSource;
        _databaseName = databaseName;
        _logger = runtime.LoggerFactory.CreateLogger<PostgresqlQueueListener>();
        _settings = runtime.DurabilitySettings;
        _pollingInterval = queue.PollingInterval ?? _settings.ScheduledJobPollingTime;
        _scheduledPollingInterval = queue.ScheduledMessagePollingInterval ?? _pollingInterval;
        _deterministicQueueOrdering = queue.Parent.EnableDeterministicQueueOrdering;

        _sender = new PostgresqlQueueSender(queue, _dataSource, databaseName, _logger);

        _queueTableName = _queue.QueueTable.Identifier.QualifiedName;
        _scheduledTableName = _queue.ScheduledTable.Identifier.QualifiedName;
        _quotedSchemaName = _queue.Parent.MessageStorageSchemaName.QuoteIdentifier();
        _queueNotificationKey = PostgresqlQueueNotification.Key(queue);

        buildTryPopMessagesDirectlySql();
        _queueName = _queue.Name;

        if (_settings.FenceExclusiveDatabaseQueueListeners && queue.ListenerScope != ListenerScope.CompetingConsumers)
        {
            _fence = new PostgresqlQueueFence(queue, dataSource, _logger, _settings.DrainTimeout);
        }
    }

    // GH-5192: the configured value is only a first guess. StartAsync swaps in the layout this database's
    // queue tables really have, because 7.0 adopts an existing table without queue_order as it stands.
    private void buildTryPopMessagesDirectlySql()
    {
        // DELETE ... RETURNING does not preserve the ordering of the selected rows. Always reapply
        // timestamp order; the sequence tie-breaker is only referenced when its schema is enabled.
        var queueOrderInOrderBy = _deterministicQueueOrdering ? $", {_queueTableName}.{QueueTable.QueueOrderColumn}" : string.Empty;
        var queueOrderInReturning = _deterministicQueueOrdering ? $", {QueueTable.QueueOrderColumn}" : string.Empty;
        var queueOrderInResultOrderBy = _deterministicQueueOrdering ? $", message.{QueueTable.QueueOrderColumn}" : string.Empty;
        _tryPopMessagesDirectlySql = $@"
WITH message AS (
               DELETE
               FROM {_queueTableName}
               WHERE CTID IN (
                   SELECT ctid FROM {_queueTableName}
                   ORDER BY {_queueTableName}.timestamp{queueOrderInOrderBy}
                   LIMIT :COUNT FOR UPDATE SKIP LOCKED
               )
               RETURNING {DatabaseConstants.Body}, timestamp{queueOrderInReturning}
)
SELECT message.{DatabaseConstants.Body} from message ORDER BY message.timestamp{queueOrderInResultOrderBy};
";
    }

    public IHandlerPipeline? Pipeline => _receiver.Pipeline;

    // GH-3236: surface the poll loop's liveness (heartbeat + faulted/hung detection) for EndpointHealthSnapshot.
    public ReceiveLoopStatus ReceiveLoopStatus => _loop?.ReceiveLoopStatus ?? ReceiveLoopStatus.NotStarted;
    public DateTimeOffset? LastReceiveLoopActivityAt => _loop?.LastReceiveLoopActivityAt;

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
        await _cancellation.CancelAsync();
        await releaseNotificationRegistrationAsync();
        if (_loop != null)
        {
            await _loop.DisposeAsync();
        }

        await stopScheduledWorkerAsync();

        if (_fence != null)
        {
            await _fence.ReleaseAsync();
        }
    }

    public Uri Address { get; }

    public async ValueTask StopAsync()
    {
        await _cancellation.CancelAsync();
        await releaseNotificationRegistrationAsync();

        if (_loop != null)
        {
            await _loop.StopAsync(_settings.DrainTimeout);
        }

        await stopScheduledWorkerAsync();

        // GH-6331: only once the poll loop has stopped, so no pop is still running on the lock's connection
        if (_fence != null)
        {
            await _fence.ReleaseAsync();
        }
    }

    /// <summary>
    /// Waits for the scheduled-message worker to finish, up to <see cref="DurabilitySettings.DrainTimeout" />,
    /// as the MySQL, Oracle and Sqlite listeners do (GH-5087). <c>SafeDispose()</c> on a Task joins nothing, so
    /// StopAsync used to return while that worker could still be using the data source. Removing a tenant
    /// (GH-5840) disposes that data source right after the stop, and the worker logged an ObjectDisposedException.
    /// </summary>
    private async Task stopScheduledWorkerAsync()
    {
        if (_scheduledTask == null) return;

        try
        {
            // We own this task (created in StartAsync)
#pragma warning disable VSTHRD003
            await _scheduledTask.WaitAsync(_settings.DrainTimeout);
#pragma warning restore VSTHRD003
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "The scheduled message worker for PostgreSQL queue {Queue} did not stop within {Timeout} during shutdown",
                _queueName, _settings.DrainTimeout);
        }
        catch (OperationCanceledException)
        {
            // The worker was cancelled before Task.Run ever started it
        }
        catch (Exception e)
        {
            _logger.LogError(e, "The scheduled message worker for PostgreSQL queue {Queue} terminated unexpectedly", _queueName);
        }
    }

    /// <summary>
    /// A pause that ends early when the listener stops. Returns false once it is stopping.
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
        // Little bit of randomness to keep each node from hammering the
        // table at the exact same time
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
                    _logger.LogInformation("Propagated {Number} scheduled messages to PostgreSQL-backed queue {Queue}", count, _queueName);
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

                _logger.LogError(e, "Error while trying to propagate scheduled messages from PostgreSQL Queue {Name}",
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
            // GH-4334: same temp-table removal as the durable pop, plus a bound. The move was
            // unbounded -- every due scheduled message promoted in one statement, which on a large
            // backlog is one enormous transaction holding locks the receive path needs. Capped at
            // RecoveryBatchSize per cycle; the poller runs again immediately after a full batch.
            var builder = new BatchBuilder();
            var scheduledOrder = _deterministicQueueOrdering
                ? $", {QueueTable.QueueOrderColumn}"
                : string.Empty;
            var scheduledReturning = _deterministicQueueOrdering
                ? $", {DatabaseConstants.ExecutionTime}, {QueueTable.QueueOrderColumn}"
                : string.Empty;
            var promotionOrder = _deterministicQueueOrdering
                ? $"ORDER BY {DatabaseConstants.ExecutionTime}, {QueueTable.QueueOrderColumn}"
                : string.Empty;
            var parameters = builder.AppendWithParameters($@"
WITH moved AS (
    DELETE FROM {_scheduledTableName} WHERE CTID IN (
        SELECT ctid FROM {_scheduledTableName}
        WHERE {DatabaseConstants.ExecutionTime} <= ?
          AND id NOT IN (SELECT id FROM {_queueTableName})
        ORDER BY {DatabaseConstants.ExecutionTime}{scheduledOrder}
        LIMIT ? FOR UPDATE SKIP LOCKED
    )
    RETURNING id, body, message_type, keep_until{scheduledReturning}
), promoted AS (
    INSERT INTO {_queueTableName} (id, body, message_type, keep_until)
    SELECT id, body, message_type, keep_until FROM moved
    {promotionOrder}
)
SELECT count(*) FROM moved");

            // GH-6181: due as the application's clock reads it, the clock every scheduled time was computed from,
            // rather than the database's now()
            parameters[0].Value = _settings.Clock.GetUtcNow();
            parameters[0].NpgsqlDbType = NpgsqlDbType.TimestampTz;
            parameters[1].Value = _settings.RecoveryBatchSize;
            parameters[1].NpgsqlDbType = NpgsqlDbType.Integer;

            await using var batch = builder.Compile();
            batch.Connection = conn;

            count = (long)(await batch
                .ExecuteScalarAsync(cancellationToken))!;

            if (count > 0 && _queue.Parent.EnableQueueNotifications)
            {
                await PostgresqlQueueNotification.PublishAsync(conn, _queueNotificationKey, _logger,
                    cancellationToken);
            }
        }
        finally
        {
            await conn.CloseAsync();
        }

        return count;
    }

    // One poll-and-process iteration, driven by BackgroundReceiveLoop (which owns the loop task, the
    // log -> backoff -> continue policy on error, the idle delay, the heartbeat, and teardown). Returns true when
    // messages were processed (the busy-path delay below preserves the original pacing), false when idle (the loop
    // applies its idle delay = _pollingInterval).
    private async Task<bool> pollOnceAsync(CancellationToken token)
    {
        if (_unconfirmedPop != null)
        {
            await ReleaseUnconfirmedPopAsync(_logger, token);
        }

        var popped = await popAsync(token);

        if (popped.RowCount == 0)
        {
            return false;
        }

        if (popped.Envelopes.Count > 0)
        {
            await _receiver.ReceivedAsync(this, popped.Envelopes.ToArray());
        }

        if (popped.RowCount >= _queue.MaximumMessagesToReceive)
        {
            // GH-5413: a full batch means more is probably waiting, so poll again without the polling interval
            await waitForRoomAsync(token);
        }
        else
        {
            // Preserve the original post-process pacing, but let a queue notification start the next poll immediately
            await _loop!.WaitForWakeupOrTimeoutAsync(_pollingInterval, token);
        }

        return true;
    }

    private static readonly TimeSpan FullBatchPause = 250.Milliseconds();
    private static readonly TimeSpan RoomCheckInterval = 10.Milliseconds();

    /// <summary>
    /// The pause between two full batches. It used to be a flat 250ms, which capped a listener at four batches a
    /// second however fast its handlers were. Now the next poll starts at once while the receiver holds no more than
    /// <see cref="BufferingLimits.Restart" /> messages. With more than that the handlers are behind, so the listener
    /// leaves the rows in the queue for other nodes until they catch up, for at most the same 250ms as before.
    /// </summary>
    private async Task waitForRoomAsync(CancellationToken token)
    {
        if (_receiver is not IHasQueueDepth receiver) return;

        var started = TimeProvider.System.GetTimestamp();
        while (receiver.QueueCount > _queue.BufferingLimits.Restart &&
               TimeProvider.System.GetElapsedTime(started) < FullBatchPause)
        {
            // A queue notification still starts the next poll immediately
            if (await _loop!.WaitForWakeupOrTimeoutAsync(RoomCheckInterval, token)) return;
        }
    }

    private async Task<PoppedBatch> popAsync(CancellationToken token)
    {
        if (_fence == null)
        {
            if (BeforePollForTesting != null) await BeforePollForTesting(token);

            return _queue.Mode == EndpointMode.Durable
                ? await tryPopDurablyAsync(_queue.MaximumMessagesToReceive, _settings, _logger, null, token)
                : await tryPopAsync(_queue.MaximumMessagesToReceive, _logger, null, token);
        }

        // GH-6331. No lock, no poll: another session holds it, most likely the node that owned this listener
        // before, and it may still be reading the queue. The loop's idle delay paces the next attempt.
        var connection = await _fence.EnterAsync(token);
        if (connection == null) return new PoppedBatch([], 0);

        Exception? failure = null;
        try
        {
            if (BeforePollForTesting != null) await BeforePollForTesting(token);

            // Through the lock's own session: if that session has died, its lock has gone with it, and so has
            // any chance of this pop running
            return _queue.Mode == EndpointMode.Durable
                ? await tryPopDurablyAsync(_queue.MaximumMessagesToReceive, _settings, _logger, connection, token)
                : await tryPopAsync(_queue.MaximumMessagesToReceive, _logger, connection, token);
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

    public async Task<IReadOnlyList<Envelope>> TryPopDurablyAsync(int count, DurabilitySettings settings,
        ILogger logger, CancellationToken cancellationToken)
    {
        return (await tryPopDurablyAsync(count, settings, logger, null, cancellationToken)).Envelopes;
    }

    private async Task<PoppedBatch> tryPopDurablyAsync(int count, DurabilitySettings settings,
        ILogger logger, NpgsqlConnection? fencedConnection, CancellationToken cancellationToken)
    {
        var builder = new BatchBuilder();

        // GH-4334: one CTE instead of create-temp-table / delete / insert / select. The old shape
        // created and dropped `temp_pop_{queue}` on EVERY poll of every queue -- a pg_class and
        // pg_attribute insert-and-delete per poll (catalog churn), and a fresh relation each time
        // means the plan is never reused. This is the same DELETE ... RETURNING shape the
        // non-durable pop above already uses, extended with the inbox insert as a second CTE.
        // The ORDER BY in the row selection only chooses the batch; DELETE ... RETURNING does not
        // keep that order. The persistent sequence is included only for installations that opted in.
        var queueOrderInOrderBy = _deterministicQueueOrdering
            ? $", {_queueTableName}.{QueueTable.QueueOrderColumn}"
            : string.Empty;
        var queueOrderInReturning = _deterministicQueueOrdering
            ? $", {QueueTable.QueueOrderColumn}"
            : string.Empty;
        var queueOrderInResultOrderBy = _deterministicQueueOrdering
            ? $", popped.{QueueTable.QueueOrderColumn}"
            : string.Empty;
        // GH-5411: an envelope the inbox already holds is skipped rather than failing the whole batch with a
        // unique violation, which rolled every other envelope of the batch back onto the queue on every poll
        // for as long as the earlier row lived. The probe matches the inbox's identity (the received_at joins
        // it only under IdAndDestination) and also catches a Handled row of a partitioned inbox, whose key
        // includes the status. ON CONFLICT covers a concurrent insert the probe's snapshot cannot see.
        // This probe looks up the batch's own ids only. It replaced a separate delete of every queue row the inbox
        // already held, which joined the whole queue to the whole inbox on each poll.
        var parameters = builder.AppendWithParameters($@"
WITH popped AS (
    DELETE FROM {_queueTableName}
    WHERE CTID IN (
        SELECT ctid FROM {_queueTableName}
        ORDER BY {_queueTableName}.timestamp{queueOrderInOrderBy}
        LIMIT ? FOR UPDATE SKIP LOCKED
    )
    RETURNING {DatabaseConstants.Id}, {DatabaseConstants.Body}, {DatabaseConstants.MessageType}, {DatabaseConstants.KeepUntil}, timestamp{queueOrderInReturning}
), inserted AS (
    INSERT INTO {_quotedSchemaName}.{DatabaseConstants.IncomingTable}
        (id, status, owner_id, body, message_type, received_at, keep_until)
    SELECT id, 'Incoming', ?, body, message_type, '{Address}', keep_until FROM popped
    WHERE NOT EXISTS (SELECT 1 FROM {_quotedSchemaName}.{DatabaseConstants.IncomingTable} existing WHERE {alreadyInTheInbox("existing", "popped")})
    ON CONFLICT DO NOTHING
    RETURNING {DatabaseConstants.Id}
)
SELECT popped.{DatabaseConstants.Id}, popped.{DatabaseConstants.Body}, inserted.{DatabaseConstants.Id} IS NULL
FROM popped LEFT JOIN inserted ON inserted.{DatabaseConstants.Id} = popped.{DatabaseConstants.Id}
ORDER BY popped.timestamp{queueOrderInResultOrderBy}");

        parameters[0].Value = count;
        parameters[0].NpgsqlDbType = NpgsqlDbType.Integer;
        parameters[1].Value = settings.AssignedNodeNumber;
        parameters[1].NpgsqlDbType = NpgsqlDbType.Integer;

        await using var batch = builder.Compile();

        var batchIds = new List<Guid>();
        var list = new List<Envelope>();
        var rowCount = 0;
        Exception? commitFailure = null;

        // GH-6331: a fenced pop runs on the lock's connection, which outlives the pop
        var conn = fencedConnection ?? await _dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            // Keep the queue delete and inbox insert uncommitted until the client has read and
            // materialized the complete result. With an implicit transaction, PostgreSQL can commit
            // the pop before the client receives the response; a read timeout then strands inbox rows
            // under this live node because the listener never received the envelopes to process. A
            // failure before the COMMIT rolls the pop back, and the rows stay in the queue.
            await using var transaction = await conn.BeginTransactionAsync(cancellationToken);
            batch.Connection = conn;
            batch.Transaction = transaction;

            await using (var reader = await batch.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    rowCount++;
                    var id = await reader.GetFieldValueAsync<Guid>(0, cancellationToken);

                    // GH-5411: the inbox already holds this envelope, say from an earlier delivery received at
                    // another address. It has left the queue, and nothing was inserted for it.
                    if (await reader.GetFieldValueAsync<bool>(2, cancellationToken))
                    {
                        logger.LogInformation(
                            "Discarding a duplicate delivery of envelope {EnvelopeId} at {Uri}, which the inbox already holds",
                            id, Address);
                        continue;
                    }

                    batchIds.Add(id);
                    var data = await reader.GetFieldValueAsync<byte[]>(1, cancellationToken);
                    try
                    {
                        var e = EnvelopeSerializer.Deserialize(data);
                        list.Add(e);
                    }
                    catch (Exception e)
                    {
                        logger.LogError(e, "Error trying to deserialize Envelope data in Sql Transport Queue {Queue}, discarding", _queueName);
                        var ping = Envelope.ForPing(Address); // just a stand in
                        list.Add(ping);
                    }
                }
            }

            try
            {
                await transaction.CommitAsync(cancellationToken);
            }
            catch (Exception e)
            {
                // The server may have committed even though the client did not receive COMMIT's reply.
                // The batch is released after the transaction and connection are disposed below: the
                // release waits on this transaction's row locks, so it must not run while we still hold it.
                commitFailure = e;
            }
        }
        finally
        {
            // Closing never decides the outcome. A close failure after a confirmed COMMIT must not
            // discard a batch this node now owns, and one after an earlier failure must not replace
            // the exception that explains it.
            try
            {
                if (fencedConnection == null)
                {
                    await conn.DisposeAsync();
                }
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Error closing the connection after a durable pop from PostgreSQL queue {Queue}",
                    _queueName);
            }
        }

        if (commitFailure != null)
        {
            if (batchIds.Count > 0)
            {
                _unconfirmedPop = new UnconfirmedPop(batchIds.ToArray(), settings.AssignedNodeNumber);
                try
                {
                    await ReleaseUnconfirmedPopAsync(logger, CancellationToken.None);
                }
                catch (Exception e)
                {
                    // Kept in _unconfirmedPop: the receive loop tries again before its next poll, so a
                    // database that is still unreachable here does not strand the batch
                    logger.LogError(e,
                        "Error releasing PostgreSQL queue batch {Queue} for recovery after a pop commit failure. Retrying before the next poll",
                        _queueName);
                }
            }

            ExceptionDispatchInfo.Capture(commitFailure).Throw();
        }

        return new PoppedBatch(list, rowCount);
    }

    /// <summary>
    /// Release the batch of a pop whose COMMIT outcome is unknown to inbox recovery (owner_id = 0). The
    /// first statement locks the batch's ids in the queue table. That waits out the pop's transaction if
    /// the server is still committing it -- a slow commit is exactly the disk stall that loses the reply,
    /// and an UPDATE on the inbox alone would not see the uncommitted rows, match nothing, and leave them
    /// stranded once the commit landed. Once the lock returns the move has either committed (the update
    /// releases the inbox rows) or rolled back (the rows are back in the queue and nothing matches).
    /// </summary>
    private string alreadyInTheInbox(string existing, string popped)
    {
        var identity = $"{existing}.{DatabaseConstants.Id} = {popped}.{DatabaseConstants.Id}";
        return _settings.MessageIdentity == MessageIdentity.IdAndDestination
            ? $"{identity} AND {existing}.{DatabaseConstants.ReceivedAt} = '{Address}'"
            : identity;
    }

    internal async Task ReleaseUnconfirmedPopAsync(ILogger logger, CancellationToken cancellationToken)
    {
        if (_unconfirmedPop is not { } pop) return;

        var builder = new BatchBuilder();
        var lockParameters = builder.AppendWithParameters($"SELECT id FROM {_queueTableName} WHERE id = ANY(?) FOR UPDATE");
        lockParameters[0].Value = pop.Ids;
        lockParameters[0].NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid;
        builder.StartNewCommand();
        var releaseParameters = builder.AppendWithParameters($@"
UPDATE {_quotedSchemaName}.{DatabaseConstants.IncomingTable}
SET {DatabaseConstants.OwnerId} = 0
WHERE {DatabaseConstants.Id} = ANY(?)
  AND {DatabaseConstants.Status} = 'Incoming'
  AND {DatabaseConstants.OwnerId} = ?
  AND {DatabaseConstants.ReceivedAt} = ?");
        releaseParameters[0].Value = pop.Ids;
        releaseParameters[0].NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid;
        releaseParameters[1].Value = pop.NodeNumber;
        releaseParameters[1].NpgsqlDbType = NpgsqlDbType.Integer;
        releaseParameters[2].Value = Address.ToString();
        releaseParameters[2].NpgsqlDbType = NpgsqlDbType.Varchar;

        await using var batch = builder.Compile();
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            batch.Connection = conn;
            await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                // the locked queue rows of a pop that rolled back
            }

            await reader.CloseAsync();
            var released = batch.BatchCommands[1].RecordsAffected;

            _unconfirmedPop = null;

            if (released > 0)
            {
                logger.LogWarning(
                    "Released {Count} committed messages from PostgreSQL queue {Queue} for inbox recovery after a post-read commit failure",
                    released, _queueName);
            }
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
        NpgsqlConnection? fencedConnection, CancellationToken cancellationToken)
    {
        // GH-6331: a fenced pop runs on the lock's connection, which outlives the pop
        var conn = fencedConnection ?? await _dataSource.OpenConnectionAsync(cancellationToken);

        try
        {
            var envelopes = await conn.CreateCommand(_tryPopMessagesDirectlySql)
                .With("count", count)
                .FetchListAsync<Envelope>(async reader =>
                {
                    var data = await reader.GetFieldValueAsync<byte[]>(0, cancellationToken);
                    try
                    {
                        return EnvelopeSerializer.Deserialize(data);
                    }
                    catch (Exception e)
                    {
                        logger.LogError(e, "Error trying to deserialize Envelope data in PostgreSQL Transport Queue {Queue}, discarding", _queueName);
                        return Envelope.ForPing(Address); // just a stand in
                    }
                }, cancellation: cancellationToken);

            return new PoppedBatch(envelopes, envelopes.Count);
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
            var builder = new BatchBuilder();
            builder.Append($"delete from {_queueTableName} where {DatabaseConstants.KeepUntil} IS NOT NULL and {DatabaseConstants.KeepUntil} <= now()");
            builder.StartNewCommand();
            builder.Append($"delete from {_queue.ScheduledTable.Identifier} where {DatabaseConstants.KeepUntil} IS NOT NULL and {DatabaseConstants.KeepUntil} <= now()");
            await using var batch = builder.Compile();

            batch.Connection = conn;

            await batch.ExecuteNonQueryAsync(cancellationToken);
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

        _deterministicQueueOrdering = await _queue.UsesQueueOrderingAsync(_databaseName ?? string.Empty, _dataSource);
        buildTryPopMessagesDirectlySql();

        if (_queue.Parent.EnableQueueNotifications)
        {
            _notificationRegistration = await _queue.Parent.QueueNotificationManager.RegisterAsync(
                _dataSource, _databaseName ?? "default", _queueNotificationKey, () => _loop?.Wake(), _logger,
                _cancellation.Token);
        }

        _loop = new BackgroundReceiveLoop(Address, _logger, pollOnceAsync, _cancellation.Token, _pollingInterval);
        _loop.Start();
        _scheduledTask = Task.Run(lookForScheduledMessagesAsync, _cancellation.Token);
    }

    private async ValueTask releaseNotificationRegistrationAsync()
    {
        var registration = Interlocked.Exchange(ref _notificationRegistration, null);
        if (registration != null)
        {
            await registration.DisposeAsync();
        }
    }
}
