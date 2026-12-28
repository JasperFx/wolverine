using Weasel.Core;
using Weasel.SqlServer.Tables;
using Wolverine.RDBMS;

namespace Wolverine.SqlServer.Schema;

/// <summary>
/// GH-6256. The actor tables, created in the main store only when actors are turned on with <c>opts.UseActors()</c>.
/// See the PostgreSQL twin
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
/// GH-6256. The <c>wolverine_actors</c> registry
/// </summary>
internal class ActorsTable : Table
{
    public ActorsTable(string schemaName) : base(new DbObjectName(schemaName, DatabaseConstants.ActorsTableName))
    {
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
        AddColumn(DatabaseConstants.PausedReason, "nvarchar(500)").AllowNulls();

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
/// GH-6257. The <c>wolverine_actor_reminders</c> table. See the PostgreSQL twin
/// </summary>
internal class ActorRemindersTable : Table
{
    public ActorRemindersTable(string schemaName) : base(new DbObjectName(schemaName, DatabaseConstants.ActorRemindersTableName))
    {
        AddColumn(DatabaseConstants.ActorUri, "varchar(500)").NotNull().AsPrimaryKey();
        AddColumn(DatabaseConstants.ReminderName, "varchar(250)").NotNull().AsPrimaryKey();
        AddColumn(DatabaseConstants.ActorAlias, "varchar(250)").NotNull();
        AddColumn(DatabaseConstants.TenantId, "varchar(250)").AllowNulls();
        AddColumn<long>(DatabaseConstants.PlacementHash).NotNull();
        AddColumn(DatabaseConstants.ReminderMessageType, "varchar(500)").NotNull();
        AddColumn(DatabaseConstants.ReminderBody, "nvarchar(max)").NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.ReminderNextDue).NotNull();
        AddColumn<long>(DatabaseConstants.ReminderInterval).AllowNulls();
        AddColumn(DatabaseConstants.ReminderCron, "varchar(250)").AllowNulls();
        // GH-6948
        AddColumn(DatabaseConstants.ReminderPolicy, "nvarchar(max)").AllowNulls();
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
        AddColumn(DatabaseConstants.LayoutPlacement, "nvarchar(max)").NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.LayoutRecorded).NotNull();
    }
}
