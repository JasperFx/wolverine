using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Oracle.ManagedDataAccess.Client;
using Wolverine.RDBMS.Transport;

using Wolverine.Transports;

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
/// application that asked for the fence does not silently run without one. GH-7056: the Oracle transport checks the
/// grant when it connects, so a node with a fenced listener and no grant fails at startup
/// (<see cref="AssertDatabaseUserMayHoldTheFenceAsync"/>).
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

    /// <summary>
    /// GH-7056. Compiles a reference to <c>DBMS_LOCK</c> without running it, so it takes no lock and allocates no
    /// handle: PL/SQL resolves the name when the block compiles, and refuses it (ORA-06550, PLS-00201) when the user
    /// has no <c>EXECUTE</c> on <c>SYS.DBMS_LOCK</c>.
    /// </summary>
    private const string GrantProbeSql = @"
DECLARE
  v_result INTEGER;
BEGIN
  IF 1 = 0 THEN
    v_result := DBMS_LOCK.RELEASE(0);
  END IF;
END;";

    /// <summary>
    /// GH-7056. Fails fast, at startup, when the database user cannot run the fence: a fenced listener without
    /// <c>EXECUTE</c> on <c>SYS.DBMS_LOCK</c> never gets its lock, so it would never read its queue. Since 7.5 the
    /// slots of an actor topology on Oracle queues are fenced by default in Balanced mode, so the grant is part of
    /// running them, and the message names both it and the way to turn the fence off.
    /// </summary>
    public static async Task AssertDatabaseUserMayHoldTheFenceAsync(OracleDataSource dataSource,
        IReadOnlyList<string> fencedQueues, CancellationToken token)
    {
        await using var connection = dataSource.CreateConnection();
        await connection.OpenAsync(token);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = GrantProbeSql;

        try
        {
            await cmd.ExecuteNonQueryAsync(token);
        }
        catch (OracleException e) when (e.Number == 6550 && e.Message.Contains("DBMS_LOCK"))
        {
            var user = new OracleConnectionStringBuilder(dataSource.ConnectionString).UserID;
            var grantee = string.IsNullOrEmpty(user) ? "<the application's user>" : user.ToUpperInvariant();

            // GH-7070. A grant no retry can give: the broker startup retry loop gives up at once
            throw new PermanentBrokerStartupException(
                $"The database queue fence for Oracle queue(s) {string.Join(", ", fencedQueues)} needs EXECUTE on SYS.DBMS_LOCK, which the database user {grantee} does not have, so the fenced listener(s) could never read their queue. " +
                $"Have a DBA run 'GRANT EXECUTE ON SYS.DBMS_LOCK TO {grantee}', or turn the fence off with opts.Durability.FenceExclusiveDatabaseQueueListeners = false. " +
                "Since Wolverine 7.5 the slots of an actor topology on Oracle queues are fenced by default in Balanced mode; with the fence off, give the actors a rule such as opts.Policies.OnException<ConcurrencyException>().RetryTimes(3) for the conflicts a hung node causes.",
                e);
        }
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
