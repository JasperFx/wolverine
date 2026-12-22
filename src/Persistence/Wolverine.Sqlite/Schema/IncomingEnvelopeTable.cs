using Weasel.Core;
using Weasel.Sqlite;
using Weasel.Sqlite.Tables;
using Wolverine.RDBMS;

namespace Wolverine.Sqlite.Schema;

internal class IncomingEnvelopeTable : Table
{
    public IncomingEnvelopeTable(DurabilitySettings durability, string schemaName) : base(
        new SqliteObjectName(TablePrefixing.Apply(schemaName, DatabaseConstants.IncomingTable)))
    {
        AddColumn(DatabaseConstants.Id, "TEXT").AsPrimaryKey();
        AddColumn(DatabaseConstants.Status, "TEXT").NotNull();
        AddColumn(DatabaseConstants.OwnerId, "INTEGER").NotNull();
        AddColumn(DatabaseConstants.ExecutionTime, "TEXT");
        AddColumn(DatabaseConstants.Attempts, "INTEGER").DefaultValue(0);
        AddColumn(DatabaseConstants.Body, "BLOB").NotNull();
        AddColumn(DatabaseConstants.MessageType, "TEXT").NotNull();

        if (durability.MessageIdentity == MessageIdentity.IdOnly)
        {
            AddColumn(DatabaseConstants.ReceivedAt, "TEXT");
        }
        else
        {
            AddColumn(DatabaseConstants.ReceivedAt, "TEXT").AsPrimaryKey();
        }

        AddColumn(DatabaseConstants.KeepUntil, "TEXT");

        // GH-5167: the envelope's GroupId, so scheduled message management can find, cancel and reschedule the
        // scheduled messages of one business identifier (booking/{id}). Nullable, so an existing table migrates
        // by gaining a column that is null for every row already there.
        AddColumn(DatabaseConstants.GroupId, "TEXT");

        // GH-5193: always created (unless AlwaysProvisionOptionalSchemaObjects is off), whether or not
        // InboxStaleTime is set; only the statements that read and write it follow InboxStaleTime
        if (durability.ProvisionsIncomingTimestamp)
        {
            AddColumn(DatabaseConstants.Timestamp, "TEXT").DefaultValueByExpression("(datetime('now'))");
        }

        // GH-6785: the same partial indexes PostgreSQL and SQL Server have (GH-3971/GH-4316/GH-4318/GH-5346), for the
        // orphan sweep, recovery, the expired-handled cleanup and the scheduled poll. Each covers only the rows its
        // query reads, which matters here more than anywhere: every scan holds up SQLite's one writer.
        // Partial, or SQLite reads recovery's `owner_id = 0` through it: every handled row. SQLite only uses a partial
        // index when the query repeats its predicate, so the statements that look rows up by owner say `owner_id <> 0`
        Indexes.Add(new IndexDefinition($"idx_{Identifier.Name}_owner")
        {
            Columns = [DatabaseConstants.OwnerId],
            Predicate = $"{DatabaseConstants.OwnerId} <> 0"
        });

        Indexes.Add(new IndexDefinition($"idx_{Identifier.Name}_recover")
        {
            Columns = [DatabaseConstants.ReceivedAt],
            Predicate = $"{DatabaseConstants.Status} = 'Incoming' AND {DatabaseConstants.OwnerId} = 0"
        });

        // GH-6894: the stale half of a ServerlessWithOutbox pass's inbox recovery, `status = 'Incoming' and
        // owner_id <> 0 and timestamp <= <cutoff>`, the rows a request claimed and never finished. Partial on the owned
        // Incoming rows. Opt-in outside ServerlessWithOutbox, and ignored rather than dropped when not provisioned
        var staleIndexName = $"idx_{Identifier.Name}_stale";
        if (durability.ProvisionsIncomingStaleTimeIndex)
        {
            Indexes.Add(new IndexDefinition(staleIndexName)
            {
                Columns = [DatabaseConstants.Timestamp],
                Predicate = $"{DatabaseConstants.Status} = 'Incoming' AND {DatabaseConstants.OwnerId} <> 0"
            });
        }
        else
        {
            IgnoreIndex(staleIndexName);
        }

        Indexes.Add(new IndexDefinition($"idx_{Identifier.Name}_keep_until")
        {
            Columns = [DatabaseConstants.KeepUntil],
            Predicate = $"{DatabaseConstants.Status} = 'Handled'"
        });

        Indexes.Add(new IndexDefinition($"idx_{Identifier.Name}_scheduled")
        {
            Columns = [DatabaseConstants.ExecutionTime],
            Predicate = $"{DatabaseConstants.Status} = 'Scheduled'"
        });

        // GH-6784: this store compares lower(id), because ids reach the table as Guid parameters (upper case) and
        // as text (lower case). The TEXT primary key cannot serve that comparison, so every lookup by id scanned the
        // table under the write lock. An index on the expression can
        Indexes.Add(new IndexDefinition($"idx_{Identifier.Name}_lower_id")
        {
            Expression = $"lower({DatabaseConstants.Id})"
        });

        // GH-5167: serves ScheduledMessageQuery.GroupId (query, cancel, reschedule by group), partial on the Scheduled slice
        Indexes.Add(new IndexDefinition($"idx_{Identifier.Name}_group_id")
        {
            Columns = [DatabaseConstants.GroupId],
            Predicate = $"{DatabaseConstants.Status} = 'Scheduled'"
        });
    }
}
