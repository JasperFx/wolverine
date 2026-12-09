using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Wolverine.RDBMS.Transport;

namespace Wolverine.Postgresql.Transport;

/// <summary>
/// GH-6331. The fence of an exclusive PostgreSQL queue listener: a session-level advisory lock held on a dedicated
/// connection, keyed by the queue table. Advisory locks belong to one database, so each tenant database's copy of a
/// queue has its own lock. Released by <c>pg_advisory_unlock</c> on a graceful stop, and by PostgreSQL itself the
/// moment the session ends.
/// </summary>
internal class PostgresqlQueueFence : DatabaseQueueFence<NpgsqlConnection>
{
    private readonly NpgsqlDataSource _dataSource;

    public PostgresqlQueueFence(PostgresqlQueue queue, NpgsqlDataSource dataSource, ILogger logger,
        TimeSpan releaseTimeout) : base(queue.Name, logger, releaseTimeout)
    {
        _dataSource = dataSource;
        LockKey = LockKeyFor(queue);
    }

    /// <summary>
    /// The advisory lock key, in the single bigint key space. Exposed for tests and for an operator who wants to
    /// find the holder in <c>pg_locks</c>.
    /// </summary>
    public long LockKey { get; }

    public static long LockKeyFor(PostgresqlQueue queue)
    {
        return StableLockKey($"wolverine-queue-fence:{queue.QueueTable.Identifier.QualifiedName}");
    }

    protected override async Task<NpgsqlConnection> openConnectionAsync(CancellationToken token)
    {
        return await _dataSource.OpenConnectionAsync(token);
    }

    protected override async Task<bool> tryAcquireAsync(NpgsqlConnection connection, CancellationToken token)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "select pg_try_advisory_lock(@key)";
        cmd.Parameters.AddWithValue("key", NpgsqlDbType.Bigint, LockKey);
        return (bool)(await cmd.ExecuteScalarAsync(token))!;
    }

    protected override async Task releaseAsync(NpgsqlConnection connection, CancellationToken token)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "select pg_advisory_unlock(@key)";
        cmd.Parameters.AddWithValue("key", NpgsqlDbType.Bigint, LockKey);
        await cmd.ExecuteScalarAsync(token);
    }

    protected override void discardConnection(NpgsqlConnection connection)
    {
        // A connection returned to the pool keeps its session, and with it the lock, until the pool resets it on
        // reuse. Clearing the pool makes Npgsql close this physical connection instead of keeping it.
        NpgsqlConnection.ClearPool(connection);
    }
}
