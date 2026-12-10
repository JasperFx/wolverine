using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using Wolverine.RDBMS.Transport;

namespace Wolverine.MySql.Transport;

/// <summary>
/// GH-6340. The fence of an exclusive MySQL queue listener: a named lock (<c>GET_LOCK</c>) held on a dedicated
/// connection. Named locks belong to the session, so MySQL releases one the moment its connection ends. They are
/// also server-wide rather than per database, which is why the name carries the database-qualified queue table.
///
/// <para>
/// The connection comes from the data source's pool, as the durability pass lock's does, and the lock is released
/// explicitly with <c>RELEASE_LOCK</c> before it goes back. A pooled connection keeps its session, and the lock,
/// until the pool resets it, so a release that fails on a connection that still looks open clears the pool.
/// </para>
/// </summary>
internal class MySqlQueueFence : DatabaseQueueFence<MySqlConnection>
{
    private readonly MySqlDataSource _dataSource;

    public MySqlQueueFence(MySqlQueue queue, MySqlDataSource dataSource, ILogger logger, TimeSpan releaseTimeout)
        : base(queue.Name, logger, releaseTimeout)
    {
        _dataSource = dataSource;
        LockName = LockNameFor(queue.QueueTableFor(dataSource).Identifier.QualifiedName);
    }

    /// <summary>
    /// The named lock. Exposed for tests and for an operator looking for the holder with <c>IS_USED_LOCK()</c>.
    /// </summary>
    public string LockName { get; }

    /// <summary>
    /// MySQL caps lock names at 64 characters, so a long name is hashed instead.
    /// </summary>
    public static string LockNameFor(string qualifiedQueueTable)
    {
        var name = $"wolverine_qf:{qualifiedQueueTable}";
        if (name.Length <= 64) return name;

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(qualifiedQueueTable)));
        return $"wolverine_qf:{hash[..40]}";
    }

    protected override async Task<MySqlConnection> openConnectionAsync(CancellationToken token)
    {
        return await _dataSource.OpenConnectionAsync(token);
    }

    protected override async Task<bool> tryAcquireAsync(MySqlConnection connection, CancellationToken token)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT GET_LOCK(@lockName, 0)";
        cmd.Parameters.AddWithValue("@lockName", LockName);

        // 1 when taken, 0 when another session holds it, NULL on error
        var result = await cmd.ExecuteScalarAsync(token);
        return result is not null and not DBNull && Convert.ToInt64(result) == 1;
    }

    protected override async Task releaseAsync(MySqlConnection connection, CancellationToken token)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT RELEASE_LOCK(@lockName)";
        cmd.Parameters.AddWithValue("@lockName", LockName);
        await cmd.ExecuteScalarAsync(token);
    }

    protected override void discardConnection(MySqlConnection connection)
    {
        MySqlConnection.ClearPool(connection);
    }
}
