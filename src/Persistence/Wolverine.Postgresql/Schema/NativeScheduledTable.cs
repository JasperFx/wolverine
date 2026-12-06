using Weasel.Core;
using Weasel.Postgresql.Tables;
using Wolverine.RDBMS;

namespace Wolverine.Postgresql.Schema;

/// <summary>
/// GH-3475. The broker's handle on every message a broker scheduled natively for a transport that can cancel it
/// (Azure Service Bus with <c>EnableNativeScheduledCancellation()</c>), one row per envelope id, so any node can
/// cancel or reschedule it. Bookkeeping about the broker, never a delivery path. Provisioned only on the Main store
/// and only when <see cref="DurabilitySettings.TrackNativeScheduledMessages" /> is set.
/// </summary>
internal class NativeScheduledTable : Table
{
    public NativeScheduledTable(string schemaName) : base(
        new DbObjectName(schemaName, DatabaseConstants.NativeScheduledTableName))
    {
        AddColumn<Guid>(DatabaseConstants.Id).AsPrimaryKey();
        AddColumn<string>(DatabaseConstants.Destination).NotNull();
        AddColumn<string>(DatabaseConstants.TenantId).AllowNulls();
        AddColumn<string>(DatabaseConstants.MessageType).AllowNulls();
        AddColumn<string>(DatabaseConstants.GroupId).AllowNulls();
        AddColumn<string>(DatabaseConstants.SagaId).AllowNulls();
        AddColumn<DateTimeOffset>(DatabaseConstants.ExecutionTime).NotNull();
        AddColumn(DatabaseConstants.NativeHandle, "varchar(250)").NotNull();

        // The envelope as it was scheduled, for scheduling it again at a new time
        AddColumn(DatabaseConstants.Body, "bytea").AllowNulls();
    }
}
