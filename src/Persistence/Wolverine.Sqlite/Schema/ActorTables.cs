using Weasel.Sqlite;
using Weasel.Sqlite.Tables;
using Wolverine.RDBMS;

namespace Wolverine.Sqlite.Schema;

/// <summary>
/// GH-6359. The actor tables, created in the main store only when actors are turned on with <c>opts.UseActors()</c>.
/// See the PostgreSQL and SQL Server twins. A SQLite "schema" is a table name prefix (GH-3943), timestamps ride as
/// TEXT and flags as INTEGER 0/1, the way Microsoft.Data.Sqlite binds and reads those CLR types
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
/// GH-6359. The <c>wolverine_actors</c> registry
/// </summary>
internal class ActorsTable : Table
{
    public ActorsTable(string schemaName) : base(
        new SqliteObjectName(TablePrefixing.Apply(schemaName, DatabaseConstants.ActorsTableName)))
    {
        var tableName = TablePrefixing.Apply(schemaName, DatabaseConstants.ActorsTableName);

        AddColumn(DatabaseConstants.ActorUri, "TEXT").NotNull().AsPrimaryKey();
        AddColumn(DatabaseConstants.ActorAlias, "TEXT").NotNull();
        AddColumn(DatabaseConstants.ActorId, "TEXT").NotNull();
        AddColumn(DatabaseConstants.TenantId, "TEXT").AllowNulls();
        AddColumn(DatabaseConstants.ActorStatus, "TEXT").NotNull();
        AddColumn(DatabaseConstants.PlacementHash, "INTEGER").NotNull();
        AddColumn(DatabaseConstants.Declared, "INTEGER").NotNull();
        AddColumn(DatabaseConstants.Created, "TEXT").NotNull();
        AddColumn(DatabaseConstants.LastActivity, "TEXT").NotNull();
        AddColumn(DatabaseConstants.KeepUntil, "TEXT").AllowNulls();

        // GH-6339. Set while the actor is paused, so the slot's next owner holds it too
        AddColumn(DatabaseConstants.PausedReason, "TEXT").AllowNulls();

        // GH-6943. Set while the actor is parked by its failure budget: Paused, with a reason Wolverine wrote
        AddColumn(DatabaseConstants.IsParked, "INTEGER").AllowNulls();

        Indexes.Add(new IndexDefinition($"idx_{tableName}_alias_status")
        {
            Columns = [DatabaseConstants.ActorAlias, DatabaseConstants.ActorStatus]
        });

        Indexes.Add(new IndexDefinition($"idx_{tableName}_tenant")
        {
            Columns = [DatabaseConstants.TenantId]
        });
    }
}

/// <summary>
/// GH-6359. The <c>wolverine_actor_reminders</c> table, one row per (actor, reminder name)
/// </summary>
internal class ActorRemindersTable : Table
{
    public ActorRemindersTable(string schemaName) : base(
        new SqliteObjectName(TablePrefixing.Apply(schemaName, DatabaseConstants.ActorRemindersTableName)))
    {
        AddColumn(DatabaseConstants.ActorUri, "TEXT").NotNull().AsPrimaryKey();
        AddColumn(DatabaseConstants.ReminderName, "TEXT").NotNull().AsPrimaryKey();
        AddColumn(DatabaseConstants.ActorAlias, "TEXT").NotNull();
        AddColumn(DatabaseConstants.TenantId, "TEXT").AllowNulls();
        AddColumn(DatabaseConstants.PlacementHash, "INTEGER").NotNull();
        AddColumn(DatabaseConstants.ReminderMessageType, "TEXT").NotNull();
        AddColumn(DatabaseConstants.ReminderBody, "TEXT").NotNull();
        AddColumn(DatabaseConstants.ReminderNextDue, "TEXT").NotNull();
        AddColumn(DatabaseConstants.ReminderInterval, "INTEGER").AllowNulls();
        AddColumn(DatabaseConstants.ReminderCron, "TEXT").AllowNulls();
        // GH-6948
        AddColumn(DatabaseConstants.ReminderPolicy, "TEXT").AllowNulls();
    }
}

/// <summary>
/// GH-6946. The <c>wolverine_actor_layouts</c> table: the recorded layout of each actor topology, which every node checks
/// itself against as it starts
/// </summary>
internal class ActorLayoutsTable : Table
{
    public ActorLayoutsTable(string schemaName) : base(
        new SqliteObjectName(TablePrefixing.Apply(schemaName, DatabaseConstants.ActorLayoutsTableName)))
    {
        AddColumn(DatabaseConstants.LayoutTopology, "TEXT").NotNull().AsPrimaryKey();
        AddColumn(DatabaseConstants.LayoutSlotCount, "INTEGER").NotNull();
        AddColumn(DatabaseConstants.LayoutHashing, "INTEGER").NotNull();
        AddColumn(DatabaseConstants.LayoutPlacement, "TEXT").NotNull();
        AddColumn(DatabaseConstants.LayoutRecorded, "TEXT").NotNull();
    }
}
