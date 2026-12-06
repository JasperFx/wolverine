using Weasel.Sqlite;
using Weasel.Sqlite.Tables;
using Wolverine.RDBMS;

namespace Wolverine.Sqlite.Schema;

/// <summary>
/// GH-3475. The broker's handle on every natively scheduled message a transport can cancel. See the PostgreSQL twin
/// for the full rationale: Main store only, behind <see cref="DurabilitySettings.TrackNativeScheduledMessages" />.
/// </summary>
internal class NativeScheduledTable : Table
{
    public NativeScheduledTable(string schemaName) : base(
        new SqliteObjectName(TablePrefixing.Apply(schemaName, DatabaseConstants.NativeScheduledTableName)))
    {
        // GH-3943: a SQLite "schema" is a table-name prefix. Ids and DateTimeOffsets ride as TEXT, as on every other
        // Wolverine table here
        AddColumn(DatabaseConstants.Id, "TEXT").AsPrimaryKey();
        AddColumn(DatabaseConstants.Destination, "TEXT").NotNull();
        AddColumn(DatabaseConstants.TenantId, "TEXT").AllowNulls();
        AddColumn(DatabaseConstants.MessageType, "TEXT").AllowNulls();
        AddColumn(DatabaseConstants.GroupId, "TEXT").AllowNulls();
        AddColumn(DatabaseConstants.SagaId, "TEXT").AllowNulls();
        AddColumn(DatabaseConstants.ExecutionTime, "TEXT").NotNull();
        AddColumn(DatabaseConstants.NativeHandle, "TEXT").NotNull();
        AddColumn(DatabaseConstants.Body, "BLOB").AllowNulls();
    }
}
