using Weasel.Core;
using Weasel.Oracle;
using Weasel.Oracle.Tables;
using Wolverine.RDBMS;

namespace Wolverine.Oracle.Schema;

/// <summary>
/// GH-6954. The actor tables, created in the main store only when actors are turned on with <c>opts.UseActors()</c>.
/// The same columns as the other relational stores, in Oracle's types: booleans are <c>NUMBER(1)</c> and the reminder's
/// message is a <c>CLOB</c>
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

internal class ActorsTable : Table
{
    public ActorsTable(string schemaName) : base(
        new OracleObjectName(schemaName.ToUpperInvariant(), DatabaseConstants.ActorsTableName.ToUpperInvariant()))
    {
        AddColumn(DatabaseConstants.ActorUri, "VARCHAR2(500)").NotNull().AsPrimaryKey();
        AddColumn(DatabaseConstants.ActorAlias, "VARCHAR2(250)").NotNull();
        AddColumn(DatabaseConstants.ActorId, "VARCHAR2(500)").NotNull();
        AddColumn(DatabaseConstants.TenantId, "VARCHAR2(250)").AllowNulls();
        AddColumn(DatabaseConstants.ActorStatus, "VARCHAR2(25)").NotNull();
        AddColumn(DatabaseConstants.PlacementHash, "NUMBER(19)").NotNull();
        AddColumn(DatabaseConstants.Declared, "NUMBER(1)").NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.Created).NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.LastActivity).NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.KeepUntil).AllowNulls();
        AddColumn(DatabaseConstants.PausedReason, "VARCHAR2(500)").AllowNulls();

        // GH-6943. Set while the actor is parked by its failure budget: Paused, with a reason Wolverine wrote
        AddColumn(DatabaseConstants.IsParked, "NUMBER(1)").AllowNulls();

        Indexes.Add(new IndexDefinition("idx_wolv_actors_alias_status")
        {
            Columns = [DatabaseConstants.ActorAlias, DatabaseConstants.ActorStatus]
        });

        Indexes.Add(new IndexDefinition("idx_wolv_actors_tenant")
        {
            Columns = [DatabaseConstants.TenantId]
        });
    }
}

internal class ActorRemindersTable : Table
{
    public ActorRemindersTable(string schemaName) : base(
        new OracleObjectName(schemaName.ToUpperInvariant(), DatabaseConstants.ActorRemindersTableName.ToUpperInvariant()))
    {
        AddColumn(DatabaseConstants.ActorUri, "VARCHAR2(500)").NotNull().AsPrimaryKey();
        AddColumn(DatabaseConstants.ReminderName, "VARCHAR2(250)").NotNull().AsPrimaryKey();
        AddColumn(DatabaseConstants.ActorAlias, "VARCHAR2(250)").NotNull();
        AddColumn(DatabaseConstants.TenantId, "VARCHAR2(250)").AllowNulls();
        AddColumn(DatabaseConstants.PlacementHash, "NUMBER(19)").NotNull();
        AddColumn(DatabaseConstants.ReminderMessageType, "VARCHAR2(500)").NotNull();
        AddColumn(DatabaseConstants.ReminderBody, "CLOB").NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.ReminderNextDue).NotNull();
        AddColumn(DatabaseConstants.ReminderInterval, "NUMBER(19)").AllowNulls();
        AddColumn(DatabaseConstants.ReminderCron, "VARCHAR2(250)").AllowNulls();
        // GH-6948
        AddColumn(DatabaseConstants.ReminderPolicy, "CLOB").AllowNulls();
    }
}

/// <summary>
/// GH-6946. The <c>wolverine_actor_layouts</c> table: the recorded layout of each actor topology, which every node checks
/// itself against as it starts
/// </summary>
internal class ActorLayoutsTable : Table
{
    public ActorLayoutsTable(string schemaName) : base(
        new OracleObjectName(schemaName.ToUpperInvariant(), DatabaseConstants.ActorLayoutsTableName.ToUpperInvariant()))
    {
        AddColumn(DatabaseConstants.LayoutTopology, "VARCHAR2(250)").NotNull().AsPrimaryKey();
        AddColumn(DatabaseConstants.LayoutSlotCount, "NUMBER(19)").NotNull();
        AddColumn(DatabaseConstants.LayoutHashing, "NUMBER(19)").NotNull();
        AddColumn(DatabaseConstants.LayoutPlacement, "CLOB").NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.LayoutRecorded).NotNull();
    }
}
