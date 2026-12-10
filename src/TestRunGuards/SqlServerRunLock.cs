using System.Data;
using Microsoft.Data.SqlClient;

namespace IntegrationTests;

/// <summary>
///     A <see cref="RunLock" /> on SQL Server: a session-owned <c>sp_getapplock</c> in <c>master</c>, the mechanism
///     PolecatTests' <c>OneRunPerServer</c> introduced for GH-6363, under the same resource name. Application locks
///     belong to the database they are taken in, so taking every one in <c>master</c> makes a
///     <see cref="RunLockScope.Server" /> lock server-wide, and keeps the lock's session out of the suite's own catalog,
///     which a test may drop. A <see cref="RunLockScope.Database" /> lock names the catalog in its resource instead.
/// </summary>
public sealed class SqlServerRunLock : RunLock
{
    private readonly SqlConnectionStringBuilder _suite;
    private SqlConnection? _connection;

    /// <param name="connectionString">The suite's connection string, normally <see cref="Servers.SqlServerConnectionString" />.</param>
    /// <param name="scope">Server, unless every name the suite uses lives in, or derives from, its own catalog.</param>
    public SqlServerRunLock(string connectionString, RunLockScope scope = RunLockScope.Server) : base(scope)
    {
        _suite = new SqlConnectionStringBuilder(connectionString);
    }

    public override string Describe()
    {
        var server = $"SQL Server ({_suite.DataSource})";
        return Scope == RunLockScope.Server ? server : $"{server}, catalog {database()}";
    }

    protected override string database() =>
        string.IsNullOrEmpty(_suite.InitialCatalog) ? "master" : _suite.InitialCatalog;

    /// <summary>
    ///     The connection a lock is held on: the suite's server, <c>master</c>, unpooled. The lock belongs to this
    ///     connection's session, and a pooled connection would keep the session, and the lock, after it is closed.
    /// </summary>
    public string LockConnectionString(string resource)
    {
        return new SqlConnectionStringBuilder(_suite.ConnectionString)
        {
            InitialCatalog = "master",
            Pooling = false,

            // So sys.dm_exec_sessions shows which run holds the server
            ApplicationName = resource
        }.ConnectionString;
    }

    protected override async Task openAsync(string resource, CancellationToken token)
    {
        _connection = new SqlConnection(LockConnectionString(resource));
        await _connection.OpenAsync(token);
    }

    protected override async Task<bool> tryAcquireAsync(string resource, CancellationToken token)
    {
        await using var command = _connection!.CreateCommand();
        command.CommandText = "sp_getapplock";
        command.CommandType = CommandType.StoredProcedure;
        command.CommandTimeout = AttemptSeconds + 25;
        command.Parameters.AddWithValue("@Resource", resource);
        command.Parameters.AddWithValue("@LockMode", "Exclusive");
        command.Parameters.AddWithValue("@LockOwner", "Session");
        command.Parameters.AddWithValue("@LockTimeout", AttemptSeconds * 1000);
        var result = command.Parameters.Add("@Result", SqlDbType.Int);
        result.Direction = ParameterDirection.ReturnValue;

        await command.ExecuteNonQueryAsync(token);

        // 0 granted, 1 granted after waiting; -1 timed out. -2 (cancelled), -3 (deadlock victim) and -999 are errors.
        var code = (int)result.Value;
        if (code >= 0) return true;
        if (code == -1) return false;

        throw new InvalidOperationException($"sp_getapplock on '{resource}' failed with {code}");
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
