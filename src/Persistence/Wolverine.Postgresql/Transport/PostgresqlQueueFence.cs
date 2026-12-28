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
    private readonly Func<string> _applicationName;

    public PostgresqlQueueFence(PostgresqlQueue queue, NpgsqlDataSource dataSource, ILogger logger,
        TimeSpan releaseTimeout) : this(queue, dataSource, logger, releaseTimeout, () => "wolverine fence")
    {
    }

    /// <param name="applicationName">
    /// GH-6945. What the session that holds the lock calls itself in <c>pg_stat_activity.application_name</c>, so a
    /// node waiting for the lock, or an operator, can tell which node holds it. Read each time the lock is taken,
    /// because a node's number is assigned after its listeners are built.
    /// </param>
    public PostgresqlQueueFence(PostgresqlQueue queue, NpgsqlDataSource dataSource, ILogger logger,
        TimeSpan releaseTimeout, Func<string> applicationName) : base(queue.Name, logger, releaseTimeout)
    {
        _dataSource = dataSource;
        _applicationName = applicationName;
        LockKey = LockKeyFor(queue);
    }

    /// <summary>
    /// GH-6945. The <c>application_name</c> of a fence's session: "wolverine node {number} {service}", cut to the 63
    /// characters PostgreSQL keeps.
    /// </summary>
    public static string ApplicationNameFor(int nodeNumber, string? serviceName)
    {
        var name = $"wolverine node {nodeNumber} {serviceName}".Trim();
        return name.Length > 63 ? name[..63] : name;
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
        // GH-6945: the session names its node only once it holds the lock, so a waiting node's session never looks
        // like a holder. The pool's reset on reuse (DISCARD ALL) puts the name back when the connection is returned
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "select case when pg_try_advisory_lock(@key) then set_config('application_name', @name, false) is not null else false end";
        cmd.Parameters.AddWithValue("key", NpgsqlDbType.Bigint, LockKey);
        cmd.Parameters.AddWithValue("name", NpgsqlDbType.Text, _applicationName());
        return (bool)(await cmd.ExecuteScalarAsync(token))!;
    }

    protected override async Task<string?> findHolderAsync(NpgsqlConnection connection, CancellationToken token)
    {
        // The same predicate an operator would use: a session-level advisory lock in the single bigint key space is
        // stored as classid (high 32 bits), objid (low 32 bits) and objsubid = 1
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "select a.application_name, a.pid, a.client_addr::text from pg_locks l join pg_stat_activity a on a.pid = l.pid " +
            "where l.locktype = 'advisory' and l.granted and l.objsubid = 1 " +
            "and ((l.classid::bigint << 32) | l.objid::bigint) = @key " +
            "and l.database = (select oid from pg_database where datname = current_database()) limit 1";
        cmd.Parameters.AddWithValue("key", NpgsqlDbType.Bigint, LockKey);

        await using var reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;

        var applicationName = await reader.IsDBNullAsync(0, token) ? null : reader.GetString(0);
        var pid = reader.GetInt32(1);
        var client = await reader.IsDBNullAsync(2, token) ? null : reader.GetString(2);

        var who = string.IsNullOrEmpty(applicationName) ? "a session" : $"'{applicationName}'";
        return client == null ? $"held by {who}, pid {pid}" : $"held by {who}, pid {pid} from {client}";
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
