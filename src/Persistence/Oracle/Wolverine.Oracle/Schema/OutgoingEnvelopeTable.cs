using Weasel.Oracle;
using Weasel.Oracle.Tables;
using Wolverine.RDBMS;

namespace Wolverine.Oracle.Schema;

internal class OutgoingEnvelopeTable : Table
{
    public OutgoingEnvelopeTable(DurabilitySettings durability, string schemaName) : base(
        new OracleObjectName(schemaName.ToUpperInvariant(), DatabaseConstants.OutgoingTable.ToUpperInvariant()))
    {
        AddColumn<Guid>(DatabaseConstants.Id).AsPrimaryKey();
        AddColumn<int>(DatabaseConstants.OwnerId).NotNull();
        AddColumn(DatabaseConstants.Destination, "VARCHAR2(500)").NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.DeliverBy);
        AddColumn(DatabaseConstants.Body, "BLOB").NotNull();

        AddColumn<int>(DatabaseConstants.Attempts).DefaultValue(0);
        AddColumn(DatabaseConstants.MessageType, "VARCHAR2(500)").NotNull();

        // GH-5193: always created (unless AlwaysProvisionOptionalSchemaObjects is off), whether or not
        // OutboxStaleTime is set; only the statements that read and write it follow OutboxStaleTime
        if (durability.ProvisionsOutgoingTimestamp)
        {
            AddColumn<DateTimeOffset>(DatabaseConstants.Timestamp)
                .DefaultValueByExpression("SYSTIMESTAMP AT TIME ZONE 'UTC'");

            // GH-5016 / GH-5193: always created since 7.0, for the stale owner-0 predicate of a ServerlessWithOutbox durability pass
            // (`owner_id = 0 and timestamp <= :stale`). No partial indexes in this provider, so owner_id leads
            if (durability.ProvisionsOutgoingTimestampIndex)
            {
                Indexes.Add(new IndexDefinition($"idx_{DatabaseConstants.OutgoingTable}_stale")
                {
                    Columns = [DatabaseConstants.OwnerId, DatabaseConstants.Timestamp]
                });
            }
        }

        // GH-3971: the orphaned-message sweep asks `owner_id in (<dead owners>)`, worked out in memory
        // first, precisely so it can use this index. The predicate it replaced --
        // `owner_id <> 0 and owner_id not in (<live nodes>)` -- could not use one. Not partial here:
        // this provider's IndexDefinition has no predicate support.
        Indexes.Add(new IndexDefinition($"idx_{DatabaseConstants.OutgoingTable}_owner")
        {
            Columns = [DatabaseConstants.OwnerId]
        });

        // GH-6785: outbox recovery reads `owner_id = 0 and destination = @destination`
        Indexes.Add(new IndexDefinition($"idx_{DatabaseConstants.OutgoingTable}_recover")
        {
            Columns = [DatabaseConstants.OwnerId, DatabaseConstants.Destination]
        });

    }
}
