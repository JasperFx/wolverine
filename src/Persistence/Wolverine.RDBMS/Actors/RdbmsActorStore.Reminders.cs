using System.Data.Common;

namespace Wolverine.RDBMS.Actors;

internal sealed partial class RdbmsActorStore
{
    // GH-6257 fills these in: a completed actor's reminders, and a purged tenant's, go with it
    private Task completeRemindersAsync(DbConnection conn, DbTransaction tx, string uri, CancellationToken token)
        => Task.CompletedTask;

    private Task deleteTenantRemindersAsync(DbConnection conn, DbTransaction tx, string tenantId,
        CancellationToken token)
        => Task.CompletedTask;
}
