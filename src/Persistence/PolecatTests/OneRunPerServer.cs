using System.Diagnostics;
using IntegrationTests;
using Microsoft.Data.SqlClient;
using PolecatTests;

[assembly: AssemblyFixture(typeof(OneRunPerServer))]

namespace PolecatTests;

/// <summary>
///     GH-6363: one PolecatTests run per SQL Server at a time. The suite owns its server: every class hard-codes its
///     schema names (and the polecat_* sibling databases are server-wide), so a second run started from another
///     worktree or session works the same tables as the first. Two async daemons then share one shard; one of them
///     fails its first commit with ProgressionProgressOutOfOrderException ("Expected floor 0 but it had already
///     moved"), and the other publishes the first run's events as well as its own. Neither failure says anything about
///     the code under test.
///     <para>
///         The run takes a session-owned application lock in <c>master</c> for its whole length, so a second run on the
///         same server waits for the first instead. SQL Server releases the lock when the connection goes, so a killed
///         run never leaves it behind. CI runs each Polecat shard against a SQL Server of its own, where the lock is
///         always free.
///     </para>
/// </summary>
public sealed class OneRunPerServer : IAsyncLifetime
{
    internal const string Resource = "wolverine-tests:PolecatTests";

    private static readonly TimeSpan MaximumWait = TimeSpan.FromMinutes(30);

    private SqlConnection? _connection;

    /// <summary>
    ///     The server PolecatTests runs against, opened on <c>master</c>: application locks are per database, and the
    ///     suite collides across catalogs as well as within one.
    /// </summary>
    internal static string MasterConnectionString()
    {
        return new SqlConnectionStringBuilder(Servers.SqlServerConnectionString)
        {
            InitialCatalog = "master",

            // The lock belongs to this connection's session. A pooled connection would keep the session, and the lock,
            // after it is closed.
            Pooling = false
        }.ConnectionString;
    }

    public async ValueTask InitializeAsync()
    {
        _connection = new SqlConnection(MasterConnectionString());
        await _connection.OpenAsync();

        var waiting = Stopwatch.StartNew();
        var reported = false;
        while (!await tryAcquireAsync(_connection))
        {
            if (waiting.Elapsed > MaximumWait)
            {
                throw new TimeoutException(
                    $"Another PolecatTests run has held SQL Server ({_connection.DataSource}) for more than {MaximumWait.TotalMinutes} minutes. " +
                    $"Two runs on one server work the same schemas and fail each other (GH-6363); find the other run, or give this one a SQL Server of its own.");
            }

            if (!reported)
            {
                await Console.Error.WriteLineAsync(
                    $"PolecatTests: another PolecatTests run is using SQL Server ({_connection.DataSource}). Waiting for it to finish (GH-6363).");
                reported = true;
            }
        }
    }

    private static async Task<bool> tryAcquireAsync(SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "sp_getapplock";
        command.CommandType = System.Data.CommandType.StoredProcedure;
        command.CommandTimeout = 30;
        command.Parameters.AddWithValue("@Resource", Resource);
        command.Parameters.AddWithValue("@LockMode", "Exclusive");
        command.Parameters.AddWithValue("@LockOwner", "Session");
        command.Parameters.AddWithValue("@LockTimeout", 5000);
        var result = command.Parameters.Add("@Result", System.Data.SqlDbType.Int);
        result.Direction = System.Data.ParameterDirection.ReturnValue;

        await command.ExecuteNonQueryAsync();

        // 0 granted, 1 granted after waiting; -1 timed out. -2 (cancelled), -3 (deadlock victim) and -999 are errors.
        var code = (int)result.Value;
        if (code >= 0) return true;
        if (code == -1) return false;

        throw new InvalidOperationException($"sp_getapplock on '{Resource}' failed with {code}");
    }

    public async ValueTask DisposeAsync()
    {
        // Closing the unpooled connection ends the session and releases the lock with it
        if (_connection != null)
        {
            await _connection.DisposeAsync();
        }
    }
}
