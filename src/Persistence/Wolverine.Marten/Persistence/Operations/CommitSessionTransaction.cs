using System.Data.Common;
using Marten.Internal;
using Weasel.Core;
using Weasel.Storage;

namespace Wolverine.Marten.Persistence.Operations;

/// <summary>
/// Changes nothing. Queued into a Marten session whose transaction already holds something to commit, because
/// <c>SaveChangesAsync</c> skips a session with nothing queued.
/// </summary>
/// <remarks>
/// Deliberately not a <c>NoDataReturnedCall</c>, which anything queued with <c>QueueSqlCommand</c> is. The statement
/// returns a row, and Marten only steps over the result set of an operation that owns up to having one. Otherwise the next operation
/// reads this row as its own answer and every answer after it moves by one. That hid a failed optimistic concurrency
/// check: PostgreSQL skipped the stale write, nothing was thrown, and the rest of the batch was committed without it.
/// Marten 10.8 refuses a batch like that (marten#6502).
/// </remarks>
internal class CommitSessionTransaction : global::Marten.Internal.Operations.IStorageOperation
{
    public Type DocumentType => typeof(Envelope);

    public OperationRole Role() => OperationRole.Other;

    public void ConfigureCommand(Weasel.Postgresql.ICommandBuilder builder, IStorageSession session)
        => builder.Append("select 1");

    public void Postprocess(DbDataReader reader, IList<Exception> exceptions)
    {
        // Marten moves past the row by itself
    }

    public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
        => Task.CompletedTask;
}
