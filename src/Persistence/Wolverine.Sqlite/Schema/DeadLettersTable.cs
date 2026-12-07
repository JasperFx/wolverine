using Weasel.Core;
using Weasel.Sqlite;
using Weasel.Sqlite.Tables;
using Wolverine.RDBMS;

namespace Wolverine.Sqlite.Schema;

internal class DeadLettersTable : Table
{
    public DeadLettersTable(DurabilitySettings durability, string schemaName) : base(
        new SqliteObjectName(TablePrefixing.Apply(schemaName, DatabaseConstants.DeadLetterTable)))
    {
        // GH-3943: SQLite has no schemas, so the configured schema name is a table name prefix.
        // Index names share the one namespace with tables here, so they take the prefix too —
        // otherwise two prefixed table sets in the same file collide on the index name.
        var tableName = TablePrefixing.Apply(schemaName, DatabaseConstants.DeadLetterTable);

        AddColumn(DatabaseConstants.Id, "TEXT").AsPrimaryKey();
        AddColumn(DatabaseConstants.ExecutionTime, "TEXT");
        AddColumn(DatabaseConstants.Body, "BLOB").NotNull();
        AddColumn(DatabaseConstants.MessageType, "TEXT").NotNull();

        // GH-6166: under MessageIdentity.IdAndDestination the destination is part of the dead letter's key, as it is
        // for the inbox here and for the dead letters of every other relational store. Keyed by the id alone, the
        // second destination's dead letter of one envelope id was refused as a duplicate, read as "already dead
        // lettered", and lost along with its inbox row. A dead letter without a destination is written with
        // DatabaseConstants.UnknownReceivedAt, so the column is never null
        if (durability.MessageIdentity == MessageIdentity.IdOnly)
        {
            AddColumn(DatabaseConstants.ReceivedAt, "TEXT");
        }
        else
        {
            AddColumn(DatabaseConstants.ReceivedAt, "TEXT").AsPrimaryKey().NotNull();
        }

        AddColumn("source", "TEXT");
        AddColumn("explanation", "TEXT");
        AddColumn("exception_text", "TEXT");
        AddColumn("exception_type", "TEXT");
        AddColumn("exception_message", "TEXT");
        AddColumn(DatabaseConstants.SentAt, "TEXT").NotNull().DefaultValueByExpression("(datetime('now'))");
        AddColumn(DatabaseConstants.Replayable, "INTEGER").DefaultValue(1);

        // GH-3279: DLQ replay and cleanup both filter on `replayable`; a partial index scoped to the
        // handful of replayable rows keeps both off a full-table scan.
        Indexes.Add(new IndexDefinition($"idx_{tableName}_replayable")
        {
            Columns = [DatabaseConstants.Replayable],
            Predicate = $"{DatabaseConstants.Replayable} = 1"
        });

        // GH-5209: failure fingerprint, replay history and archived state. Nullable, so additive for an existing table
        AddColumn(DatabaseConstants.FailureGroup, "TEXT");
        AddColumn(DatabaseConstants.FailureTitle, "TEXT");
        AddColumn(DatabaseConstants.FailedAt, "TEXT");
        AddColumn(DatabaseConstants.FirstFailedAt, "TEXT");
        AddColumn(DatabaseConstants.ReplayCount, "INTEGER");
        AddColumn(DatabaseConstants.LastReplayedAt, "TEXT");
        AddColumn(DatabaseConstants.ArchivedAt, "TEXT");

        Indexes.Add(new IndexDefinition($"idx_{tableName}_{DatabaseConstants.FailureGroup}")
        {
            Columns = [DatabaseConstants.FailureGroup]
        });

        // GH-5557: the saga id of the dead lettered envelope, so one saga's dead letters can be found. Nullable
        AddColumn(DatabaseConstants.SagaId, "TEXT");
        Indexes.Add(new IndexDefinition($"idx_{tableName}_{DatabaseConstants.SagaId}")
        {
            Columns = [DatabaseConstants.SagaId]
        });

        // GH-5556: why Wolverine dead lettered the message (compensated, compensation-failed, ...). Nullable
        AddColumn(DatabaseConstants.Tag, "TEXT");
        Indexes.Add(new IndexDefinition($"idx_{tableName}_{DatabaseConstants.Tag}")
        {
            Columns = [DatabaseConstants.Tag]
        });

        if (durability.DeadLetterQueueExpirationEnabled)
        {
            // GH-3071 — every other RDBMS backend (Postgres, SqlServer, MySql,
            // Oracle) names this column `expires` (DatabaseConstants.Expires)
            // because that's what the shared DLQ insert path in
            // `DatabasePersistence.WriteDeadLetter` and the cleanup query in
            // `DeleteExpiredDeadLetterMessagesOperation` both reference. The
            // Sqlite schema previously named it `keep_until`
            // (DatabaseConstants.KeepUntil), which provisioned a column the
            // shared SQL never wrote to and failed the cleanup job with
            // `no such column: expires`. Aligning with the rest of the
            // backends closes the schema-vs-SQL gap.
            AddColumn(DatabaseConstants.Expires, "TEXT");

            // Same story for the expiration sweep, which filters on `expires`.
            Indexes.Add(new IndexDefinition($"idx_{tableName}_expires")
            {
                Columns = [DatabaseConstants.Expires],
                Predicate = $"{DatabaseConstants.Expires} is not null"
            });
        }
    }
}
