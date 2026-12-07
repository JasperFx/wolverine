using Weasel.Core;
using Weasel.SqlServer.Tables;
using Wolverine.RDBMS;

namespace Wolverine.SqlServer.Schema;

/// <summary>
/// GH-3475. The broker's handle on every natively scheduled message a transport can cancel. See the PostgreSQL twin
/// for the full rationale: Main store only, behind <see cref="DurabilitySettings.TrackNativeScheduledMessages" />.
/// </summary>
internal class NativeScheduledTable : Table
{
    public NativeScheduledTable(string schemaName) : base(
        new DbObjectName(schemaName, DatabaseConstants.NativeScheduledTableName))
    {
        AddColumn<Guid>(DatabaseConstants.Id).AsPrimaryKey();
        AddColumn(DatabaseConstants.Destination, "varchar(500)").NotNull();
        AddColumn(DatabaseConstants.TenantId, "varchar(250)").AllowNulls();
        AddColumn(DatabaseConstants.MessageType, "varchar(500)").AllowNulls();
        AddColumn(DatabaseConstants.GroupId, "varchar(250)").AllowNulls();
        AddColumn(DatabaseConstants.SagaId, "varchar(250)").AllowNulls();
        AddColumn<DateTimeOffset>(DatabaseConstants.ExecutionTime).NotNull();
        AddColumn(DatabaseConstants.NativeHandle, "varchar(250)").NotNull();
        AddColumn(DatabaseConstants.Body, "varbinary(max)").AllowNulls();
    }
}
