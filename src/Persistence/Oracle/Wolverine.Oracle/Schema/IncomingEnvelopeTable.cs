using Weasel.Oracle;
using Weasel.Oracle.Tables;
using Wolverine.RDBMS;

namespace Wolverine.Oracle.Schema;

internal class IncomingEnvelopeTable : Table
{
    public IncomingEnvelopeTable(DurabilitySettings durability, string schemaName) : base(
        new OracleObjectName(schemaName.ToUpperInvariant(), DatabaseConstants.IncomingTable.ToUpperInvariant()))
    {
        AddColumn<Guid>(DatabaseConstants.Id).NotNull().AsPrimaryKey();
        AddColumn("status", "VARCHAR2(25)").NotNull();
        AddColumn<int>(DatabaseConstants.OwnerId).NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.ExecutionTime);
        AddColumn<int>(DatabaseConstants.Attempts).DefaultValue(0);
        AddColumn(DatabaseConstants.Body, "BLOB").NotNull();

        AddColumn(DatabaseConstants.MessageType, "VARCHAR2(500)").NotNull();

        if (durability.MessageIdentity == MessageIdentity.IdOnly)
        {
            AddColumn(DatabaseConstants.ReceivedAt, "VARCHAR2(500)").NotNull();
        }
        else
        {
            AddColumn(DatabaseConstants.ReceivedAt, "VARCHAR2(250)").AsPrimaryKey().NotNull();
        }

        AddColumn<DateTimeOffset>(DatabaseConstants.KeepUntil);

        // GH-5167: the envelope's GroupId, so scheduled message management can find, cancel and reschedule the
        // scheduled messages of one business identifier (booking/{id}). Nullable, so an existing table migrates
        // by gaining a column that is null for every row already there.
        AddColumn(DatabaseConstants.GroupId, "VARCHAR2(500)");

        // GH-5193: always created (unless AlwaysProvisionOptionalSchemaObjects is off), whether or not
        // InboxStaleTime is set; only the statements that read and write it follow InboxStaleTime
        if (durability.ProvisionsIncomingTimestamp)
        {
            AddColumn<DateTimeOffset>(DatabaseConstants.Timestamp)
                .DefaultValueByExpression("SYSTIMESTAMP AT TIME ZONE 'UTC'");
        }

        // GH-3971: the orphaned-message sweep asks `owner_id in (<dead owners>)`, worked out in memory
        // first, precisely so it can use this index. The predicate it replaced --
        // `owner_id <> 0 and owner_id not in (<live nodes>)` -- could not use one. Not partial here:
        // this provider's IndexDefinition has no predicate support.
        Indexes.Add(new IndexDefinition($"idx_{DatabaseConstants.IncomingTable}_owner")
        {
            Columns = [DatabaseConstants.OwnerId]
        });

        // GH-6785: what recovery, the scheduled poll and the expired-handled cleanup look rows up by. PostgreSQL and
        // SQL Server have partial indexes for these (GH-4316/GH-4318/GH-5346); with no predicate support here, the
        // status leads instead, so each query reads only its own slice of the inbox.
        Indexes.Add(new IndexDefinition($"idx_{DatabaseConstants.IncomingTable}_recover")
        {
            Columns = [DatabaseConstants.Status, DatabaseConstants.OwnerId, DatabaseConstants.ReceivedAt]
        });

        Indexes.Add(new IndexDefinition($"idx_{DatabaseConstants.IncomingTable}_scheduled")
        {
            Columns = [DatabaseConstants.Status, DatabaseConstants.ExecutionTime]
        });

        Indexes.Add(new IndexDefinition($"idx_{DatabaseConstants.IncomingTable}_keep_until")
        {
            Columns = [DatabaseConstants.Status, DatabaseConstants.KeepUntil]
        });

        // GH-5167: serves ScheduledMessageQuery.GroupId (query, cancel, reschedule by group). Not partial here: this provider's IndexDefinition has no predicate support.
        Indexes.Add(new IndexDefinition($"idx_{DatabaseConstants.IncomingTable}_group_id")
        {
            Columns = [DatabaseConstants.GroupId]
        });
    }
}
