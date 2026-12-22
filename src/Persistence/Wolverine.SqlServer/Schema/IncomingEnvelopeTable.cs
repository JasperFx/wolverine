using Weasel.Core;
using Weasel.SqlServer.Tables;
using Wolverine.RDBMS;

namespace Wolverine.SqlServer.Schema;

internal class IncomingEnvelopeTable : Table
{
    public IncomingEnvelopeTable(DurabilitySettings durability, string schemaName) : base(
        new DbObjectName(schemaName, DatabaseConstants.IncomingTable))
    {
        AddColumn<Guid>(DatabaseConstants.Id).NotNull().AsPrimaryKey();
        AddColumn("status", "varchar(25)").NotNull();
        AddColumn<int>(DatabaseConstants.OwnerId).NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.ExecutionTime).DefaultValueByExpression("NULL");
        AddColumn<int>(DatabaseConstants.Attempts).DefaultValue(0);
        AddColumn(DatabaseConstants.Body, "varbinary(max)").NotNull();

        AddColumn(DatabaseConstants.MessageType, "varchar(250)").NotNull();

        if (durability.MessageIdentity == MessageIdentity.IdOnly)
        {
            AddColumn(DatabaseConstants.ReceivedAt, "varchar(250)").NotNull();
        }
        else
        {
            AddColumn(DatabaseConstants.ReceivedAt, "varchar(250)").AsPrimaryKey().NotNull();
        }
        
        AddColumn<DateTimeOffset>(DatabaseConstants.KeepUntil);

        // GH-5167: the envelope's GroupId, so scheduled message management can find, cancel and reschedule the
        // scheduled messages of one business identifier (booking/{id}). Nullable, so an existing table migrates
        // by gaining a column that is null for every row already there.
        AddColumn(DatabaseConstants.GroupId, "varchar(500)");
        
        // GH-5193: always created (unless AlwaysProvisionOptionalSchemaObjects is off), whether or not
        // InboxStaleTime is set; only the statements that read and write it follow InboxStaleTime
        if (durability.ProvisionsIncomingTimestamp)
        {
            AddColumn<DateTimeOffset>(DatabaseConstants.Timestamp).DefaultValueByExpression("GETUTCDATE()");
        }

        // GH-3971: the orphaned-message sweep asks `owner_id in (<dead owners>)`, worked out in memory
        // first, precisely so it can use this index. The predicate it replaced --
        // `owner_id <> 0 and owner_id not in (<live nodes>)` -- could not: the selective part is the
        // NOT IN, and everything else matches nearly every row in a healthy fleet, so it was a full scan
        // per database on every polling cycle. Partial because owner_id = 0 (unowned) is the one value
        // the sweep never asks for and, on a busy inbox, a large share of the rows.
        //
        // GH-6027: keyed on (owner_id, received_at), not owner_id alone. A listener's release on drain asks for
        // `owner_id = @owner and received_at = @uri`; with owner_id alone its seek covered the node's whole in-flight
        // range at every listener, so the ~100 releases of one host shutdown each waited on -- and deadlocked with --
        // any in-flight mark-as-handled for another listener's row (that update takes the PK lock, then the owner-index
        // key, because it sets owner_id to 0). owner_id still leads, so the sweep's `owner_id in (...)` seeks as before
        Indexes.Add(new IndexDefinition($"idx_{DatabaseConstants.IncomingTable}_owner")
        {
            Columns = [DatabaseConstants.OwnerId, DatabaseConstants.ReceivedAt],
            Predicate = $"[{DatabaseConstants.OwnerId}]<>0"
        });

        // GH-4316: the owner index above deliberately excludes owner_id = 0, but that is exactly
        // what the 5-second recovery poll asks for (`status = 'Incoming' and owner_id = 0 group by
        // received_at`) and what the per-listener recovery page load filters on — so recovery was
        // a full scan of an inbox dominated by retained Handled rows, every cycle, per database,
        // per node. Filtered on the recoverable predicate so the index holds only unowned incoming
        // rows and the poll degrades to an empty index seek when there is nothing to recover.
        Indexes.Add(new IndexDefinition($"idx_{DatabaseConstants.IncomingTable}_recover")
        {
            Columns = [DatabaseConstants.ReceivedAt],
            Predicate = $"[{DatabaseConstants.Status}]='Incoming' AND [{DatabaseConstants.OwnerId}]=0"
        });

        // GH-6894: the stale half of a ServerlessWithOutbox pass's inbox recovery and its count ask for
        // `status = 'Incoming' and owner_id <> 0 and timestamp <= <cutoff>`, the rows a request claimed and never
        // finished. The recover index above holds only unowned rows and the owner index carries neither status nor the
        // stale clock, so without this both were clustered index scans. Filtered on the owned Incoming rows, the
        // in-flight set. Opt-in outside ServerlessWithOutbox; when it is not provisioned it is ignored rather than
        // dropped, so one built by hand (WITH (ONLINE = ON)) or by a serverless process sharing the schema stays
        var staleIndexName = $"idx_{DatabaseConstants.IncomingTable}_stale";
        if (durability.ProvisionsIncomingStaleTimeIndex)
        {
            Indexes.Add(new IndexDefinition(staleIndexName)
            {
                Columns = [DatabaseConstants.Timestamp],
                Predicate = $"[{DatabaseConstants.Status}]='Incoming' AND [{DatabaseConstants.OwnerId}]<>0"
            });
        }
        else
        {
            IgnoreIndex(staleIndexName);
        }

        // GH-4316: the 60-second expired-handled cleanup probes `status = 'Handled' and
        // keep_until <= now`, which had no supporting index — a full scan of the largest slice of
        // the inbox on every cycle. Filtered on the Handled slice so the probe only ever touches
        // rows the sweep could delete.
        Indexes.Add(new IndexDefinition($"idx_{DatabaseConstants.IncomingTable}_keep_until")
        {
            Columns = [DatabaseConstants.KeepUntil],
            Predicate = $"[{DatabaseConstants.Status}]='Handled'"
        });

        // GH-4318: earns its keep twice. The scheduled-message promotion poll
        // (`status = 'Scheduled' and execution_time <= now order by execution_time`) gets an
        // index seek instead of a full scan every recovery cycle, and the filtered index's own
        // sys.dm_db_partition_stats row count gives FetchCountsAsync the Scheduled slice for
        // free — the per-status metrics split no longer needs a `group by status` scan.
        Indexes.Add(new IndexDefinition($"idx_{DatabaseConstants.IncomingTable}_scheduled")
        {
            Columns = [DatabaseConstants.ExecutionTime],
            Predicate = $"[{DatabaseConstants.Status}]='Scheduled'"
        });

        // GH-5167: serves ScheduledMessageQuery.GroupId (query, cancel, reschedule by group), filtered on the Scheduled slice
        Indexes.Add(new IndexDefinition($"idx_{DatabaseConstants.IncomingTable}_group_id")
        {
            Columns = [DatabaseConstants.GroupId],
            Predicate = $"[{DatabaseConstants.Status}]='Scheduled'"
        });
    }
}
