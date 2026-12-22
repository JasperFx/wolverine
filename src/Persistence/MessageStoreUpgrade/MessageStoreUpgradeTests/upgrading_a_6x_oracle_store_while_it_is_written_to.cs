using JasperFx;
using JasperFx.Core;
using Shouldly;
using Wolverine;
using Wolverine.Tracking;
using Xunit;

namespace MessageStoreUpgrade;

/// <summary>
/// GH-6881. Oracle's DDL does not wait for a lock by default: an ALTER TABLE or CREATE INDEX on a table another session
/// has an open transaction on fails at once with ORA-00054. A 7.0 node migrating a 6.x Oracle store while the 6.x
/// nodes of a rolling upgrade kept writing to the inbox failed its startup that way, and so did the large inbox
/// migration test in CI. The migration now waits for the other session's transaction instead.
/// </summary>
public class upgrading_a_6x_oracle_store_while_it_is_written_to() : UpgradeTestContext(new OracleUpgradeStore())
{
    [Fact]
    public async Task the_7_0_migration_waits_for_an_open_transaction_on_the_inbox()
    {
        await seedWith6xAsync();

        // Migrated on startup, then the group_id index dropped again, so the only DDL left for the migration is a
        // CREATE INDEX on the inbox. Oracle's ALTER TABLE waits for another session's open transaction, but its
        // CREATE INDEX fails at once, and that is what failed in CI while a writer kept inserting into the inbox
        var host = await start7xAsync(opts =>
        {
            opts.AutoBuildMessageStorageOnStartup = AutoCreate.None;
            opts.Durability.DurabilityAgentEnabled = false;
            opts.Durability.Mode = DurabilityMode.Solo;
        });

        var admin = host.GetRuntime().Storage.Admin;
        await admin.MigrateAsync();
        await Store.ExecuteAsync($"drop index {Store.Schema}.{UpgradeStore.GroupIdIndex.ToUpperInvariant()}");

        // Another node's write to the inbox, not committed yet
        await using var writer = Store.OpenConnection();
        await writer.OpenAsync(Token);
        await using var transaction = await writer.BeginTransactionAsync(Token);
        await using (var insert = writer.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = Store.SingleInsertSql();
            await insert.ExecuteNonQueryAsync(Token);
        }

        var migration = admin.MigrateAsync();

        // Long enough for the migration to reach the inbox. Without waiting for the lock, it fails with ORA-00054 then
        await Task.WhenAny(migration, Task.Delay(5.Seconds(), Token));
        migration.IsCompleted.ShouldBeFalse(migration.Exception?.InnerException?.Message ?? "the migration finished");

        await transaction.CommitAsync(Token);
        await migration.WaitAsync(1.Minutes(), Token);

        (await Store.SnapshotAsync())[UpgradeStore.Inbox].Indexes.ContainsKey(UpgradeStore.GroupIdIndex).ShouldBeTrue();
    }
}
