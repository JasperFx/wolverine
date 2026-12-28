using Weasel.Core;
using Weasel.MySql.Tables;
using Wolverine.RDBMS;

namespace Wolverine.MySql.Schema;

/// <summary>
/// GH-6953. The actor tables, created in the main store only when actors are turned on with <c>opts.UseActors()</c>.
/// The same columns as the PostgreSQL and SQL Server twins
/// </summary>
internal static class ActorTables
{
    public static IEnumerable<Table> For(string schemaName)
    {
        yield return new ActorsTable(schemaName);
        yield return new ActorRemindersTable(schemaName);
        yield return new ActorLayoutsTable(schemaName); // GH-6946
    }
}

/// <summary>
/// GH-6953. The <c>wolverine_actors</c> registry: one row per actor, keyed by its identity, with the placement hash a
/// slot finds its actors by
/// </summary>
internal class ActorsTable : Table
{
    public ActorsTable(string schemaName) : base(new DbObjectName(schemaName, DatabaseConstants.ActorsTableName))
    {
        // 500 characters is 2,000 bytes at utf8mb4's 4 bytes per character, inside InnoDB's 3,072-byte index key limit
        AddColumn(DatabaseConstants.ActorUri, "varchar(500)").NotNull().AsPrimaryKey();
        AddColumn(DatabaseConstants.ActorAlias, "varchar(250)").NotNull();
        AddColumn(DatabaseConstants.ActorId, "varchar(500)").NotNull();
        AddColumn(DatabaseConstants.TenantId, "varchar(250)").AllowNulls();
        AddColumn(DatabaseConstants.ActorStatus, "varchar(25)").NotNull();
        AddColumn<long>(DatabaseConstants.PlacementHash).NotNull();
        AddColumn<bool>(DatabaseConstants.Declared).NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.Created).NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.LastActivity).NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.KeepUntil).AllowNulls();

        // GH-6339. Set while the actor is paused, so the slot's next owner holds it too
        AddColumn(DatabaseConstants.PausedReason, "varchar(500)").AllowNulls();

        // GH-6943. Set while the actor is parked by its failure budget: Paused, with a reason Wolverine wrote
        AddColumn<bool>(DatabaseConstants.IsParked).AllowNulls();

        Indexes.Add(new IndexDefinition($"idx_{DatabaseConstants.ActorsTableName}_alias_status")
        {
            Columns = [DatabaseConstants.ActorAlias, DatabaseConstants.ActorStatus]
        });

        Indexes.Add(new IndexDefinition($"idx_{DatabaseConstants.ActorsTableName}_tenant")
        {
            Columns = [DatabaseConstants.TenantId]
        });
    }
}

/// <summary>
/// GH-6953. The <c>wolverine_actor_reminders</c> table: one row per (actor, reminder name), with the same placement
/// hash as the registry so a slot loads its actors' reminders with one query
/// </summary>
internal class ActorRemindersTable : Table
{
    public ActorRemindersTable(string schemaName) : base(new DbObjectName(schemaName, DatabaseConstants.ActorRemindersTableName))
    {
        // The two key columns are 750 characters, 3,000 bytes at utf8mb4: still inside InnoDB's 3,072-byte key limit
        AddColumn(DatabaseConstants.ActorUri, "varchar(500)").NotNull().AsPrimaryKey();
        AddColumn(DatabaseConstants.ReminderName, "varchar(250)").NotNull().AsPrimaryKey();
        AddColumn(DatabaseConstants.ActorAlias, "varchar(250)").NotNull();
        AddColumn(DatabaseConstants.TenantId, "varchar(250)").AllowNulls();
        AddColumn<long>(DatabaseConstants.PlacementHash).NotNull();
        AddColumn(DatabaseConstants.ReminderMessageType, "varchar(500)").NotNull();
        AddColumn(DatabaseConstants.ReminderBody, "text").NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.ReminderNextDue).NotNull();
        AddColumn<long>(DatabaseConstants.ReminderInterval).AllowNulls();
        AddColumn(DatabaseConstants.ReminderCron, "varchar(250)").AllowNulls();
        // GH-6948
        AddColumn(DatabaseConstants.ReminderPolicy, "text").AllowNulls();
    }
}

/// <summary>
/// GH-6946. The <c>wolverine_actor_layouts</c> table: the recorded layout of each actor topology, which every node checks
/// itself against as it starts
/// </summary>
internal class ActorLayoutsTable : Table
{
    public ActorLayoutsTable(string schemaName) : base(new DbObjectName(schemaName, DatabaseConstants.ActorLayoutsTableName))
    {
        AddColumn(DatabaseConstants.LayoutTopology, "varchar(250)").NotNull().AsPrimaryKey();
        AddColumn<long>(DatabaseConstants.LayoutSlotCount).NotNull();
        AddColumn<long>(DatabaseConstants.LayoutHashing).NotNull();
        AddColumn(DatabaseConstants.LayoutPlacement, "text").NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.LayoutRecorded).NotNull();
    }
}
