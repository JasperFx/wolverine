using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Weasel.Core;
using Wolverine;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Durability;
using Wolverine.RDBMS.Polling;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.SqlServer;
using Wolverine.Tracking;

namespace SqlServerTests;

/// <summary>
/// GH-6218. When a cancellation token fires while a statement is running, SqlClient throws a
/// <see cref="SqlException" /> ("Operation cancelled by user."), not an <see cref="OperationCanceledException" />.
/// The SQL Server store treats that as the orderly stop it is, and still treats a real SQL error as an error.
/// </summary>
public class cancelled_mid_statement_is_an_orderly_stop_6218 : IAsyncLifetime
{
    private const string SchemaName = "gh_6218";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private IHost theHost = null!;
    private IWolverineRuntime theRuntime = null!;
    private IMessageDatabase theDatabase = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.DurabilityAgentEnabled = false;

                opts.Discovery.DisableConventionalDiscovery();
                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, SchemaName);
                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
            }).StartAsync(Token);

        theRuntime = theHost.GetRuntime();
        theDatabase = (IMessageDatabase)theRuntime.Storage;
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    [Fact]
    public async Task a_statement_cancelled_mid_flight_is_a_cancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var thrown = await runUntilCancelledAsync("waitfor delay '00:00:30'", cancellation);

        // The shape that escaped the GH-6142 release loop
        thrown.ShouldBeOfType<SqlException>();

        SqlServerCancellation.IsCancelledBy(thrown, cancellation.Token).ShouldBeTrue();
        theDatabase.IsCancelledBy(thrown, cancellation.Token).ShouldBeTrue();
    }

    [Fact]
    public async Task a_real_sql_error_is_not_a_cancellation_even_once_the_token_fired()
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync(Token);

        var thrown = await Should.ThrowAsync<SqlException>(() => conn.CreateCommand("select 1/0").ExecuteScalarAsync(Token));

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        SqlServerCancellation.IsCancelledBy(thrown, cancellation.Token).ShouldBeFalse();
        theDatabase.IsCancelledBy(thrown, cancellation.Token).ShouldBeFalse();
    }

    [Fact]
    public async Task nothing_is_a_cancellation_while_the_token_has_not_fired()
    {
        using var cancellation = new CancellationTokenSource();
        var thrown = await runUntilCancelledAsync("waitfor delay '00:00:30'", cancellation);

        SqlServerCancellation.IsCancelledBy(thrown, CancellationToken.None).ShouldBeFalse();
        theDatabase.IsCancelledBy(new OperationCanceledException(), CancellationToken.None).ShouldBeFalse();
    }

    [Fact]
    public async Task a_durability_batch_cancelled_mid_statement_stops_quietly()
    {
        // Hold the node record table so the batch's delete waits inside its statement
        await using var locker = new SqlConnection(Servers.SqlServerConnectionString);
        await locker.OpenAsync(Token);
        var lockerSession = Convert.ToInt32(await locker.CreateCommand("select @@SPID").ExecuteScalarAsync(Token));

        await using var tx = (SqlTransaction)await locker.BeginTransactionAsync(Token);
        var takeLock = locker.CreateCommand(
            $"select count(*) from {theDatabase.TableNameFor(DatabaseConstants.NodeRecordTableName)} with (tablockx, holdlock)");
        takeLock.Transaction = tx;
        await takeLock.ExecuteScalarAsync(Token);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var batch = new DatabaseOperationBatch(theDatabase,
            [new DeleteOldNodeEventRecords(theDatabase, theRuntime.Options.Durability)]);

        var executing = batch.ExecuteAsync(theRuntime, cancellation.Token);

        await waitUntilBlockedByAsync(lockerSession);
        await cancellation.CancelAsync();

        // Threw a DatabaseBatchCommandException wrapping the SqlException before GH-6218, which the durability agent
        // logged as a failed poll
        var commands = await executing.WaitAsync(30.Seconds(), Token);
        commands.ShouldBeEmpty();

        await tx.RollbackAsync(Token);
    }

    private static async Task<Exception> runUntilCancelledAsync(string sql, CancellationTokenSource cancellation)
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync(Token);
        var session = Convert.ToInt32(await conn.CreateCommand("select @@SPID").ExecuteScalarAsync(Token));

        var running = conn.CreateCommand(sql).ExecuteNonQueryAsync(cancellation.Token);
        await waitUntilRunningAsync(session);
        await cancellation.CancelAsync();

        return await Should.ThrowAsync<Exception>(() => running.WaitAsync(30.Seconds(), Token));
    }

    private static Task waitUntilRunningAsync(int session)
    {
        return waitForAsync("select count(*) from sys.dm_exec_requests where session_id = @session", session);
    }

    // Until some request is waiting on a lock held by the given session
    private static Task waitUntilBlockedByAsync(int session)
    {
        return waitForAsync("select count(*) from sys.dm_exec_requests where blocking_session_id = @session", session);
    }

    private static async Task waitForAsync(string countSql, int session)
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync(Token);

        var deadline = DateTimeOffset.UtcNow.Add(10.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            var count = Convert.ToInt32(await conn.CreateCommand(countSql).With("session", session)
                .ExecuteScalarAsync(Token));

            if (count > 0) return;

            await Task.Delay(25, Token);
        }

        throw new TimeoutException($"'{countSql}' found nothing for session {session} within 10 seconds");
    }
}
