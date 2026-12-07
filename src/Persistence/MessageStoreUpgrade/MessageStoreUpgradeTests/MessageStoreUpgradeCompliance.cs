using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Weasel.Core.Migrations;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Tracking;
using Xunit;

namespace MessageStoreUpgrade;

/// <summary>
/// GH-6209. A message store created and used by the published Wolverine 6.x packages (the Wolverine6StoreSeeder
/// console), then started and used by Wolverine 7.0. Every store subclasses this with its <see cref="UpgradeStore" />.
/// </summary>
public abstract class MessageStoreUpgradeCompliance(UpgradeStore store) : UpgradeTestContext(store)
{
    [Fact]
    public async Task the_7_0_migration_adds_its_objects_and_drops_or_changes_nothing()
    {
        await seedWith6xAsync();
        var before = await Store.SnapshotAsync();

        // 6.x has no group_id, and 7.0 keeps the IdOnly message identity: the inbox key stays the envelope id
        before[UpgradeStore.Inbox].Columns.ContainsKey("group_id").ShouldBeFalse();
        before[UpgradeStore.Inbox].PrimaryKey.ShouldBe(["id"]);

        var host = await start7xAsync();
        host.GetRuntime().Options.Durability.MessageIdentity.ShouldBe(MessageIdentity.IdOnly);

        var after = await Store.SnapshotAsync();
        Log("Added by the 7.0 migration:" + Environment.NewLine + before.DescribeAdditionsIn(after));

        before.LostOrChangedIn(after).ShouldBeEmpty();
        theSevenAdditionsAreThere(after);
        after[UpgradeStore.Inbox].PrimaryKey.ShouldBe(["id"]);

        // Nothing is left for a second migration to do
        if (host.GetRuntime().Storage is IDatabase database)
        {
            await database.AssertDatabaseMatchesConfigurationAsync(Token);
        }
    }

    [Fact]
    public async Task rows_written_by_6x_are_read_and_processed_by_7_0()
    {
        var seed = await seedWith6xAsync("--due-in", "3");
        var host = await start7xAsync();

        // The 6.x node registration is still readable, with no load factor
        var node = await host.GetRuntime().Storage.Nodes.LoadNodeAsync(seed.NodeId, Token);
        node.ShouldNotBeNull();
        node.LoadFactor.ShouldBeNull();

        // Unowned incoming rows are recovered and handled, the unowned outgoing rows are sent (to this node), and the
        // scheduled message that came due runs under the 7.0 poller
        await UpgradeHandler.WaitForAsync(60.Seconds(), "incoming-1", "incoming-2", "outgoing-1", "outgoing-2", "due-1");
        (await Store.CountAsync(UpgradeStore.Outbox)).ShouldBe(0);

        // Every far future scheduled message is still there, with its message type and time
        var scheduled = await allScheduledAsync(host);
        scheduled.ShouldBe(seed.FarScheduled, ignoreOrder: true);

        var reminder = await findScheduledAsync(host, seed.ScheduledGrouped[0]);
        reminder.ShouldNotBeNull();
        reminder.MessageType.ShouldBe(typeof(UpgradeReminder).FullName);
        reminder.ScheduledTime!.Value.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddDays(1));

        // The dead letter can be read and replayed
        var deadLetters = host.GetRuntime().Storage.DeadLetters;
        var deadLetter = await deadLetters.DeadLetterEnvelopeByIdAsync(seed.DeadLetters[0]);
        deadLetter.ShouldNotBeNull();
        deadLetter.ExceptionMessage.ShouldBe("Failed under 6.x");

        await deadLetters.ReplayAsync(new DeadLetterEnvelopeQuery(seed.DeadLetters), Token);
        await UpgradeHandler.WaitForAsync(60.Seconds(), "dead-1");
    }

    [Fact]
    public async Task scheduled_6x_rows_are_managed_by_id_and_by_query_but_not_by_group()
    {
        var seed = await seedWith6xAsync();
        var host = await start7xAsync();
        var bus = host.MessageBus();

        // 6.x kept the group id in the envelope body only, so the migration leaves group_id null on its rows and
        // nothing finds them by group
        var byGroup = await scheduledMessages(host)
            .QueryAsync(new ScheduledMessageQuery { GroupId = UpgradeNames.SixGroup }, Token);
        byGroup.TotalCount.ShouldBe(0);

        var cancelledByGroup = await bus.CancelScheduledGroupAsync(UpgradeNames.SixGroup, Token);
        cancelledByGroup.Cancelled.ShouldBe(0);
        (await allScheduledAsync(host)).ShouldBe(seed.FarScheduled, ignoreOrder: true);

        // By envelope id
        var newTime = DateTimeOffset.UtcNow.AddDays(10);
        (await bus.RescheduleScheduledAsync(seed.ScheduledGrouped[0], newTime, Token)).Rescheduled.ShouldBe(1);
        (await findScheduledAsync(host, seed.ScheduledGrouped[0]))!.ScheduledTime!.Value
            .ShouldBe(newTime, TimeSpan.FromSeconds(1));

        (await bus.CancelScheduledAsync(seed.ScheduledGrouped[1], Token)).Cancelled.ShouldBe(1);
        (await findScheduledAsync(host, seed.ScheduledGrouped[1])).ShouldBeNull();

        // The wrapper 6.x stored for the endpoint without native scheduling, by the id the store reports
        (await bus.CancelScheduledAsync(seed.ScheduledWrapped[0], Token)).Cancelled.ShouldBe(1);
        (await findScheduledAsync(host, seed.ScheduledWrapped[0])).ShouldBeNull();

        // By message type
        (await bus.CancelScheduledAsync(new ScheduledMessageQuery { MessageType = typeof(UpgradeNotice).FullName }, Token))
            .Cancelled.ShouldBe(1);
        (await findScheduledAsync(host, seed.ScheduledNotices[0])).ShouldBeNull();

        // By a time window: only the ungrouped reminder is due in it now
        var ungrouped = (await findScheduledAsync(host, seed.ScheduledUngrouped[0]))!;
        var window = new ScheduledMessageQuery
        {
            ExecutionTimeFrom = ungrouped.ScheduledTime!.Value.AddMinutes(-1),
            ExecutionTimeTo = ungrouped.ScheduledTime!.Value.AddMinutes(1)
        };
        var later = DateTimeOffset.UtcNow.AddDays(20);
        (await bus.RescheduleScheduledAsync(window, later, Token)).Rescheduled.ShouldBe(1);
        (await findScheduledAsync(host, seed.ScheduledUngrouped[0]))!.ScheduledTime!.Value
            .ShouldBe(later, TimeSpan.FromSeconds(1));

        (await allScheduledAsync(host)).ShouldBe([seed.ScheduledGrouped[0], seed.ScheduledUngrouped[0]], ignoreOrder: true);
    }

    [Fact]
    public async Task messages_7_0_schedules_in_an_upgraded_store_cancel_by_group()
    {
        var seed = await seedWith6xAsync();
        var host = await start7xAsync();
        var bus = host.MessageBus();

        await bus.ScheduleAsync(new UpgradeReminder("seven-1"), 2.Days(), new DeliveryOptions { GroupId = UpgradeNames.SevenGroup });
        await bus.ScheduleAsync(new UpgradeNotice("seven-2"), 3.Days(), new DeliveryOptions { GroupId = UpgradeNames.SevenGroup });

        // The same group id 6.x scheduled under, which only finds what 7.0 wrote
        await bus.ScheduleAsync(new UpgradeReminder("seven-3"), 2.Days(), new DeliveryOptions { GroupId = UpgradeNames.SixGroup });

        var sevenGroup = await scheduledMessages(host)
            .QueryAsync(new ScheduledMessageQuery { GroupId = UpgradeNames.SevenGroup }, Token);
        sevenGroup.TotalCount.ShouldBe(2);
        sevenGroup.Messages.ShouldAllBe(x => x.GroupId == UpgradeNames.SevenGroup);

        (await bus.RescheduleScheduledGroupAsync(UpgradeNames.SevenGroup, DateTimeOffset.UtcNow.AddDays(5), Token))
            .Rescheduled.ShouldBe(2);
        (await bus.CancelScheduledGroupAsync(UpgradeNames.SevenGroup, Token)).Cancelled.ShouldBe(2);
        (await bus.CancelScheduledGroupAsync(UpgradeNames.SixGroup, Token)).Cancelled.ShouldBe(1);

        // What 6.x scheduled is untouched
        (await allScheduledAsync(host)).ShouldBe(seed.FarScheduled, ignoreOrder: true);
    }

    [Fact]
    public async Task native_scheduled_cancellation_creates_its_table_in_an_upgraded_store()
    {
        await seedWith6xAsync();
        var before = await Store.SnapshotAsync();
        before.Tables.ContainsKey(UpgradeStore.NativeScheduled).ShouldBeFalse();

        // What Azure Service Bus's EnableNativeScheduledCancellation() turns on
        await start7xAsync(opts => opts.Durability.TrackNativeScheduledMessages = true);

        var after = await Store.SnapshotAsync();
        before.LostOrChangedIn(after).ShouldBeEmpty();

        if (Store.ProvisionsNativeScheduledTable)
        {
            after.Tables.ContainsKey(UpgradeStore.NativeScheduled).ShouldBeTrue();
        }
        else
        {
            after.Tables.ContainsKey(UpgradeStore.NativeScheduled).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task a_6x_node_that_does_not_migrate_keeps_working_against_the_upgraded_store()
    {
        var seed = await seedWith6xAsync();
        await stopAsync(await start7xAsync());
        var upgraded = await Store.SnapshotAsync();

        // A 6.x node of a rolling deployment that starts after the first 7.0 node, told not to migrate
        var restarted = await restart6xNodeAsync("--auto-create", "none");

        var after = await Store.SnapshotAsync();
        upgraded.LostOrChangedIn(after).ShouldBeEmpty();

        // What it scheduled is there for 7.0, without a group id like everything 6.x writes
        var host = await start7xAsync();
        (await allScheduledAsync(host)).ShouldBe([..seed.FarScheduled, ..restarted.ScheduledGrouped], ignoreOrder: true);
        (await findScheduledAsync(host, restarted.ScheduledGrouped[0]))!.GroupId.ShouldBeNull();
    }

    /// <summary>
    /// 7.0 upgrades the store and schedules a message by group, then a node on the 6.x release <paramref name="version" />
    /// starts against it with the default AutoBuildMessageStorageOnStartup = CreateOrUpdate, as a rolling deployment
    /// restarts or scales out its old instances. Returns what that node's startup migration dropped or changed, and
    /// whether the node started at all
    /// </summary>
    private async Task<(IReadOnlyList<string> Lost, SchemaSnapshot AfterSixRestart, bool Started)> restartA6xNodeAfterTheUpgradeAsync(
        string version)
    {
        await seedWith6xAsync();
        var first = await start7xAsync();
        await first.MessageBus().ScheduleAsync(new UpgradeReminder("seven-1"), 2.Days(),
            new DeliveryOptions { GroupId = UpgradeNames.SevenGroup });
        await stopAsync(first);

        var upgraded = await Store.SnapshotAsync();

        var started = true;
        try
        {
            await Wolverine6Seeder.RestartOnAsync(version, Store.Name, Store.ConnectionString, Store.Schema, OutboundPort);
        }
        catch (InvalidOperationException e)
        {
            started = false;
            Log($"The {version} node failed to start: " +
                e.Message.Split('\n').FirstOrDefault(x => x.Contains("Exception"))?.Trim());
        }

        var afterSixRestart = await Store.SnapshotAsync();
        var lost = upgraded.LostOrChangedIn(afterSixRestart);
        Log($"A {version} node's startup migration against the 7.0 schema:" + Environment.NewLine +
            (lost.Any() ? string.Join(Environment.NewLine, lost) : "nothing dropped or changed"));

        return (lost, afterSixRestart, started);
    }

    private Task<ScheduledMessageResults> sevenGroupAsync(IHost host)
    {
        return scheduledMessages(host).QueryAsync(new ScheduledMessageQuery { GroupId = UpgradeNames.SevenGroup }, Token);
    }

    [Fact]
    public async Task a_6_67_0_node_that_migrates_on_startup_drops_what_7_0_added()
    {
        // GH-6211: through 6.67.0 a 6.x node's CreateOrUpdate drops every column and index 7.0 added, and with them the
        // group ids 7.0 wrote. On MySQL its migration also fails part way, after the drops, and the node does not start.
        // The migration guide tells users to move their 6.x nodes to 6.67.1 first, or keep them off the migration
        var (lost, afterSixRestart, _) = await restartA6xNodeAfterTheUpgradeAsync("6.67.0");

        lost.ShouldContain($"column {UpgradeStore.Inbox}.group_id was dropped");
        theSevenAdditionsMissingFrom(afterSixRestart).ShouldContain($"{UpgradeStore.Inbox}.group_id");

        // The next 7.0 node to start puts the objects back, but not the group ids
        var second = await start7xAsync();
        theSevenAdditionsAreThere(await Store.SnapshotAsync());
        (await sevenGroupAsync(second)).TotalCount.ShouldBe(0);
    }

    [Fact]
    public async Task a_6_67_1_node_that_migrates_on_startup_leaves_what_7_0_added()
    {
        // GH-6211: 6.67.1 carries the add-only message store migrations of GH-6137
        var (lost, _, started) = await restartA6xNodeAfterTheUpgradeAsync(Wolverine6Seeder.AddOnlyRelease);

        started.ShouldBeTrue();
        lost.ShouldBeEmpty();

        var second = await start7xAsync();
        (await sevenGroupAsync(second)).TotalCount.ShouldBe(1);
    }
}
