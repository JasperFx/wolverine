using System.Data;
using Oracle.ManagedDataAccess.Client;

namespace IntegrationTests;

/// <summary>
///     A <see cref="RunLock" /> on Oracle: an exclusive <c>DBMS_LOCK</c> lock that lasts until the session ends (not
///     released on commit). <c>DBMS_LOCK</c> names are instance-wide, and Wolverine's Oracle schemas are users the suite
///     creates and drops under fixed names, so only <see cref="RunLockScope.Server" /> makes sense here. Needs EXECUTE on
///     SYS.DBMS_LOCK, which docker/oracle/init-wolverine-permissions.sql grants (the GH-6340 queue fence needs it too).
/// </summary>
public sealed class OracleRunLock : RunLock
{
    private readonly OracleConnectionStringBuilder _suite;
    private OracleConnection? _connection;

    /// <param name="connectionString">The suite's connection string, normally <see cref="Servers.OracleConnectionString" />.</param>
    public OracleRunLock(string connectionString) : base(RunLockScope.Server)
    {
        _suite = new OracleConnectionStringBuilder(connectionString);
    }

    public override string Describe() => $"Oracle ({_suite.DataSource})";

    protected override string database() => _suite.DataSource;

    /// <summary>
    ///     The connection a lock is held on: the suite's own, unpooled. A pooled connection would keep its session, and
    ///     the lock, after it is closed.
    /// </summary>
    public string LockConnectionString()
    {
        return new OracleConnectionStringBuilder(_suite.ConnectionString) { Pooling = false }.ConnectionString;
    }

    protected override async Task openAsync(string resource, CancellationToken token)
    {
        _connection = new OracleConnection(LockConnectionString());
        await _connection.OpenAsync(token);
    }

    protected override async Task<bool> tryAcquireAsync(string resource, CancellationToken token)
    {
        await using var command = _connection!.CreateCommand();
        command.BindByName = true;
        command.CommandText = @"
DECLARE
  v_handle VARCHAR2(128);
BEGIN
  DBMS_LOCK.ALLOCATE_UNIQUE(:lockName, v_handle);
  :result := DBMS_LOCK.REQUEST(v_handle, DBMS_LOCK.X_MODE, :timeout, FALSE);
END;";
        command.Parameters.Add(new OracleParameter("lockName", OracleDbType.Varchar2, resource, ParameterDirection.Input));
        command.Parameters.Add(new OracleParameter("timeout", OracleDbType.Int32, AttemptSeconds, ParameterDirection.Input));
        var result = command.Parameters.Add(new OracleParameter("result", OracleDbType.Int32, ParameterDirection.Output));

        await command.ExecuteNonQueryAsync(token);

        // 0 granted, 4 already held by this session; 1 timed out. 2 (deadlock), 3 (parameter error) and 5 (illegal
        // handle) are errors.
        var code = Convert.ToInt32(result.Value.ToString());
        if (code is 0 or 4) return true;
        if (code == 1) return false;

        throw new InvalidOperationException($"DBMS_LOCK.REQUEST on '{resource}' failed with {code}");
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
