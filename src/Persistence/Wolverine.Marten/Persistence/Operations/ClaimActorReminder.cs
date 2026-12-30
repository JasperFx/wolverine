using System.Data.Common;
using Marten.Internal;
using Marten.Internal.Operations;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Storage;
using Wolverine.Actors;
using Wolverine.Postgresql;
using Wolverine.RDBMS;

namespace Wolverine.Marten.Persistence.Operations;

/// <summary>
///     Moves a delivered reminder on, or deletes it, in the Marten session's own transaction, if the stored reminder is
///     still at the occurrence that was delivered (<see cref="ActorReminderChange.IfStillDueAt" />). When another node that
///     owned the actor's slot at the same time got there first, the statement returns no row and the transaction fails.
///     Unlike <see cref="ApplyActorReminderChanges" /> its result is read, so it is an operation of its own
/// </summary>
internal class ClaimActorReminder : global::Marten.Internal.Operations.IStorageOperation
{
    private readonly string _table;
    private readonly ActorReminderChange _change;

    public ClaimActorReminder(PostgresqlMessageStore store, ActorReminderChange change)
    {
        _table = store.ActorRemindersFullName;
        _change = change;
    }

    public void ConfigureCommand(Weasel.Postgresql.ICommandBuilder builder, IStorageSession session)
    {
        if (_change.Upsert is { } reminder)
        {
            builder.Append($"update {_table} set {DatabaseConstants.ActorAlias} = ");
            builder.AppendParameter(reminder.Alias);
            builder.Append($", {DatabaseConstants.TenantId} = ");
            builder.AppendParameter((object?)reminder.TenantId ?? DBNull.Value);
            builder.Append($", {DatabaseConstants.PlacementHash} = ");
            builder.AppendParameter(reminder.PlacementHash);
            builder.Append($", {DatabaseConstants.ReminderMessageType} = ");
            builder.AppendParameter(reminder.MessageType);
            builder.Append($", {DatabaseConstants.ReminderBody} = ");
            builder.AppendParameter(reminder.Body);
            builder.Append($", {DatabaseConstants.ReminderNextDue} = ");
            builder.AppendParameter(reminder.NextDue);
            builder.Append($", {DatabaseConstants.ReminderInterval} = ");
            builder.AppendParameter(reminder.Interval.HasValue
                ? (long)reminder.Interval.Value.TotalMilliseconds
                : DBNull.Value);
            builder.Append($", {DatabaseConstants.ReminderCron} = ");
            builder.AppendParameter((object?)reminder.Cron ?? DBNull.Value);
            builder.Append($", {DatabaseConstants.ReminderPolicy} = ");
            builder.AppendParameter((object?)ActorReminderPolicy.Write(reminder.Policy, reminder.Fired) ?? DBNull.Value);
        }
        else
        {
            builder.Append($"delete from {_table}");
        }

        var due = _change.IfStillDueAt!.Value;
        builder.Append($" where {DatabaseConstants.ActorUri} = ");
        builder.AppendParameter(_change.ActorUri);
        builder.Append($" and {DatabaseConstants.ReminderName} = ");
        builder.AppendParameter(_change.Name);
        builder.Append($" and {DatabaseConstants.ReminderNextDue} >= ");
        builder.AppendParameter(due - ActorReminderChange.DueTolerance);
        builder.Append($" and {DatabaseConstants.ReminderNextDue} <= ");
        builder.AppendParameter(due + ActorReminderChange.DueTolerance);
        builder.Append(" returning 1;");
    }

    // Thrown rather than added to the exceptions: beside a version conflict in the same batch, Marten would throw both as
    // one AggregateException, and the message would be retried for the conflict
    public void Postprocess(DbDataReader reader, IList<Exception> exceptions)
    {
        if (!reader.Read()) throw new StaleActorReminderException(_change);
    }

    public async Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
    {
        if (!await reader.ReadAsync(token).ConfigureAwait(false)) throw new StaleActorReminderException(_change);
    }

    public OperationRole Role()
    {
        return OperationRole.Other;
    }

    // Like the other envelope-table operations: Marten only needs a type it already knows how to treat
    public Type DocumentType => typeof(Envelope);
}
