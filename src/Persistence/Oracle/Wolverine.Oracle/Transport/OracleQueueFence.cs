using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Oracle.ManagedDataAccess.Client;
using Wolverine.RDBMS.Transport;

namespace Wolverine.Oracle.Transport;

/// <summary>
/// GH-6340. The fence of an exclusive Oracle queue listener: an exclusive <c>DBMS_LOCK</c> lock requested with
/// <c>release_on_commit => FALSE</c>, so it belongs to the session rather than a transaction and survives every
/// pop's commit. Oracle releases it the moment the session ends.
///
/// <para>
/// Wolverine's Oracle leader election uses a row lock in <c>wolverine_locks</c> instead, which needs no extra
/// grant. That cannot fence a queue: the row lock lives in an open transaction, and the first pop to commit on
/// the same connection would release it. <c>DBMS_LOCK</c> belongs to SYS, so the application's user needs
/// <c>GRANT EXECUTE ON SYS.DBMS_LOCK</c>. Without it the lock is never taken and the listener does not poll: an
/// application that asked for the fence does not silently run without one.
/// </para>
///
/// <para>
/// The connection is opened outside the connection pool. ODP.NET keeps a pooled session as it is when the
/// connection closes, so a stopped listener's lock could outlive it there.
/// </para>
/// </summary>
internal class OracleQueueFence : DatabaseQueueFence<OracleConnection>
{
    private const string AcquireSql = @"
DECLARE
  v_handle VARCHAR2(128);
BEGIN
  DBMS_LOCK.ALLOCATE_UNIQUE(:lockName, v_handle);
  :result := DBMS_LOCK.REQUEST(v_handle, DBMS_LOCK.X_MODE, 0, FALSE);
  :handle := v_handle;
END;";

    private readonly OracleDataSource _dataSource;
    private string? _handle;

    public OracleQueueFence(OracleQueue queue, OracleDataSource dataSource, ILogger logger, TimeSpan releaseTimeout)
        : base(queue.Name, logger, releaseTimeout)
    {
        // GH-6397. The store's data source with pooling turned off, so the builder callback still applies
        _dataSource = dataSource.WithConnectionString(
            new OracleConnectionStringBuilder(dataSource.ConnectionString) { Pooling = false }.ConnectionString);
        LockName = LockNameFor(queue.QueueTable.Identifier.QualifiedName);
    }

    /// <summary>
    /// The name the lock is allocated under. Exposed for tests and for an operator looking for the holder in
    /// <c>DBMS_LOCK_ALLOCATED</c> and <c>V$LOCK</c>.
    /// </summary>
    public string LockName { get; }

    /// <summary>
    /// DBMS_LOCK names are at most 128 characters, so a long name is hashed instead.
    /// </summary>
    public static string LockNameFor(string qualifiedQueueTable)
    {
        var name = $"wolverine-queue-fence:{qualifiedQueueTable}";
        if (name.Length <= 128) return name;

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(qualifiedQueueTable)));
        return $"wolverine-queue-fence:{hash}";
    }

    protected override string PingSql => "select 1 from dual";

    protected override async Task<OracleConnection> openConnectionAsync(CancellationToken token)
    {
        var connection = _dataSource.CreateConnection();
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

    protected override async Task<bool> tryAcquireAsync(OracleConnection connection, CancellationToken token)
    {
        await using var cmd = connection.CreateCommand();
        cmd.BindByName = true;
        cmd.CommandText = AcquireSql;
        cmd.Parameters.Add(new OracleParameter("lockName", OracleDbType.Varchar2, LockName, ParameterDirection.Input));
        var result = cmd.Parameters.Add(new OracleParameter("result", OracleDbType.Int32, ParameterDirection.Output));
        var handle = cmd.Parameters.Add(new OracleParameter("handle", OracleDbType.Varchar2, 128)
        {
            Direction = ParameterDirection.Output
        });

        try
        {
            await cmd.ExecuteNonQueryAsync(token);
        }
        catch (OracleException e) when (e.Number == 6550 && e.Message.Contains("DBMS_LOCK"))
        {
            throw new InvalidOperationException(
                $"The database queue fence for Oracle queue {QueueName} needs EXECUTE on SYS.DBMS_LOCK. Run 'GRANT EXECUTE ON SYS.DBMS_LOCK TO <the application's user>', or turn DurabilitySettings.FenceExclusiveDatabaseQueueListeners off. The listener does not poll without its lock.",
                e);
        }

        // 0 = granted, 4 = this session already holds it; 1 = timed out (another session holds it)
        var code = Convert.ToInt32(result.Value.ToString());
        if (code is 0 or 4)
        {
            _handle = handle.Value.ToString();
            return true;
        }

        return false;
    }

    protected override async Task releaseAsync(OracleConnection connection, CancellationToken token)
    {
        if (_handle == null) return;

        await using var cmd = connection.CreateCommand();
        cmd.BindByName = true;
        cmd.CommandText = "DECLARE v_result INTEGER; BEGIN v_result := DBMS_LOCK.RELEASE(:handle); END;";
        cmd.Parameters.Add(new OracleParameter("handle", OracleDbType.Varchar2, _handle, ParameterDirection.Input));
        await cmd.ExecuteNonQueryAsync(token);
        _handle = null;
    }
}
