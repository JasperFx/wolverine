using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace IntegrationTests;

/// <summary>
///     A <see cref="RunLock" /> on PostgreSQL: a session-level advisory lock, taken in the server's <c>postgres</c>
///     database. Advisory locks belong to the database they are taken in, so taking every one in <c>postgres</c> makes a
///     <see cref="RunLockScope.Server" /> lock server-wide, and keeps the lock's session out of the suite's own database,
///     which a test may drop (and which <c>DROP DATABASE</c> refuses to drop while anyone is connected to it).
/// </summary>
public sealed class PostgresRunLock : RunLock
{
    private readonly NpgsqlConnectionStringBuilder _suite;
    private NpgsqlConnection? _connection;

    /// <param name="connectionString">The suite's connection string, normally <see cref="Servers.PostgresConnectionString" />.</param>
    /// <param name="scope">Server, unless every name the suite uses lives in, or derives from, its own database.</param>
    public PostgresRunLock(string connectionString, RunLockScope scope = RunLockScope.Server) : base(scope)
    {
        _suite = new NpgsqlConnectionStringBuilder(connectionString);
    }

    public override string Describe()
    {
        var server = $"PostgreSQL at {_suite.Host}:{_suite.Port}";
        return Scope == RunLockScope.Server ? server : $"{server}, database {database()}";
    }

    protected override string database() => _suite.Database ?? "postgres";

    /// <summary>The advisory lock key of a resource name: the first eight bytes of its SHA-256, the same on every machine.</summary>
    public static long KeyFor(string resource)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(resource));
        return BitConverter.ToInt64(hash, 0);
    }

    /// <summary>
    ///     The connection a lock is held on: the suite's server, the <c>postgres</c> database, unpooled. A pooled
    ///     connection would keep its session, and the lock, after it is closed.
    /// </summary>
    public string LockConnectionString(string resource)
    {
        return new NpgsqlConnectionStringBuilder(_suite.ConnectionString)
        {
            Database = "postgres",
            Pooling = false,

            // So pg_stat_activity shows which run holds the server
            ApplicationName = resource
        }.ConnectionString;
    }

    protected override async Task openAsync(string resource, CancellationToken token)
    {
        _connection = new NpgsqlConnection(LockConnectionString(resource));
        await _connection.OpenAsync(token);

        // Each attempt waits on the server, and is granted the moment the other run lets go
        await using var timeout = new NpgsqlCommand($"set lock_timeout = '{AttemptSeconds}s'", _connection);
        await timeout.ExecuteNonQueryAsync(token);
    }

    protected override async Task<bool> tryAcquireAsync(string resource, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("select pg_advisory_lock(@key)", _connection);
        command.Parameters.AddWithValue("key", KeyFor(resource));

        try
        {
            await command.ExecuteNonQueryAsync(token);
            return true;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return false;
        }
    }

    protected override async ValueTask closeAsync()
    {
        if (_connection != null)
        {
            await _connection.DisposeAsync();
            _connection = null;
        }
    }
}
