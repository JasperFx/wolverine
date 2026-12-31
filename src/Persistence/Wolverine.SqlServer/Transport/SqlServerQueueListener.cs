using JasperFx.Core;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Weasel.Core;
using Weasel.SqlServer;
using Wolverine.Configuration;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Transport;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;
using Wolverine.SqlServer.Util;

namespace Wolverine.SqlServer.Transport;

internal class SqlServerQueueListener : IListener, IReportReceiveLoopHealth, IFencedListener, IReportGlobalPartitionReads
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly SqlServerQueue _queue;
    private readonly IReceiver _receiver;
    private readonly DatabaseSettings _database;
    private readonly string? _databaseName;
    private readonly ILogger<SqlServerQueueListener> _logger;
    // GH-3236: the main poll loop runs on the shared BackgroundReceiveLoop (heartbeat + fault/hung detection).
    private BackgroundReceiveLoop? _loop;
    private readonly DurabilitySettings _settings;
    private Task? _scheduledTask;
    private readonly SqlServerQueueSender _sender;
    private string _tryPopMessagesDirectlySql = null!;
    private SqlServerDurablePop _durablePop = null!;
    private string _moveScheduledToReadyQueueSql = null!;
    private readonly string _deleteExpiredSql;
    private readonly TimeSpan _pollingInterval;

    // GH-7113: an actor slot reads its queue often, but a node waiting for the slot's lock does not
    private readonly TimeSpan _lockRetryInterval;
    private readonly TimeSpan _scheduledPollingInterval;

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

    // GH-5893: lets a test see whether StopAsync waited for the scheduled-message worker
    internal Task? ScheduledWorker => _scheduledTask;

    // GH-6331: null unless this is an exclusive queue and DurabilitySettings.FenceExclusiveDatabaseQueueListeners
    // is on. Every pop then runs through the connection that holds the queue's application lock.
    private readonly SqlServerQueueFence? _fence;

    internal SqlServerQueueFence? Fence => _fence;

    /// <summary>
    ///     GH-6331. Test seam: runs at the start of every poll, after the fence (if any) has been entered and
    ///     before the pop, so a test can freeze a poll while the listener holds its lock.
    /// </summary>
    internal Func<CancellationToken, Task>? BeforePollForTesting { get; set; }

    /// <summary>
    ///     GH-7020. Set on a global partition slot's listener: every read of the queue is reported, so the node that has
    ///     just taken the slot knows when it has read everything that was waiting
    /// </summary>
    public GlobalPartitionCatchUp? CatchUp { get; set; }

    /// <summary>
    ///     GH-7126. Ends the wait for the next read at once. Not while the listener waits for its database lock: the same
    ///     wake-up would end that wait too, and another node may hold the lock
    /// </summary>
    public void ReadAgain()
    {
        if (!FenceStatus.AllowsExclusiveWork()) return;
        _loop?.Wake();
    }

    public async Task<bool> QueueIsEmptyAsync(CancellationToken token)
    {
        await using var conn = _database.CreateSqlConnection();
        await conn.OpenAsync(token);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"select case when exists (select 1 from {_queue.QueueTable.Identifier.QualifiedName}) then 1 else 0 end";
            var exists = await cmd.ExecuteScalarAsync(token);
            return Convert.ToInt32(exists) == 0;
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    public ListenerFenceStatus FenceStatus => _fence?.Status ?? ListenerFenceStatus.NotFenced;
    public string? FenceDescription => _fence?.Description;

    public SqlServerQueueListener(SqlServerQueue queue, IWolverineRuntime runtime, IReceiver receiver)
        : this(queue, runtime, receiver, queue.Parent.Settings, null)
    {
    }

    public SqlServerQueueListener(SqlServerQueue queue, IWolverineRuntime runtime, IReceiver receiver,
        DatabaseSettings database, string? databaseName)
    {
        Address = SqlServerQueue.ToUri(queue.Name, databaseName);
        _queue = queue;
        _receiver = receiver;
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _databaseName = databaseName;
        _logger = runtime.LoggerFactory.CreateLogger<SqlServerQueueListener>();
        _settings = runtime.DurabilitySettings;
        (_pollingInterval, _lockRetryInterval, _scheduledPollingInterval) = DatabaseQueuePolling.For(queue,
            queue.PollingInterval, queue.ScheduledMessagePollingInterval, _settings);

        _sender = new SqlServerQueueSender(queue, database, databaseName);

        var queueTableIdentifier = queue.QueueTable.Identifier;
        var scheduledTableIdentifier = queue.ScheduledTable.Identifier;

        buildSql(queue.ConfiguredLayout);

        _deleteExpiredSql =
            $"delete from {queueTableIdentifier} where {DatabaseConstants.KeepUntil} IS NOT NULL and {DatabaseConstants.KeepUntil} <= @now;delete from {scheduledTableIdentifier} where {DatabaseConstants.KeepUntil} IS NOT NULL and {DatabaseConstants.KeepUntil} <= @now";

        // GH-7056: an actor slot is fenced by default in Balanced mode
        if (_settings.FencesListenerOn(queue) && queue.ListenerScope != ListenerScope.CompetingConsumers)
        {
            _fence = new SqlServerQueueFence(queue, _database, _logger, _settings.DrainTimeout);
        }
    }

    // Ordering (seq under the high-throughput layout, else timestamp with the queue_order tie-breaker) and the
    // reapplied order on the rows DELETE ... OUTPUT hands back live in SqlServerQueueSql, which the queue's own
    // helper methods share. See GH-4862. GH-5192: the configured layout is only a first guess; StartAsync swaps
    // in the layout this database's tables really have, because 7.0 adopts an existing table as it stands.
    private void buildSql(SqlServerQueueLayout layout)
    {
        _tryPopMessagesDirectlySql = SqlServerQueueSql.TryPopDirectly(_queue, layout);
        _durablePop = new SqlServerDurablePop(_queue, layout, _database, Address);
        _moveScheduledToReadyQueueSql =
            SqlServerQueueSql.MoveScheduledToReadyQueue(_queue, layout, _settings.RecoveryBatchSize);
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
    /// GH-5893. Waits for the scheduled-message worker to finish, up to <see cref="DurabilitySettings.DrainTimeout" />,
    /// as the MySQL, Oracle and Sqlite listeners do (GH-5087). <c>SafeDispose()</c> on a Task joins nothing, so
    /// StopAsync used to return while that worker could still be using the database.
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
                "The scheduled message worker for Sql Server queue {Queue} did not stop within {Timeout} during shutdown",
                _queue.Name, _settings.DrainTimeout);
        }
        catch (OperationCanceledException)
        {
            // The worker was cancelled before Task.Run ever started it
        }
        catch (Exception e)
        {
            _logger.LogError(e, "The scheduled message worker for Sql Server queue {Queue} terminated unexpectedly", _queue.Name);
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

    public async Task StartAsync()
    {
        if (_queue.Parent.AutoProvision)
        {
            await _queue.EnsureSchemaExists(_databaseName ?? string.Empty, _database);
        }

        buildSql(await _queue.ResolveLayoutAsync(_databaseName ?? string.Empty, _database));

        _loop = new BackgroundReceiveLoop(Address, _logger, pollOnceAsync, _cancellation.Token, _pollingInterval)
        {
            // GH-6218: a poll cancelled mid-statement at shutdown is a stop, not a failure to log
            IsCancellation = SqlServerCancellation.IsClientCancellation,

            // GH-6803: a permission refusal is not a blip worth retrying every polling interval
            IsNotAuthorized = SqlServerAuthorization.IsNotAuthorized
        };
        _loop.Start();
        _scheduledTask = Task.Run(lookForScheduledMessagesAsync, _cancellation.Token);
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
                    _logger.LogInformation(
                        "Propagated {Number} scheduled messages to Sql Server-backed queue {Queue}", count,
                        _queue.Name);
                }

                await DeleteExpiredAsync(_cancellation.Token);

                failedCount = 0;
            }
            catch (Exception e) when (SqlServerCancellation.IsCancelledBy(e, _cancellation.Token))
            {
                // GH-6218: a statement cancelled mid-flight surfaces as a SqlException, still an orderly stop
                break;
            }
            catch (Exception e)
            {
                failedCount++;
                var pauseTime = failedCount > 5 ? 1.Seconds() : (failedCount * 100).Milliseconds();

                _logger.LogError(e, "Error while trying to propagate scheduled messages from Sql Server Queue {Name}",
                    _queue.Name);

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

    public Task<int> MoveScheduledToReadyQueueAsync(CancellationToken cancellationToken)
    {
        return SqlServerQueueSql.MoveScheduledToReadyQueueAsync(_database, _moveScheduledToReadyQueueSql,
            _settings.Clock.GetUtcNow(), cancellationToken);
    }

    public async Task DeleteExpiredAsync(CancellationToken cancellationToken)
    {
        await using var conn = _database.CreateSqlConnection();
        await conn.OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand(_deleteExpiredSql);

        // GH-6821: keep_until is computed from the application's clock (envelope.DeliverBy), so it expires as that
        // clock reads it rather than as SYSDATETIMEOFFSET() does
        cmd.With("now", _settings.Clock.GetUtcNow());
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        await conn.CloseAsync();
    }

    // One poll-and-process iteration, driven by BackgroundReceiveLoop (which owns the loop task, the
    // log -> backoff -> continue policy on error, the idle delay = _pollingInterval, the heartbeat, and teardown).
    // Returns true when messages were processed (loop continues immediately), false when idle (loop applies its
    // idle delay) — exactly the previous "process, else wait the polling interval" pacing.
    private async Task<bool> pollOnceAsync(CancellationToken token)
    {
        // GH-5015: a pop whose COMMIT outcome was unknown, and whose envelopes could not be released then
        await _durablePop.ReleaseUnconfirmedPopAsync(token);

        var popped = await popAsync(token);

        // GH-6331: another session holds the queue's lock, so nothing was read. GH-7113: tried again after the interval the
        // application polls at, which for an actor slot is longer than the one it reads its queue at
        if (popped == null)
        {
            await _loop!.WaitForWakeupOrTimeoutAsync(_lockRetryInterval, token);
            return true;
        }

        // GH-6777: a batch of nothing but discarded duplicates is not an idle queue, so it does not wait the
        // polling interval
        if (popped.RowCount == 0)
        {
            if (CatchUp is not { IsCaughtUp: false } || _pollingInterval <= GlobalPartitionCatchUp.ReadAgainAfter)
            {
                return false;
            }

            // GH-7108: a slot still catching up is sent its messages through the queue, so it reads again soon after an
            // empty read
            await _loop!.WaitForWakeupOrTimeoutAsync(GlobalPartitionCatchUp.ReadAgainAfter, token);
            return true;
        }

        if (popped.Envelopes.Count > 0)
        {
            await _receiver.ReceivedAsync(this, popped.Envelopes.ToArray());
        }

        return true;
    }

    // Null when nothing was read because this node does not hold the queue's lock
    private async Task<PoppedBatch?> popAsync(CancellationToken token)
    {
        if (_fence == null)
        {
            if (BeforePollForTesting != null) await BeforePollForTesting(token);

            return await readAsync(null, token);
        }

        // GH-6331. No lock, no poll: another session holds it, most likely the node that owned this listener
        // before, and it may still be reading the queue. The loop's idle delay paces the next attempt.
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

    // GH-7020. One read of the queue, reported to the slot's catch-up when there is one
    private async Task<PoppedBatch> readAsync(SqlConnection? fencedConnection, CancellationToken token)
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
            ? await _durablePop.PopAsync(count, _settings.AssignedNodeNumber, _settings.MessageIdentity, _logger,
                fencedConnection, token)
            : PoppedBatch.Of(await tryPopAsync(count, _logger, fencedConnection, token));

        catchUp?.FinishRead(started, popped.RowCount);
        return popped;
    }

    public Task<IReadOnlyList<Envelope>> TryPopAsync(int count, ILogger logger,
        CancellationToken cancellationToken)
    {
        return tryPopAsync(count, logger, null, cancellationToken);
    }

    private async Task<IReadOnlyList<Envelope>> tryPopAsync(int count, ILogger logger,
        SqlConnection? fencedConnection, CancellationToken cancellationToken)
    {
        // GH-6331: a fenced pop runs on the lock's connection, which outlives the pop
        var conn = fencedConnection;
        if (conn == null)
        {
            conn = _database.CreateSqlConnection();
            await conn.OpenAsync(cancellationToken);
        }

        try
        {
            return await fetchAsync(conn, count, logger, cancellationToken);
        }
        finally
        {
            if (fencedConnection == null)
            {
                await conn.DisposeAsync();
            }
        }
    }

    private async Task<IReadOnlyList<Envelope>> fetchAsync(SqlConnection conn, int count, ILogger logger,
        CancellationToken cancellationToken)
    {
        return await conn
            .CreateCommand(_tryPopMessagesDirectlySql)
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
                    logger.LogError(e,
                        "Error trying to deserialize Envelope data in Sql Transport Queue {Queue}, discarding",
                        _queue.Name);
                    return Envelope.ForPing(Address); // just a stand in
                }
            }, cancellationToken);
    }

    public Task<IReadOnlyList<Envelope>> TryPopDurablyAsync(int count, DurabilitySettings settings,
        ILogger logger, CancellationToken cancellationToken)
    {
        // The identity is the runtime's: it decides the inbox table's key, whatever settings the caller passed
        return _durablePop.TryPopAsync(count, settings.AssignedNodeNumber, _settings.MessageIdentity, logger,
            cancellationToken);
    }

    internal SqlServerDurablePop DurablePop => _durablePop;
}
