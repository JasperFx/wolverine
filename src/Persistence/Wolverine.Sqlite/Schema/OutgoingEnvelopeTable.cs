using Weasel.Core;
using Weasel.Sqlite;
using Weasel.Sqlite.Tables;
using Wolverine.RDBMS;

namespace Wolverine.Sqlite.Schema;

internal class OutgoingEnvelopeTable : Table
{
    public OutgoingEnvelopeTable(DurabilitySettings durability, string schemaName) : base(
        new SqliteObjectName(TablePrefixing.Apply(schemaName, DatabaseConstants.OutgoingTable)))
    {
        AddColumn(DatabaseConstants.Id, "TEXT").AsPrimaryKey();
        AddColumn(DatabaseConstants.OwnerId, "INTEGER").NotNull();
        AddColumn(DatabaseConstants.Destination, "TEXT").NotNull();
        AddColumn(DatabaseConstants.DeliverBy, "TEXT");
        AddColumn(DatabaseConstants.Body, "BLOB").NotNull();
        AddColumn(DatabaseConstants.Attempts, "INTEGER").DefaultValue(0);
        AddColumn(DatabaseConstants.MessageType, "TEXT").NotNull();

        // GH-5193: always created (unless AlwaysProvisionOptionalSchemaObjects is off), whether or not
        // OutboxStaleTime is set; only the statements that read and write it follow OutboxStaleTime
        if (durability.ProvisionsOutgoingTimestamp)
        {
            AddColumn(DatabaseConstants.Timestamp, "TEXT").DefaultValueByExpression("(datetime('now'))");

            // GH-5016 / GH-5193: always created since 7.0, for the stale owner-0 predicate of a ServerlessWithOutbox durability pass
            // (`owner_id = 0 and timestamp <= @stale`). Partial, so it only covers the rows a pass looks at
            if (durability.ProvisionsOutgoingTimestampIndex)
            {
                Indexes.Add(new IndexDefinition($"idx_{Identifier.Name}_stale")
                {
                    Columns = [DatabaseConstants.Timestamp],
                    Predicate = $"{DatabaseConstants.OwnerId} = 0"
                });
            }
        }

        // GH-6785: the orphan sweep's `owner_id in (...)` and outbox recovery's `owner_id = 0 and destination = @d`,
        // the second partial as on PostgreSQL and SQL Server
        // Partial, or SQLite reads recovery's `owner_id = 0` through it: every handled row. SQLite only uses a partial
        // index when the query repeats its predicate, so the statements that look rows up by owner say `owner_id <> 0`
        Indexes.Add(new IndexDefinition($"idx_{Identifier.Name}_owner")
        {
            Columns = [DatabaseConstants.OwnerId],
            Predicate = $"{DatabaseConstants.OwnerId} <> 0"
        });

        Indexes.Add(new IndexDefinition($"idx_{Identifier.Name}_recover")
        {
            Columns = [DatabaseConstants.Destination],
            Predicate = $"{DatabaseConstants.OwnerId} = 0"
        });

        // GH-6784: the outbox is deleted from by lower(id) after every send; see the inbox's index
        Indexes.Add(new IndexDefinition($"idx_{Identifier.Name}_lower_id")
        {
            Expression = $"lower({DatabaseConstants.Id})"
        });
    }
}
