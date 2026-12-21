using System.Data.Common;
using System.Globalization;
using JasperFx.Core;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Weasel.Core;
using Wolverine.Configuration;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Transport;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;

namespace Wolverine.Sqlite.Transport;

internal class SqliteQueueListener : IListener
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly SqliteQueue _queue;
    private readonly IReceiver _receiver;
    private readonly DbDataSource _dataSource;
    private readonly string? _databaseName;
    private readonly ILogger<SqliteQueueListener> _logger;
    private Task? _task;
    private readonly DurabilitySettings _settings;
    private Task? _scheduledTask;
    private readonly SqliteQueueSender _sender;
    private readonly string _queueTableName;
    private readonly string _queueName;
    private readonly string _scheduledTableName;
    private readonly TimeSpan _pollingInterval;
    private readonly TimeSpan _scheduledPollingInterval;
    private readonly SqliteMessageStore? _store;
    private readonly string _incomingTableName;
    private readonly string _selectReadySql;
    private readonly string _moveScheduledToReadySql;
    private readonly bool _deterministicQueueOrdering;

    /// <summary>
    ///     The resolved interval between passes of the scheduled message loop
    /// </summary>
    internal TimeSpan ScheduledPollingInterval => _scheduledPollingInterval;

    public SqliteQueueListener(SqliteQueue queue, IWolverineRuntime runtime, IReceiver receiver,
        DbDataSource dataSource, string? databaseName)
    {
        Address = SqliteQueue.ToUri(queue.Name, databaseName);
        _queue = queue;
        _receiver = receiver;
        _dataSource = dataSource;
        _databaseName = databaseName;
        _logger = runtime.LoggerFactory.CreateLogger<SqliteQueueListener>();
        _settings = runtime.DurabilitySettings;
        _pollingInterval = queue.PollingInterval ?? _settings.ScheduledJobPollingTime;
        _scheduledPollingInterval = queue.ScheduledMessagePollingInterval ?? _pollingInterval;

        _sender = new SqliteQueueSender(queue, _dataSource, databaseName);

        _queueTableName = _queue.QueueTable.Identifier.QualifiedName;
        _scheduledTableName = _queue.ScheduledTable.Identifier.QualifiedName;

        _queueName = _queue.Name;

        // GH-4758: the durable dequeue writes the inbox row itself, so it needs the incoming table under
        // whatever prefix the message store's schema name applies on SQLite (GH-3943). Exactly the lookup
        // SqliteQueueSender already makes for the outgoing table.
        _store = queue.Parent.Store;
        _incomingTableName = _store?.TableNameFor(DatabaseConstants.IncomingTable)
                             ?? DatabaseConstants.IncomingTable;

        // GH-4862: rows are read back in this order and handed to the receiver in it. The timestamp
        // default is datetime('now'), which only has one-second precision, so ties are the normal case;
        // the rowid tie-breaker is only used when the application opted in (it comes with an index).
        _deterministicQueueOrdering = queue.Parent.EnableDeterministicQueueOrdering;
        var queueOrderInOrderBy = _deterministicQueueOrdering ? $", {QueueTable.QueueOrderColumn}" : string.Empty;
        _selectReadySql = $@"
                        SELECT {DatabaseConstants.Id}, {DatabaseConstants.Body}
                        FROM {_queueTableName}
                        ORDER BY timestamp{queueOrderInOrderBy}
                        LIMIT {_queue.MaximumMessagesToReceive}
                    ";

        // GH-4862: INSERT ... SELECT assigns the new ready rows their rowids in the SELECT's order, so
        // ordering the SELECT is what carries execution order into the ready table. All the promoted
        // rows get the same timestamp, so with the opt-in rowid tie-breaker they pop in this order too.
        var promotionOrder = _deterministicQueueOrdering
            ? $"{DatabaseConstants.ExecutionTime}, {QueueTable.QueueOrderColumn}"
            : DatabaseConstants.ExecutionTime;
        _moveScheduledToReadySql = $@"
                INSERT INTO {_queueTableName} (id, body, message_type)
                SELECT id, body, message_type
                FROM {_scheduledTableName}
                WHERE julianday(execution_time) <= @cutoff
                AND id NOT IN (SELECT id FROM {_queueTableName})
                ORDER BY {promotionOrder}
            ";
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
                "The polling workers for SQLite queue {Queue} did not stop within {Timeout} during shutdown",
                _queueName, _settings.DrainTimeout);
        }
        catch (OperationCanceledException)
        {
            // A worker cancelled before Task.Run ever started it
        }
        catch (Exception e)
        {
            _logger.LogError(e, "A polling worker for SQLite queue {Queue} terminated unexpectedly", _queueName);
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
                    _logger.LogInformation(
                        "Propagated {Number} scheduled messages to SQLite-backed queue {Queue}", count, _queueName);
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

                _logger.LogError(e, "Error while trying to propagate scheduled messages from SQLite Queue {Name}",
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

    public Task<long> MoveScheduledToReadyQueueAsync(CancellationToken cancellationToken)
    {
        return MoveScheduledToReadyQueueAsync(null, cancellationToken);
    }

    /// <summary>
    ///     Promotes the scheduled messages due at <paramref name="cutoff"/> (a julianday value, computed once per
    ///     call when null). The INSERT and the DELETE must use the same cutoff: julianday('now') is evaluated per
    ///     statement, so a message that came due between the two was deleted without ever being promoted.
    ///     GH-6181: when null, the cutoff is the application's clock (<see cref="DurabilitySettings.Clock" />), the
    ///     clock every scheduled time was computed from, rather than the database's own 'now'
    /// </summary>
    internal async Task<long> MoveScheduledToReadyQueueAsync(double? cutoff, CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        long count = 0;

        try
        {
            // SQLite doesn't support complex CTEs like PostgreSQL, so we use a simpler approach
            var tx = await conn.BeginTransactionAsync(cancellationToken);

            if (cutoff == null)
            {
                await using var nowCommand = conn.CreateCommand();
                nowCommand.Transaction = tx;
                nowCommand.CommandText = "SELECT julianday(@now)";
                nowCommand.With("now",
                    _settings.Clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fffffff",
                        CultureInfo.InvariantCulture));
                cutoff = Convert.ToDouble(await nowCommand.ExecuteScalarAsync(cancellationToken));
            }

            // Move scheduled messages that are ready
            await using var moveCommand = conn.CreateCommand();
            moveCommand.Transaction = tx;
            moveCommand.CommandText = _moveScheduledToReadySql;
            moveCommand.With("cutoff", cutoff.Value);

            await moveCommand.ExecuteNonQueryAsync(cancellationToken);

            // Delete moved messages from scheduled table
            await using var deleteCommand = conn.CreateCommand();
            deleteCommand.Transaction = tx;
            deleteCommand.CommandText = $@"
                DELETE FROM {_scheduledTableName}
                WHERE julianday(execution_time) <= @cutoff
            ";
            deleteCommand.With("cutoff", cutoff.Value);

            count = await deleteCommand.ExecuteNonQueryAsync(cancellationToken);

            await tx.CommitAsync(cancellationToken);
        }
        finally
        {
            await conn.CloseAsync();
        }

        return count;
    }

    public async Task DeleteExpiredAsync(CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // GH-6821: keep_until is computed from the application's clock (envelope.DeliverBy), so it expires as that
        // clock reads it rather than as julianday('now') does
        await conn.CreateCommand($"delete from {_queueTableName} where keep_until is not null and julianday(keep_until) < julianday(@now)")
            .With("now", _settings.Clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fffffff",
                CultureInfo.InvariantCulture))
            .ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task StartAsync()
    {
        _task = Task.Run(tryPopMessages, _cancellation.Token);
        _scheduledTask = Task.Run(lookForScheduledMessagesAsync, _cancellation.Token);

        await Task.CompletedTask;
    }

    private async Task tryPopMessages()
    {
        if (!await pauseAsync(_settings.FirstNodeReassignmentExecution))
        {
            return;
        }

        var failedCount = 0;

        while (!_cancellation.Token.IsCancellationRequested)
        {
            try
            {
                // GH-4758: a durable listener must not expose an envelope to the receiver until the inbox
                // row for it is committed. The buffered path keeps the destructive dequeue it has always
                // had -- it asked for no durability and must not pay for any.
                var popped = _queue.Mode == EndpointMode.Durable
                    ? await popDurablyAsync(_cancellation.Token)
                    : PoppedBatch.Of(await TryPopAsync(_cancellation.Token));

                if (popped.Envelopes.Count > 0)
                {
                    // GH-5087. The whole batch goes to the receiver even if a stop arrives part way through:
                    // these rows have already left the queue table. StopAsync waits for this, and the receiver
                    // is not latched until it returns, so a shutdown drain defers whatever it is still holding.
                    foreach (var envelope in popped.Envelopes)
                    {
                        await _receiver.ReceivedAsync(this, envelope);
                    }
                }

                // GH-6777, as the other database queues: a full batch means more is probably waiting, so the next
                // poll starts as soon as the handlers have room (FullBatchPacing), counted by the rows that left
                // the queue. A batch that was nothing but duplicates the inbox already held handed the receiver
                // nothing and was taken for an idle queue, a whole polling interval with a backlog still queued.
                // And a non-empty batch no longer polls again whatever the receiver is holding, which could run a
                // fast pop past BufferingLimits.Maximum (P19).
                if (popped.RowCount >= _queue.MaximumMessagesToReceive)
                {
                    await FullBatchPacing.PaceAfterFullBatchAsync(_receiver, _queue.BufferingLimits,
                        _cancellation.Token);
                }
                else
                {
                    if (popped.RowCount == 0)
                    {
                        // Opportunistically promote due scheduled messages when the ready queue is empty.
                        // This keeps delayed delivery responsive even if the background scheduler is delayed.
                        await MoveScheduledToReadyQueueAsync(_cancellation.Token);
                    }

                    await Task.Delay(_pollingInterval, _cancellation.Token);
                }

                failedCount = 0;
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                failedCount++;
                var pauseTime = failedCount > 5 ? 1.Seconds() : (failedCount * 250).Milliseconds();

                _logger.LogError(e, "Error trying to pop messages from SQLite queue {Name}", _queueName);

                if (!await pauseAsync(pauseTime))
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// The buffered dequeue: select a batch and delete it in one transaction. Nothing is written to the
    /// inbox, because a <see cref="EndpointMode.BufferedInMemory" /> listener did not ask for durability.
    /// </summary>
    public async Task<IReadOnlyList<Envelope>> TryPopAsync(CancellationToken token)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(token).ConfigureAwait(false);

        try
        {
            await using var tx = await conn.BeginTransactionAsync(token);

            var rows = await readReadyRowsAsync(conn, tx, token);
            if (rows.Count == 0)
            {
                await tx.RollbackAsync(token);
                return [];
            }

            await deleteRowsAsync(conn, tx, rows, token);
            await tx.CommitAsync(token);

            return deserialize(rows, null);
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    /// <summary>
    /// GH-4758. The durable dequeue. Moving the selected rows out of the queue table and into the message
    /// store's incoming-envelope table happens in ONE transaction, so there is no committed state in which
    /// the queue row is gone, no inbox row exists, and a handler is running from memory alone. That state
    /// was reachable before: <see cref="SqliteQueue" /> implements <c>IDatabaseBackedEndpoint</c>, which
    /// tells <c>DurableReceiver</c> the transport has already persisted the envelope and to skip its own
    /// inbox INSERT -- a promise this listener did not keep.
    /// </summary>
    /// <remarks>
    /// <para>On write concurrency: Microsoft.Data.Sqlite's <c>BeginTransaction</c> defaults to
    /// <c>deferred: false</c>, i.e. <c>BEGIN IMMEDIATE</c>, so the database's single write lock is taken
    /// HERE rather than at the first write statement. That is what makes it safe to put the SELECT, the
    /// DELETE and the INSERT in one transaction: a DEFERRED transaction that reads and then writes has to
    /// upgrade its lock, and SQLite answers a contended upgrade with SQLITE_BUSY that no <c>busy_timeout</c>
    /// can wait out. At BEGIN the busy handler does apply, so a second listener (or any other writer in the
    /// process) simply waits its turn -- <c>SqliteConnection.DefaultTimeout</c>, 30 seconds by default --
    /// and a genuine timeout surfaces as the backoff-and-retry in <c>tryPopMessages</c> with every queue row
    /// still in place. SQLite has no <c>FOR UPDATE SKIP LOCKED</c>, and with one writer at a time it needs
    /// none: concurrent listeners serialize rather than interleave.</para>
    ///
    /// <para>On idempotency: the inbox row is written with <c>status = 'Incoming'</c> and
    /// <c>owner_id = </c> this node's assigned number, exactly as the PostgreSQL and SQL Server durable pops
    /// do. The recovery sweep only reclaims rows at <c>owner_id = 0</c>
    /// (<c>LoadPageOfGloballyOwnedIncomingAsync</c>), so the local listener and the sweep cannot both claim
    /// the same envelope. Ownership is released back to 0 on a clean drain, or by the dead-node sweep.</para>
    /// </remarks>
    public async Task<IReadOnlyList<Envelope>> TryPopDurablyAsync(CancellationToken token)
    {
        return (await popDurablyAsync(token)).Envelopes;
    }

    /// <summary>
    /// The durable pop, with the number of rows that left the queue: the duplicates it dropped count too (GH-6777)
    /// </summary>
    internal async Task<PoppedBatch> popDurablyAsync(CancellationToken token)
    {
        if (_store == null)
        {
            throw new InvalidOperationException(
                $"The SQLite queue at {Address} is listening in durable mode, but no SQLite message store is registered to hold its incoming envelopes");
        }

        await using var conn = await _dataSource.OpenConnectionAsync(token).ConfigureAwait(false);

        try
        {
            await using var tx = await conn.BeginTransactionAsync(token);

            var rows = await readReadyRowsAsync(conn, tx, token);
            if (rows.Count == 0)
            {
                await tx.RollbackAsync(token);
                return PoppedBatch.Empty;
            }

            // Delete by the raw id text read back from the row rather than by the deserialized envelope's
            // Guid. A body we cannot deserialize then still leaves the queue instead of being re-selected
            // forever, and no Guid rendering has to agree with the text the sender wrote.
            await deleteRowsAsync(conn, tx, rows, token);

            // The guard PostgreSQL and SQL Server apply as a pre-delete (GH-4316): a queue row whose
            // envelope is ALREADY in this address's inbox must not be inserted a second time. It gets back
            // onto the queue when a latched receiver defers an already-persisted envelope. Those rows are
            // dropped -- deleted from the queue above and not re-offered -- exactly as theirs are.
            //
            // Probed against the batch's own ids rather than, as theirs do, against every inbox row for this
            // address. The result is the same and the cost is not: on SQLite this runs inside a lock over the
            // whole database file, with one writer for the entire application, so a scan of the inbox here
            // stalls every other write in the process. Keyed on the id, so it is a primary-key lookup
            // bounded by MaximumMessagesToReceive. Same reasoning as the bounded reaps in
            // SqliteMessageStore (GH-4567).
            var alreadyInboxed = await findAlreadyInboxedAsync(conn, tx, rows, token);

            var envelopes = deserialize(rows, alreadyInboxed);
            foreach (var envelope in envelopes)
            {
                envelope.Status = EnvelopeStatus.Incoming;
                envelope.OwnerId = _settings.AssignedNodeNumber;

                // GH-4288: tells DurableReceiver this envelope is already in the inbox, so no path through
                // it -- including the latched one -- writes a second row.
                envelope.WasPersistedInInbox = true;
            }

            if (envelopes.Count > 0)
            {
                // The store's own inbox INSERT, on this transaction. Reused rather than hand-written so the
                // columns and the parameter binding cannot drift from every other inbox write -- which
                // matters more here than it looks: the inbox matches ids with `where id = @id` bound as a
                // Guid, and Microsoft.Data.Sqlite renders that UPPER case, while the queue tables hold
                // lower-case text. An `insert ... select id from queue` would have written rows that
                // mark-as-handled could never retire.
                await _store.StoreIncomingAsync(tx, envelopes.ToArray());
            }

            await tx.CommitAsync(token);

            return new PoppedBatch(envelopes, rows.Count);
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    private async Task<List<(string RawId, byte[] Body)>> readReadyRowsAsync(DbConnection conn, DbTransaction tx,
        CancellationToken token)
    {
        await using var cmd = conn.CreateCommand(_selectReadySql);
        cmd.Transaction = tx;

        var rows = new List<(string, byte[])>();

        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            rows.Add((reader.GetString(0), (byte[])reader.GetValue(1)));
        }

        await reader.CloseAsync();

        return rows;
    }

    private async Task deleteRowsAsync(DbConnection conn, DbTransaction tx,
        IReadOnlyList<(string RawId, byte[] Body)> rows, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;

        var placeholders = new string[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            placeholders[i] = $"@id{i}";
            cmd.With($"id{i}", rows[i].RawId);
        }

        cmd.CommandText =
            $"DELETE FROM {_queueTableName} WHERE {DatabaseConstants.Id} IN ({string.Join(", ", placeholders)})";

        await cmd.ExecuteNonQueryAsync(token);
    }

    /// <summary>
    /// The ids in this batch that already have an inbox row at this listener's address, as lower-case text.
    /// The <c>lower()</c> is not decoration: the transport tables hold ids as lower-case "D" text (the
    /// sender binds a string), while the inbox holds whatever Microsoft.Data.Sqlite renders a Guid parameter
    /// as, which is UPPER case.
    /// </summary>
    private async Task<HashSet<string>> findAlreadyInboxedAsync(DbConnection conn, DbTransaction tx,
        IReadOnlyList<(string RawId, byte[] Body)> rows, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;

        var placeholders = new string[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            placeholders[i] = $"@id{i}";
            cmd.With($"id{i}", rows[i].RawId.ToLowerInvariant());
        }

        // GH-5411: matches the inbox's identity. Under IdOnly the inbox key is the id alone, so an envelope handled
        // after being received at ANOTHER address is a duplicate here too: inserting it would fail the store's
        // INSERT with a unique violation and roll the whole batch back onto the queue on every poll.
        cmd.CommandText =
            $"select lower({DatabaseConstants.Id}) from {_incomingTableName} where lower({DatabaseConstants.Id}) in ({string.Join(", ", placeholders)})";
        if (_settings.MessageIdentity == MessageIdentity.IdAndDestination)
        {
            cmd.CommandText += $" and {DatabaseConstants.ReceivedAt} = @address";
            cmd.With("address", Address.ToString());
        }

        var found = new HashSet<string>();

        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            found.Add(reader.GetString(0));
        }

        await reader.CloseAsync();

        return found;
    }

    private List<Envelope> deserialize(IReadOnlyList<(string RawId, byte[] Body)> rows,
        HashSet<string>? skip)
    {
        var envelopes = new List<Envelope>(rows.Count);

        foreach (var row in rows)
        {
            if (skip != null && skip.Contains(row.RawId.ToLowerInvariant()))
            {
                _logger.LogInformation(
                    "Discarding a duplicate delivery of envelope {EnvelopeId} at {Uri}, which the inbox already holds",
                    row.RawId, Address);
                continue;
            }

            try
            {
                var envelope = EnvelopeSerializer.Deserialize(row.Body);

                // Destination is persisted as received_at and is half of the inbox identity under
                // MessageIdentity.IdAndDestination, so the durable pop has to stamp it BEFORE its insert.
                // MarkReceived sets the same value from the listener's address once the receiver takes the
                // envelope, which is why the buffered path never needed it explicitly.
                envelope.Destination = Address;

                envelopes.Add(envelope);
            }
            catch (Exception e)
            {
                // The row has already been deleted in this transaction. Nothing can execute an envelope we
                // cannot read, and writing it to the inbox would only strand a row no handler ever retires.
                _logger.LogError(e,
                    "Error trying to deserialize Envelope data for {Id} in SQLite Transport Queue {Queue}, discarding",
                    row.RawId, _queueName);
            }
        }

        return envelopes;
    }
}
