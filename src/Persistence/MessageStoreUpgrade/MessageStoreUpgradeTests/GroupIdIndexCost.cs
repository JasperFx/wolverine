using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Shouldly;
using JasperFx;
using Wolverine;
using Wolverine.Tracking;
using Xunit;

namespace MessageStoreUpgrade;

/// <summary>
/// GH-6209. What the 7.0 migration costs on a 6.x inbox that holds many rows, most of all the group_id index, and
/// whether it holds up writes to the inbox while it runs. Set UPGRADE_INBOX_ROWS for a bigger inbox than the default
/// 100,000 rows. The timings go to the test output.
/// </summary>
public abstract class GroupIdIndexCost(UpgradeStore store) : UpgradeTestContext(store)
{
    protected static int InboxRows =>
        int.TryParse(Environment.GetEnvironmentVariable("UPGRADE_INBOX_ROWS"), out var rows) ? rows : 100_000;

    private async Task<long> fillTheInboxAsync()
    {
        await seedWith6xAsync();

        var stopwatch = Stopwatch.StartNew();
        await Store.ExecuteAsync(Store.BulkInsertSql(InboxRows));
        var rows = await Store.CountAsync(UpgradeStore.Inbox);
        Log($"{Store}: {rows:N0} inbox rows written in {stopwatch.ElapsedMilliseconds:N0} ms");

        return rows;
    }

    /// <summary>
    /// A 7.0 host that does not migrate on startup and runs nothing, so the migration can be run and timed on its own
    /// </summary>
    private Task<IHost> start7xWithoutMigratingAsync()
    {
        return start7xAsync(opts =>
        {
            opts.AutoBuildMessageStorageOnStartup = AutoCreate.None;
            opts.Durability.DurabilityAgentEnabled = false;

            // Without its durability agent, a node in Balanced mode on Oracle has no control endpoint to register with
            opts.Durability.Mode = DurabilityMode.Solo;
        });
    }

    /// <summary>
    /// Run <paramref name="action"/> while another connection writes to the inbox one row at a time, and say how long
    /// it took and how long the slowest write waited
    /// </summary>
    private async Task<(TimeSpan Elapsed, TimeSpan SlowestWrite, int Writes, int FailedWrites)> whileWritingAsync(
        Func<Task> action)
    {
        using var stop = new CancellationTokenSource();
        var slowest = TimeSpan.Zero;
        var writes = 0;
        var failed = 0;
        var writer = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var watch = Stopwatch.StartNew();
                try
                {
                    await Store.ExecuteAsync(Store.SingleInsertSql());
                    writes++;
                }
                catch (Exception)
                {
                    // SQLite reports "database is locked" rather than waiting out a long writer
                    failed++;
                }

                if (watch.Elapsed > slowest) slowest = watch.Elapsed;
            }
        });

        // Let the writer get going first
        await Task.Delay(250);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            await action();
            stopwatch.Stop();

            await Task.Delay(250);
        }
        finally
        {
            // GH-6881. Stopped even when the action fails. A writer left running kept inserting into the store for the
            // rest of the test process, and every later test that migrated that store raced it
            await stop.CancelAsync();
            await writer;
        }

        return (stopwatch.Elapsed, slowest, writes, failed);
    }

    [Fact]
    public async Task the_7_0_migration_of_a_large_6x_inbox()
    {
        var rows = await fillTheInboxAsync();
        var host = await start7xWithoutMigratingAsync();

        var (elapsed, slowest, writes, failed) = await whileWritingAsync(() => host.GetRuntime().Storage.Admin.MigrateAsync());

        Log($"{Store}: the 7.0 migration of a {rows:N0} row inbox took {elapsed.TotalMilliseconds:N0} ms; " +
            $"the slowest of {writes} concurrent inbox writes waited {slowest.TotalMilliseconds:N0} ms ({failed} failed)");

        var after = await Store.SnapshotAsync();
        theSevenAdditionsAreThere(after);
        after[UpgradeStore.Inbox].Rows.ShouldBe(rows + writes);
    }

    [Fact]
    public async Task a_group_id_index_built_ahead_of_the_upgrade_is_kept_by_the_7_0_migration()
    {
        if (!Store.CanBuildGroupIdIndexAhead)
        {
            Assert.Skip($"Building the group_id index ahead of the upgrade buys nothing on {Store}");
        }

        var rows = await fillTheInboxAsync();

        // What the migration guide tells a user to run before the first 7.0 node starts, while the 6.x nodes run
        var (elapsed, slowest, writes, failed) = await whileWritingAsync(async () =>
        {
            foreach (var sql in Store.PreCreateGroupIdIndexSql())
            {
                await Store.ExecuteAsync(sql);
            }
        });

        Log($"{Store}: building the group_id column and index ahead of the upgrade on a {rows:N0} row inbox took " +
            $"{elapsed.TotalMilliseconds:N0} ms; the slowest of {writes} concurrent inbox writes waited " +
            $"{slowest.TotalMilliseconds:N0} ms ({failed} failed)");

        var built = await Store.SnapshotAsync();
        built[UpgradeStore.Inbox].Indexes.ContainsKey(UpgradeStore.GroupIdIndex).ShouldBeTrue();

        var host = await start7xWithoutMigratingAsync();
        var migration = Stopwatch.StartNew();
        await host.GetRuntime().Storage.Admin.MigrateAsync();
        Log($"{Store}: the 7.0 migration then took {migration.ElapsedMilliseconds:N0} ms");

        // The migration took the index as it found it: neither dropped nor rebuilt
        var after = await Store.SnapshotAsync();
        after[UpgradeStore.Inbox].Indexes[UpgradeStore.GroupIdIndex]
            .ShouldBe(built[UpgradeStore.Inbox].Indexes[UpgradeStore.GroupIdIndex]);
        after[UpgradeStore.Inbox].Columns["group_id"].ShouldBe(built[UpgradeStore.Inbox].Columns["group_id"]);
        built.LostOrChangedIn(after).ShouldBeEmpty();
        theSevenAdditionsAreThere(after);
    }
}

public class group_id_index_cost_on_postgresql() : GroupIdIndexCost(new PostgresqlUpgradeStore());

public class group_id_index_cost_on_sqlserver() : GroupIdIndexCost(new SqlServerUpgradeStore());

public class group_id_index_cost_on_mysql() : GroupIdIndexCost(new MySqlUpgradeStore());

public class group_id_index_cost_on_oracle() : GroupIdIndexCost(new OracleUpgradeStore());

public class group_id_index_cost_on_sqlite() : GroupIdIndexCost(new SqliteUpgradeStore());
