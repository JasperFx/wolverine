using System.Data.Common;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;
using Wolverine.RDBMS;

namespace Wolverine.Postgresql.Schema;

internal class IncomingEnvelopeTable : Table
{
    public IncomingEnvelopeTable(DurabilitySettings durability, string schemaName) : base(
        new DbObjectName(schemaName, DatabaseConstants.IncomingTable))
    {
        AddColumn<Guid>(DatabaseConstants.Id).AsPrimaryKey();
        AddColumn<string>(DatabaseConstants.Status).NotNull();
        AddColumn<int>(DatabaseConstants.OwnerId).NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.ExecutionTime).DefaultValueByExpression("NULL");
        AddColumn<int>(DatabaseConstants.Attempts).DefaultValue(0);
        AddColumn(DatabaseConstants.Body, "bytea").NotNull();

        AddColumn<string>(DatabaseConstants.MessageType).NotNull();

        if (durability.MessageIdentity == MessageIdentity.IdOnly)
        {
            AddColumn<string>(DatabaseConstants.ReceivedAt);
        }
        else
        {
            AddColumn<string>(DatabaseConstants.ReceivedAt).AsPrimaryKey();
        }
        
        
        AddColumn<DateTimeOffset>(DatabaseConstants.KeepUntil);

        // GH-5167: the envelope's GroupId, so scheduled message management can find, cancel and reschedule the
        // scheduled messages of one business identifier (booking/{id}). Nullable, so an existing table migrates
        // by gaining a column that is null for every row already there.
        AddColumn<string>(DatabaseConstants.GroupId);
        
        // GH-5193: always created (unless AlwaysProvisionOptionalSchemaObjects is off), whether or not
        // InboxStaleTime is set; only the statements that read and write it follow InboxStaleTime
        if (durability.ProvisionsIncomingTimestamp)
        {
            AddColumn<DateTimeOffset>(DatabaseConstants.Timestamp).DefaultValueByExpression("now()");
        }

        if (durability.EnableInboxPartitioning)
        {
            ModifyColumn(DatabaseConstants.Status).AsPrimaryKey();
            PartitionByList(DatabaseConstants.Status)
                .AddPartition("incoming", EnvelopeStatus.Incoming.ToString())
                .AddPartition("scheduled", EnvelopeStatus.Scheduled.ToString())
                .AddPartition("handled", EnvelopeStatus.Handled.ToString());
        }
        
        

        // GH-3971: the orphaned-message sweep asks `owner_id in (<dead owners>)`, worked out in memory
        // first, precisely so it can use this index. The predicate it replaced --
        // `owner_id <> 0 and owner_id not in (<live nodes>)` -- could not: the selective part is the
        // NOT IN, and everything else matches nearly every row in a healthy fleet, so it was a full scan
        // per database on every polling cycle. Partial because owner_id = 0 (unowned) is the one value
        // the sweep never asks for and, on a busy inbox, a large share of the rows.
        Indexes.Add(new IndexDefinition(PostgresqlIdentifier.Shorten($"idx_{DatabaseConstants.IncomingTable}_owner"))
        {
            Columns = [DatabaseConstants.OwnerId],
            Predicate = $"{DatabaseConstants.OwnerId} <> 0"
        });

        // GH-4316: the owner index above deliberately excludes owner_id = 0, but that is exactly
        // what the 5-second recovery poll asks for (`status = 'Incoming' and owner_id = 0 group by
        // received_at`) and what the per-listener recovery page load filters on — so recovery was
        // a full scan of an inbox dominated by retained Handled rows, every cycle, per database,
        // per node. Partial on the recoverable predicate so the index holds only unowned incoming
        // rows and the poll degrades to an empty index-only scan when there is nothing to recover.
        Indexes.Add(new IndexDefinition(PostgresqlIdentifier.Shorten($"idx_{DatabaseConstants.IncomingTable}_recover"))
        {
            Columns = [DatabaseConstants.ReceivedAt],
            Predicate = $"{DatabaseConstants.Status} = 'Incoming' AND {DatabaseConstants.OwnerId} = 0"
        });

        // GH-6894: the stale half of a ServerlessWithOutbox pass's inbox recovery and its count ask for
        // `status = 'Incoming' and owner_id <> 0 and timestamp <= <cutoff>`, the rows a request claimed and never
        // finished. The recover index above holds only unowned rows and the owner index carries neither status nor the
        // stale clock, so without this both scanned the inbox. Partial on the owned Incoming rows, the in-flight set.
        // Opt-in outside ServerlessWithOutbox; when it is not provisioned it is ignored rather than dropped, so one
        // built by hand or by a serverless process sharing the schema stays. Built concurrently when added to an
        // existing table, so the migration does not block writes to the inbox
        var staleIndexName = PostgresqlIdentifier.Shorten($"idx_{DatabaseConstants.IncomingTable}_stale");
        if (durability.ProvisionsIncomingStaleTimeIndex)
        {
            Indexes.Add(new IndexDefinition(staleIndexName)
            {
                Columns = [DatabaseConstants.Timestamp],
                Predicate = $"{DatabaseConstants.Status} = 'Incoming' AND {DatabaseConstants.OwnerId} <> 0",
                IsConcurrent = true
            });
        }
        else
        {
            IgnoreIndex(staleIndexName);
        }

        // GH-4316: the 60-second expired-handled cleanup probes `status = 'Handled' and
        // keep_until <= now`, which had no supporting index — a full scan of the largest slice of
        // the inbox on every cycle. Partial on the Handled slice so the probe only ever touches
        // rows the sweep could delete.
        Indexes.Add(new IndexDefinition(PostgresqlIdentifier.Shorten($"idx_{DatabaseConstants.IncomingTable}_keep_until"))
        {
            Columns = [DatabaseConstants.KeepUntil],
            Predicate = $"{DatabaseConstants.Status} = 'Handled'"
        });

        // GH-5346: the scheduled-message poll asks `status = 'Scheduled' and execution_time <= now
        // order by execution_time limit N` every ScheduledJobPollingTime, inside the advisory-lock
        // transaction, and nothing above serves it — a full scan plus a sort of an inbox dominated by
        // retained Handled rows. SQL Server got this index in GH-4318. Partial on the Scheduled slice
        // so the poll is an index range scan already in execution_time order, and an empty probe when
        // nothing is due. The durability pass's due-scheduled load and count and the scheduled-message
        // admin listing filter on the same slice.
        Indexes.Add(new IndexDefinition(PostgresqlIdentifier.Shorten($"idx_{DatabaseConstants.IncomingTable}_scheduled"))
        {
            Columns = [DatabaseConstants.ExecutionTime],
            Predicate = $"{DatabaseConstants.Status} = 'Scheduled'"
        });

        // GH-5167: serves ScheduledMessageQuery.GroupId (query, cancel, reschedule by group), partial on the Scheduled slice
        Indexes.Add(new IndexDefinition(PostgresqlIdentifier.Shorten($"idx_{DatabaseConstants.IncomingTable}_group_id"))
        {
            Columns = [DatabaseConstants.GroupId],
            Predicate = $"{DatabaseConstants.Status} = 'Scheduled'"
        });
    }

    /// <summary>
    /// GH-5519. Rebuilds a partitioned inbox as an unpartitioned one in a way PostgreSQL accepts, see
    /// <see cref="IncomingEnvelopeTableDelta" />
    /// </summary>
    public override async Task<ISchemaObjectDelta> CreateDeltaAsync(DbDataReader reader, CancellationToken ct = default)
    {
        var delta = (TableDelta)await base.CreateDeltaAsync(reader, ct);
        return new IncomingEnvelopeTableDelta(this, delta.Actual);
    }
}
