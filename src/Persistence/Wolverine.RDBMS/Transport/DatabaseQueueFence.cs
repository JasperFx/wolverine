using System.Data;
using System.Data.Common;
using Microsoft.Extensions.Logging;
using Wolverine.Transports;

namespace Wolverine.RDBMS.Transport;

/// <summary>
/// GH-6331. The database's half of an exclusive database queue listener's ownership. The leader assigns an
/// exclusive listener to one node, but a node that is hung or cut off from the leader, and not from the database,
/// never hears that the listener moved and goes on polling. A database queue had nothing but the assignment. (Nor do
/// Wolverine's RabbitMQ queues, which declare no single active consumer: GH-6945.)
///
/// <para>
/// This holds a lock the database enforces, on a dedicated connection that the listener also polls through. The
/// lock lives exactly as long as that session, so a pop can only run while this node holds it: a session that
/// died took the lock with it and cannot run the pop either. A new owner whose attempt fails keeps trying and
/// does not poll, so a stale node blocks the takeover instead of running beside it.
/// </para>
///
/// <para>
/// The poll loop is the only user of the connection. <see cref="EnterAsync"/> and <see cref="ExitAsync"/> bracket each
/// use, and <see cref="ReleaseAsync"/> waits for the bracket so the connection is never closed mid-command.
/// </para>
/// </summary>
public abstract class DatabaseQueueFence<TConnection> : IAsyncDisposable where TConnection : DbConnection
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger _logger;
    private readonly TimeSpan _releaseTimeout;
    private TConnection? _connection;
    private bool _released;
    private bool _loggedWaiting;

    protected DatabaseQueueFence(string queueName, ILogger logger, TimeSpan releaseTimeout)
    {
        QueueName = queueName;
        _logger = logger;
        _releaseTimeout = releaseTimeout;
    }

    public string QueueName { get; }

    public ListenerFenceStatus Status { get; private set; } = ListenerFenceStatus.Waiting;

    public string? Description { get; private set; } = "has not acquired its database lock yet";

    /// <summary>
    /// GH-6945. Who holds the lock while this fence waits for it, when the database says (PostgreSQL only); null
    /// otherwise. See <see cref="IFencedListener.FenceHolder"/>.
    /// </summary>
    public string? Holder { get; private set; }

    /// <summary>
    /// GH-6945. Describe the session that holds the lock this connection could not take, for the waiting fence's
    /// health check. Null when this database does not say, which is the default: SQL Server, MySQL and Oracle need
    /// permissions an application user rarely has to name another session's lock holder.
    /// </summary>
    protected virtual Task<string?> findHolderAsync(TConnection connection, CancellationToken token)
    {
        return Task.FromResult<string?>(null);
    }

    /// <summary>
    /// The connection that holds the lock while it is held. Test seam.
    /// </summary>
    internal TConnection? Connection => _connection;

    /// <summary>
    /// Open a new connection for the lock. It is held until the lock is released or lost.
    /// </summary>
    protected abstract Task<TConnection> openConnectionAsync(CancellationToken token);

    /// <summary>
    /// Try to take the lock on this connection without waiting for it. True when this session now holds it.
    /// </summary>
    protected abstract Task<bool> tryAcquireAsync(TConnection connection, CancellationToken token);

    /// <summary>
    /// Release the lock this connection's session holds.
    /// </summary>
    protected abstract Task releaseAsync(TConnection connection, CancellationToken token);

    /// <summary>
    /// The cheapest statement this database will run, used to tell a live session from a dead one.
    /// </summary>
    protected virtual string PingSql => "select 1";

    /// <summary>
    /// Called when the lock could not be released on a connection that still looks open, before it is closed.
    /// A pooled connection keeps its session, and so the lock, until the pool reuses or discards it.
    /// </summary>
    protected virtual void discardConnection(TConnection connection)
    {
    }

    /// <summary>
    /// Get the lock connection to poll through, acquiring the lock first if this node does not hold it. Returns
    /// null, and does not hold the bracket, when the lock is not held. Otherwise the caller must call
    /// <see cref="ExitAsync"/> once it has finished with the connection.
    /// </summary>
    public async Task<TConnection?> EnterAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);

        try
        {
            if (_released) return exitWith(null);

            if (_connection != null && _connection.State == ConnectionState.Open)
            {
                return _connection;
            }

            if (_connection != null)
            {
                // A connection that is no longer open has no session, and no lock
                markLost(null);
            }

            return exitWith(await tryAcquireLockAsync(token) ? _connection : null);
        }
        catch
        {
            _gate.Release();
            throw;
        }
    }

    private TConnection? exitWith(TConnection? connection)
    {
        if (connection == null) _gate.Release();
        return connection;
    }

    /// <summary>
    /// Finish with the connection <see cref="EnterAsync"/> handed out. With a failure, the lock is treated as lost
    /// unless the connection still answers: a broken session has given the lock up already, and this node must
    /// not poll again until it has the lock back.
    /// </summary>
    public async Task ExitAsync(Exception? failure)
    {
        try
        {
            if (failure != null && _connection != null && !await stillAnswersAsync(_connection))
            {
                markLost(failure);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// GH-7132. A poll that reads nothing still asks the lock's session, between <see cref="EnterAsync"/> and
    /// <see cref="ExitAsync"/>, so a lost lock is noticed as a pop would notice it. Throws when the session doesn't
    /// answer; hand the exception to <see cref="ExitAsync"/>
    /// </summary>
    internal async Task PingAsync(TConnection connection, CancellationToken token)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = PingSql;
        await cmd.ExecuteScalarAsync(token);
    }

    private async Task<bool> stillAnswersAsync(TConnection connection)
    {
        if (connection.State != ConnectionState.Open) return false;

        try
        {
            // No cancellation token on purpose: the command timeout bounds the ping, and a cancelled ping would read
            // as a lost session (the same reasoning as GH-2602's lock keepalive)
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = PingSql;
            cmd.CommandTimeout = 2;
            await cmd.ExecuteScalarAsync(CancellationToken.None);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task<bool> tryAcquireLockAsync(CancellationToken token)
    {
        TConnection? connection = null;
        try
        {
            connection = await openConnectionAsync(token);
            if (await tryAcquireAsync(connection, token))
            {
                _connection = connection;
                var wasLost = Status == ListenerFenceStatus.Lost;
                Status = ListenerFenceStatus.Held;
                Description = null;
                Holder = null;
                _loggedWaiting = false;

                _logger.LogInformation(
                    wasLost
                        ? "Acquired the database lock for exclusive queue {Queue} again. Polling resumes"
                        : "Acquired the database lock for exclusive queue {Queue}. Polling starts",
                    QueueName);

                return true;
            }

            Holder = await tryFindHolderAsync(connection, token);
            await closeQuietlyAsync(connection);

            var holder = Holder ?? $"holder {ListenerFenceStatusExtensions.UnknownHolder}";
            if (Status != ListenerFenceStatus.Lost)
            {
                Status = ListenerFenceStatus.Waiting;
                Description = $"Exclusive queue {QueueName} is waiting for its database lock, which another session holds ({holder}), and is not polling";
            }
            else
            {
                Description = $"Exclusive queue {QueueName} lost its database lock when the connection holding it failed, and another session holds it now ({holder}). Not polling until it gets the lock back";
            }

            if (!_loggedWaiting)
            {
                _loggedWaiting = true;
                _logger.LogInformation(
                    "The database lock for exclusive queue {Queue} is held by another session ({Holder}), most likely the node that owned the listener before. Not polling until it is released",
                    QueueName, holder);
            }

            return false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // GH-7095. The listener is stopping. The database may have granted the lock before the client saw the
            // cancellation, and a session left open would keep it from the listener's next owner
            if (connection != null) await abandonAsync(connection);
            throw;
        }
        catch (Exception e)
        {
            if (connection != null) await abandonAsync(connection);

            // Health checks show why the listener is not polling, which matters most for a failure that will not
            // fix itself, such as a missing permission
            Description = $"Exclusive queue {QueueName} could not take its database lock and is not polling: {e.Message}";

            _logger.LogWarning(e, "Unable to acquire the database lock for exclusive queue {Queue}. Not polling, retrying",
                QueueName);
            return false;
        }
    }

    private async Task<string?> tryFindHolderAsync(TConnection connection, CancellationToken token)
    {
        try
        {
            return await findHolderAsync(connection, token);
        }
        catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
        {
            // Naming the holder is a courtesy to whoever reads the health check, never a reason to fail the attempt
            _logger.LogDebug(e, "Unable to find who holds the database lock for exclusive queue {Queue}", QueueName);
            return null;
        }
    }

    private void markLost(Exception? failure)
    {
        var connection = _connection;
        _connection = null;

        Status = ListenerFenceStatus.Lost;
        Description = $"Exclusive queue {QueueName} lost its database lock when the connection holding it failed, and is not polling until it gets the lock back";

        _logger.LogWarning(failure,
            "Lost the database lock for exclusive queue {Queue}: the connection holding it failed. Polling stops until this node gets the lock back",
            QueueName);

        if (connection != null)
        {
            // Nothing to release: the session is gone, and its lock with it
            try
            {
                connection.Dispose();
            }
            catch (Exception)
            {
                // Already broken
            }
        }
    }

    /// <summary>
    /// Release the lock and close its connection. The listener calls this when it stops, once its poll loop has
    /// stopped; if a poll is still running on the connection, this waits for it up to the release timeout.
    /// </summary>
    public async Task ReleaseAsync()
    {
        var entered = await _gate.WaitAsync(_releaseTimeout);

        try
        {
            _released = true;

            var connection = _connection;
            _connection = null;
            Status = ListenerFenceStatus.Waiting;
            Description = $"Exclusive queue {QueueName} has stopped and released its database lock";

            if (connection == null) return;

            if (!entered)
            {
                _logger.LogWarning(
                    "A poll of exclusive queue {Queue} was still using the database lock's connection after {Timeout}. Closing it anyway",
                    QueueName, _releaseTimeout);
            }

            var releasedCleanly = false;
            if (entered && connection.State == ConnectionState.Open)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(_releaseTimeout);
                    await releaseAsync(connection, timeout.Token);
                    releasedCleanly = true;
                }
                catch (Exception e)
                {
                    _logger.LogWarning(e, "Error releasing the database lock for exclusive queue {Queue}. Closing its connection",
                        QueueName);
                }
            }

            if (!releasedCleanly && connection.State == ConnectionState.Open)
            {
                discardConnection(connection);
            }

            await closeQuietlyAsync(connection);
        }
        finally
        {
            if (entered) _gate.Release();
        }
    }

    // An attempt that failed part way through: this session may hold the lock, so it must not go back to a pool with it
    private async Task abandonAsync(TConnection connection)
    {
        try
        {
            if (connection.State == ConnectionState.Open) discardConnection(connection);
        }
        catch (Exception)
        {
            // Closing it is what matters
        }

        await closeQuietlyAsync(connection);
    }

    private static async Task closeQuietlyAsync(TConnection connection)
    {
        try
        {
            await connection.DisposeAsync();
        }
        catch (Exception)
        {
            // A broken connection may throw on close. Its session is gone either way.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ReleaseAsync();
    }

    /// <summary>
    /// A stable 64-bit key for a lock name (FNV-1a over its UTF-16 code units). Stable across processes and
    /// versions, which <see cref="string.GetHashCode()"/> is not, because every node has to compute the same key.
    /// </summary>
    public static long StableLockKey(string lockName)
    {
        const ulong offsetBasis = 14695981039346656037;
        const ulong prime = 1099511628211;

        var hash = offsetBasis;
        foreach (var c in lockName)
        {
            hash ^= c;
            hash *= prime;
        }

        return unchecked((long)hash);
    }
}
