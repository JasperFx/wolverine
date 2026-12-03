using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.SqlClient;
using Shouldly;
using Weasel.Core;
using Wolverine;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Durability;
using Wolverine.Runtime;
using Wolverine.SqlServer;
using Wolverine.Tracking;

namespace SqlServerTests;

/// <summary>
/// GH-6142, SQL Server's half. Marking an envelope as handled takes the clustered key lock and then the owner and status
/// index keys, because it changes both columns. The stale-inbox sweep and the owner releases sought those indexes, so
/// each took an index key first and the clustered key second. Same shape as the MySQL test: four connections insert an
/// Incoming row owned by node 1 and mark it handled while a fifth runs one of the releases every 50 milliseconds.
/// </summary>
public class Bug_6142_owner_releases_deadlock_with_mark_as_handled : IAsyncLifetime
{
    private const string SchemaName = "bug_6142";
    private const string ReceivedAt = "local://bug6142";
    private const int Workers = 4;
    private const int MarksPerWorker = 2000;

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

                // The test runs each release itself, on its own cadence
                opts.Durability.DurabilityAgentEnabled = false;

                // Far older than any row the test writes, as in the report: the sweep matches nothing, but it
                // still scans every Incoming row to find that out
                opts.Durability.InboxStaleTime = 1.Hours();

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
    public Task the_stale_inbox_sweep() => assertNoDeadlocksAsync(token =>
        StaleInboxSweep.Build(theDatabase, theRuntime.Options.Durability, DateTimeOffset.UtcNow)
            .ExecuteAsync(theRuntime, token));

    [Fact]
    public Task a_listener_releasing_its_inbox() => assertNoDeadlocksAsync(_ =>
        theDatabase.Inbox.ReleaseIncomingAsync(1, new Uri(ReceivedAt)));

    [Fact]
    public Task a_node_releasing_everything_it_owns() => assertNoDeadlocksAsync(_ =>
        theDatabase.Admin.ReleaseAllOwnershipAsync(1));

    [Fact]
    public Task the_orphan_sweep() => assertNoDeadlocksAsync(token =>
        // Node 2 is the only live node, so node 1's rows are orphans
        new ReleaseOrphanedMessagesCommand(theDatabase, theRuntime.DurabilitySettings, NullLogger.Instance, [2], 0)
            .ExecuteAsync(theRuntime, token));

    private async Task assertNoDeadlocksAsync(Func<CancellationToken, Task> release)
    {
        var markDeadlocks = 0;
        var releaseDeadlocks = 0;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var releasing = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await release(stop.Token);
                }
                catch (Exception e) when (isDeadlock(e))
                {
                    Interlocked.Increment(ref releaseDeadlocks);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    await Task.Delay(50, stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }, Token);

        var marking = Enumerable.Range(0, Workers).Select(_ => Task.Run(async () =>
        {
            await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
            await conn.OpenAsync(Token);

            for (var i = 0; i < MarksPerWorker; i++)
            {
                var id = Guid.NewGuid();
                await conn.CreateCommand(
                        $"insert into {SchemaName}.{DatabaseConstants.IncomingTable} (id, status, owner_id, body, message_type, received_at) values (@id, 'Incoming', 1, @body, 'test', @uri)")
                    .With("id", id)
                    .With("body", new byte[] { 1, 2, 3 })
                    .With("uri", ReceivedAt)
                    .ExecuteNonQueryAsync(Token);

                try
                {
                    // The statement DurableReceiver's mark-as-handled runs
                    await conn.CreateCommand(
                            $"update {SchemaName}.{DatabaseConstants.IncomingTable} set status = 'Handled', keep_until = @keepUntil, owner_id = 0 where id = @id and received_at = @uri and status <> 'Handled'")
                        .With("keepUntil", DateTimeOffset.UtcNow.AddMinutes(5))
                        .With("id", id)
                        .With("uri", ReceivedAt)
                        .ExecuteNonQueryAsync(Token);
                }
                catch (SqlException e) when (e.Number == 1205)
                {
                    Interlocked.Increment(ref markDeadlocks);
                }
            }
        }, Token)).ToArray();

        await Task.WhenAll(marking);
        await stop.CancelAsync();
        await releasing;

        markDeadlocks.ShouldBe(0, "Marking envelopes as handled was chosen as a deadlock victim");
        releaseDeadlocks.ShouldBe(0, "The release was chosen as a deadlock victim");
    }

    private static bool isDeadlock(Exception? e)
    {
        for (; e != null; e = e.InnerException)
        {
            if (e is SqlException { Number: 1205 }) return true;
        }

        return false;
    }
}
