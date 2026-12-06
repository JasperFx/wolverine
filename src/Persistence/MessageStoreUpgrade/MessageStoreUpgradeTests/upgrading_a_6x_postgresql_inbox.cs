using Shouldly;
using Wolverine.Tracking;
using Xunit;

namespace MessageStoreUpgrade;

/// <summary>
/// GH-6209. What only the PostgreSQL inbox has: a 6.x inbox can be partitioned (EnableInboxPartitioning), and the 7.0
/// migration must not rewrite an unpartitioned one
/// </summary>
public class upgrading_a_6x_postgresql_inbox() : UpgradeTestContext(new PostgresqlUpgradeStore())
{
    private PostgresqlUpgradeStore postgres => (PostgresqlUpgradeStore)Store;

    [Fact]
    public async Task the_migration_adds_to_the_inbox_without_rewriting_it()
    {
        await seedWith6xAsync();
        var before = await postgres.InboxFileNodeAsync();

        await start7xAsync();

        // A nullable column, a column whose default (now()) is not volatile, and an index: none of them rewrites the table
        (await postgres.InboxFileNodeAsync()).ShouldBe(before);
        (await postgres.InboxIsPartitionedAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task a_partitioned_6x_inbox_stays_partitioned_with_inbox_partitioning_on()
    {
        var seed = await seedWith6xAsync("--inbox-partitioning");
        (await postgres.InboxIsPartitionedAsync()).ShouldBeTrue();

        var host = await start7xAsync(opts => opts.Durability.EnableInboxPartitioning = true);

        (await postgres.InboxIsPartitionedAsync()).ShouldBeTrue();
        var after = await Store.SnapshotAsync();
        theSevenAdditionsAreThere(after);

        (await allScheduledAsync(host)).ShouldBe(seed.FarScheduled, ignoreOrder: true);
        await UpgradeHandler.WaitForAsync(TimeSpan.FromSeconds(60), "incoming-1", "incoming-2", "due-1");
    }

    [Fact]
    public async Task a_partitioned_6x_inbox_is_rebuilt_unpartitioned_by_default_and_keeps_its_rows()
    {
        var seed = await seedWith6xAsync("--inbox-partitioning");
        (await postgres.InboxIsPartitionedAsync()).ShouldBeTrue();

        // EnableInboxPartitioning is off by default in 7.0, as in 6.x (GH-6176), so 7.0 rebuilds the inbox
        var host = await start7xAsync();

        (await postgres.InboxIsPartitionedAsync()).ShouldBeFalse();
        theSevenAdditionsAreThere(await Store.SnapshotAsync());

        (await allScheduledAsync(host)).ShouldBe(seed.FarScheduled, ignoreOrder: true);
        await UpgradeHandler.WaitForAsync(TimeSpan.FromSeconds(60), "incoming-1", "incoming-2", "due-1");
    }
}
