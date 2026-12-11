using System.Data.Common;
using Marten.Internal;
using Npgsql;
using Weasel.Postgresql;
using Weasel.Storage;

namespace Wolverine.Marten.Persistence.Operations;

/// <summary>
/// GH-6439. SQL against Wolverine's own envelope tables, queued into a Marten session so it commits in the session's
/// transaction. It is what <c>IDocumentSession.QueueSqlCommand</c> queues -- the same placeholder parsing, parameter
/// typing and no-data-returned marker -- except for the document type it reports.
/// </summary>
/// <remarks>
/// Marten's <c>QueueSqlCommand</c> reports <c>StorageFeatures</c>, and with schema auto-creation on, the session's
/// save checks that feature's storage the first time in each process. Applying the schema at startup does not mark
/// <c>StorageFeatures</c> as checked unless the store has extended schema objects, so the first durable-inbox commit
/// of every process ran a schema check behind Weasel's in-process migration lock. When the database stalled under that
/// check, every other handler in the process committing at the same time waited on the lock and failed after five
/// seconds with a <see cref="TimeoutException" />, and their messages were dead-lettered. These statements touch
/// Wolverine's tables, so like <see cref="StoreIncomingEnvelope" /> they report <see cref="Envelope" />, a type the
/// startup schema apply already covers.
/// </remarks>
internal class QueuedEnvelopeSql : QueuedSqlOperation, global::Marten.Internal.Operations.IStorageOperation
{
    public QueuedEnvelopeSql(string sql, params object?[] parameterValues) : base(sql, '?', parameterValues)
    {
        DocumentType = typeof(Envelope);
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        base.ConfigureCommand(builder, session);
    }

    // As Marten's QueueSqlCommand does: an NpgsqlDbType inferred from each value's CLR type
    protected override void BindParameter(DbParameter parameter, object? value)
    {
        if (value != null && parameter is NpgsqlParameter npgsqlParameter &&
            PostgresqlProvider.Instance.TryGetDbType(value.GetType()) is { } dbType)
        {
            npgsqlParameter.NpgsqlDbType = dbType;
        }

        base.BindParameter(parameter, value);
    }
}
