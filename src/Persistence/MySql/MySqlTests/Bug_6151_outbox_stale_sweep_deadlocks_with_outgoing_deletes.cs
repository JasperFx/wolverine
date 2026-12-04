using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MySqlConnector;
using Shouldly;
using Weasel.Core;
using Wolverine;
using Wolverine.MySql;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace MySqlTests;

/// <summary>
/// GH-6151, the outbox twin of GH-6142. After a successful send the sender deletes the outgoing row by primary key,
/// locking the row first and then its owner index entries. The outbox stale sweep
/// (<c>owner_id != 0 and timestamp &lt;= @stale</c>, on by default since 7.0) reached its rows through the owner
/// index, locking the index entry first and the row second. Eight connections insert an outgoing row owned by node 1
/// and delete it while a ninth runs the sweep every 10 milliseconds. Before the fix MySQL deadlocked on one run in
/// two, with the sweep (and the recovery batch it rode in) as the victim. SQL Server did not deadlock in five runs; it
/// takes the same path because the two providers share the opt-in.
/// </summary>
public class Bug_6151_outbox_stale_sweep_deadlocks_with_outgoing_deletes : IAsyncLifetime
{
    private const string SchemaName = "bug_6151";
    private const int Workers = 8;
    private const int DeletesPerWorker = 2000;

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

                // Far older than any row the test writes: the sweep matches nothing, but still scans every owned row
                opts.Durability.OutboxStaleTime = 1.Hours();

                opts.Discovery.DisableConventionalDiscovery();
                opts.PersistMessagesWithMySql(Servers.MySqlConnectionString, SchemaName);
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
    public async Task the_sweep_releases_only_the_stale_rows()
    {
        var stale = await insertOutgoingAsync(1, 2.Hours());
        var alsoStale = await insertOutgoingAsync(2, 3.Hours());
        var fresh = await insertOutgoingAsync(1, TimeSpan.Zero);

        await StaleOutboxSweep.Build(theDatabase, theRuntime.Options.Durability, DateTimeOffset.UtcNow)
            .ExecuteAsync(theRuntime, Token);

        (await ownerOfAsync(stale)).ShouldBe(0);
        (await ownerOfAsync(alsoStale)).ShouldBe(0);
        (await ownerOfAsync(fresh)).ShouldBe(1);
    }

    private async Task<Guid> insertOutgoingAsync(int owner, TimeSpan age)
    {
        var id = Guid.NewGuid();
        await using var conn = new MySqlConnection(Servers.MySqlConnectionString);
        await conn.OpenAsync(Token);
        await conn.CreateCommand(
                $"insert into {SchemaName}.{DatabaseConstants.OutgoingTable} (id, owner_id, destination, body, message_type, `timestamp`) values (@id, @owner, 'local://bug6151', @body, 'test', @timestamp)")
            .With("id", id)
            .With("owner", owner)
            .With("body", new byte[] { 1, 2, 3 })
            .With("timestamp", DateTime.UtcNow.Subtract(age))
            .ExecuteNonQueryAsync(Token);
        return id;
    }

    private async Task<int> ownerOfAsync(Guid id)
    {
        await using var conn = new MySqlConnection(Servers.MySqlConnectionString);
        await conn.OpenAsync(Token);
        return Convert.ToInt32(await conn.CreateCommand(
                $"select owner_id from {SchemaName}.{DatabaseConstants.OutgoingTable} where id = @id")
            .With("id", id)
            .ExecuteScalarAsync(Token));
    }

    [Fact]
    public async Task the_outbox_stale_sweep()
    {
        var deleteDeadlocks = 0;
        var sweepDeadlocks = 0;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var sweeping = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await StaleOutboxSweep.Build(theDatabase, theRuntime.Options.Durability, DateTimeOffset.UtcNow)
                        .ExecuteAsync(theRuntime, stop.Token);
                }
                catch (Exception e) when (isDeadlock(e))
                {
                    Interlocked.Increment(ref sweepDeadlocks);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    await Task.Delay(10, stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }, Token);

        var sending = Enumerable.Range(0, Workers).Select(_ => Task.Run(async () =>
        {
            await using var conn = new MySqlConnection(Servers.MySqlConnectionString);
            await conn.OpenAsync(Token);

            for (var i = 0; i < DeletesPerWorker; i++)
            {
                var id = Guid.NewGuid();
                await conn.CreateCommand(
                        $"insert into {SchemaName}.{DatabaseConstants.OutgoingTable} (id, owner_id, destination, body, message_type) values (@id, 1, 'local://bug6151', @body, 'test')")
                    .With("id", id)
                    .With("body", new byte[] { 1, 2, 3 })
                    .ExecuteNonQueryAsync(Token);

                try
                {
                    // What the sender runs once the message is out
                    await conn.CreateCommand(
                            $"delete from {SchemaName}.{DatabaseConstants.OutgoingTable} where id = @id")
                        .With("id", id)
                        .ExecuteNonQueryAsync(Token);
                }
                catch (MySqlException e) when (e.ErrorCode == MySqlErrorCode.LockDeadlock)
                {
                    Interlocked.Increment(ref deleteDeadlocks);
                }
            }
        }, Token)).ToArray();

        await Task.WhenAll(sending);
        await stop.CancelAsync();
        await sweeping;

        deleteDeadlocks.ShouldBe(0, "Deleting a sent outgoing envelope was chosen as a deadlock victim");
        sweepDeadlocks.ShouldBe(0, "The outbox stale sweep was chosen as a deadlock victim");
    }

    private static bool isDeadlock(Exception? e)
    {
        for (; e != null; e = e.InnerException)
        {
            if (e is MySqlException { ErrorCode: MySqlErrorCode.LockDeadlock }) return true;
        }

        return false;
    }
}
