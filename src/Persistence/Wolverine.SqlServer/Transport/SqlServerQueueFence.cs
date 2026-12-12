using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Transport;
using Wolverine.SqlServer.Util;

namespace Wolverine.SqlServer.Transport;

/// <summary>
/// GH-6331. The fence of an exclusive SQL Server queue listener: an exclusive, session-owned application lock
/// (<c>sp_getapplock</c>) held on a dedicated connection, named after the queue table. Application locks belong to
/// one database, so each tenant database's copy of a queue has its own lock.
///
/// <para>
/// The connection is opened outside the connection pool. A pooled connection that is closed keeps its session,
/// and a session-owned application lock with it, until the pool resets the connection on reuse, so a stopped
/// listener could go on blocking the next owner. Closing a connection that was never pooled ends its session.
/// </para>
/// </summary>
internal class SqlServerQueueFence : DatabaseQueueFence<SqlConnection>
{
    private readonly DatabaseSettings _database;
    private readonly string _connectionString;

    public SqlServerQueueFence(SqlServerQueue queue, DatabaseSettings database, ILogger logger, TimeSpan releaseTimeout)
        : base(queue.Name, logger, releaseTimeout)
    {
        _database = database;
        _connectionString = new SqlConnectionStringBuilder(database.ConnectionString) { Pooling = false }.ConnectionString;
        Resource = ResourceFor(queue);
    }

    /// <summary>
    /// The application lock's resource name. Exposed for tests and for an operator looking for the holder.
    /// </summary>
    public string Resource { get; }

    public static string ResourceFor(SqlServerQueue queue)
    {
        var resource = $"wolverine-queue-fence:{queue.QueueTable.Identifier.QualifiedName}";

        // sp_getapplock takes at most 255 characters. Keep the name readable and unique past that.
        return resource.Length <= 255
            ? resource
            : $"{resource[..230]}:{StableLockKey(resource):x16}";
    }

    protected override async Task<SqlConnection> openConnectionAsync(CancellationToken token)
    {
        var connection = _database.CreateSqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync(token);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    protected override async Task<bool> tryAcquireAsync(SqlConnection connection, CancellationToken token)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "sp_getapplock";
        cmd.CommandType = CommandType.StoredProcedure;
        cmd.Parameters.AddWithValue("@Resource", Resource);
        cmd.Parameters.AddWithValue("@LockMode", "Exclusive");
        cmd.Parameters.AddWithValue("@LockOwner", "Session");
        cmd.Parameters.AddWithValue("@LockTimeout", 0);

        var result = cmd.Parameters.Add("@Result", SqlDbType.Int);
        result.Direction = ParameterDirection.ReturnValue;

        await cmd.ExecuteNonQueryAsync(token);

        // 0 = granted, 1 = granted after waiting, negative = timed out, cancelled, deadlocked or failed
        return (int)result.Value >= 0;
    }

    protected override async Task releaseAsync(SqlConnection connection, CancellationToken token)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "sp_releaseapplock";
        cmd.CommandType = CommandType.StoredProcedure;
        cmd.Parameters.AddWithValue("@Resource", Resource);
        cmd.Parameters.AddWithValue("@LockOwner", "Session");
        await cmd.ExecuteNonQueryAsync(token);
    }
}
