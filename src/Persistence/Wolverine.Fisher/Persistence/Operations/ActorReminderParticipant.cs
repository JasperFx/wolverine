using Microsoft.Data.Sqlite;
using Fisher;
using Wolverine.Actors;
using Wolverine.RDBMS.Actors;

namespace Wolverine.Fisher.Persistence.Operations;

/// <summary>
///     GH-6359. Writes an actor's reminder changes in the Fisher session's own transaction, so a reminder advances in
///     the same commit as the actor's state. The Fisher twin of the Marten <c>ApplyActorReminderChanges</c> operation
/// </summary>
internal class ActorReminderParticipant : ITransactionParticipant
{
    private readonly RdbmsActorStore _store;
    private readonly IReadOnlyList<ActorReminderChange> _changes;

    public ActorReminderParticipant(RdbmsActorStore store, IReadOnlyList<ActorReminderChange> changes)
    {
        _store = store;
        _changes = changes;
    }

    public Task BeforeCommitAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken token)
        => _store.ApplyReminderChangesAsync(connection, transaction, _changes, token);
}
