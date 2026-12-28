using System.Data.Common;
using Marten.Internal;
using Marten.Internal.Operations;
using Marten.Services;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Storage;
using Wolverine.Actors;
using Wolverine.Postgresql;
using Wolverine.RDBMS;

namespace Wolverine.Marten.Persistence.Operations;

/// <summary>
///     GH-6257. Writes an actor's reminder changes in the Marten session's own transaction, so a reminder advances in
///     the same commit as the actor's state. PostgreSQL only, so the upsert is an <c>on conflict</c>
/// </summary>
internal class ApplyActorReminderChanges : global::Marten.Internal.Operations.IStorageOperation, NoDataReturnedCall
{
    private readonly string _table;
    private readonly IReadOnlyList<ActorReminderChange> _changes;

    public ApplyActorReminderChanges(PostgresqlMessageStore store, IReadOnlyList<ActorReminderChange> changes)
    {
        _table = store.ActorRemindersFullName;
        _changes = changes;
    }

    public void ConfigureCommand(Weasel.Postgresql.ICommandBuilder builder, IStorageSession session)
    {
        for (var i = 0; i < _changes.Count; i++)
        {
            // GH-7017: PostgreSQL refuses to prepare a command that holds two statements, so each change is its own command
            if (i > 0) builder.StartNewCommand();

            var change = _changes[i];
            if (change.Upsert is not { } reminder)
            {
                builder.Append($"delete from {_table} where {DatabaseConstants.ActorUri} = ");
                builder.AppendParameter(change.ActorUri);
                builder.Append($" and {DatabaseConstants.ReminderName} = ");
                builder.AppendParameter(change.Name);
                builder.Append(";");
                continue;
            }

            builder.Append(
                $"insert into {_table} ({DatabaseConstants.ActorUri}, {DatabaseConstants.ReminderName}, {DatabaseConstants.ActorAlias}, " +
                $"{DatabaseConstants.TenantId}, {DatabaseConstants.PlacementHash}, {DatabaseConstants.ReminderMessageType}, " +
                $"{DatabaseConstants.ReminderBody}, {DatabaseConstants.ReminderNextDue}, {DatabaseConstants.ReminderInterval}, " +
                $"{DatabaseConstants.ReminderCron}, {DatabaseConstants.ReminderPolicy}) values (");
            builder.AppendParameter(reminder.ActorUri);
            builder.Append(", ");
            builder.AppendParameter(reminder.Name);
            builder.Append(", ");
            builder.AppendParameter(reminder.Alias);
            builder.Append(", ");
            builder.AppendParameter((object?)reminder.TenantId ?? DBNull.Value);
            builder.Append(", ");
            builder.AppendParameter(reminder.PlacementHash);
            builder.Append(", ");
            builder.AppendParameter(reminder.MessageType);
            builder.Append(", ");
            builder.AppendParameter(reminder.Body);
            builder.Append(", ");
            builder.AppendParameter(reminder.NextDue);
            builder.Append(", ");
            builder.AppendParameter(reminder.Interval.HasValue
                ? (long)reminder.Interval.Value.TotalMilliseconds
                : DBNull.Value);
            builder.Append(", ");
            builder.AppendParameter((object?)reminder.Cron ?? DBNull.Value);
            builder.Append(", ");
            builder.AppendParameter((object?)ActorReminderPolicy.Write(reminder.Policy, reminder.Fired) ?? DBNull.Value);
            builder.Append(
                $") on conflict ({DatabaseConstants.ActorUri}, {DatabaseConstants.ReminderName}) do update set " +
                $"{DatabaseConstants.ActorAlias} = excluded.{DatabaseConstants.ActorAlias}, " +
                $"{DatabaseConstants.TenantId} = excluded.{DatabaseConstants.TenantId}, " +
                $"{DatabaseConstants.PlacementHash} = excluded.{DatabaseConstants.PlacementHash}, " +
                $"{DatabaseConstants.ReminderMessageType} = excluded.{DatabaseConstants.ReminderMessageType}, " +
                $"{DatabaseConstants.ReminderBody} = excluded.{DatabaseConstants.ReminderBody}, " +
                $"{DatabaseConstants.ReminderNextDue} = excluded.{DatabaseConstants.ReminderNextDue}, " +
                $"{DatabaseConstants.ReminderInterval} = excluded.{DatabaseConstants.ReminderInterval}, " +
                $"{DatabaseConstants.ReminderCron} = excluded.{DatabaseConstants.ReminderCron}, " +
                $"{DatabaseConstants.ReminderPolicy} = excluded.{DatabaseConstants.ReminderPolicy};");
        }
    }

    public void Postprocess(DbDataReader reader, IList<Exception> exceptions)
    {
        // Nothing
    }

    public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
    {
        return Task.CompletedTask;
    }

    public OperationRole Role()
    {
        return OperationRole.Other;
    }

    // Like the other envelope-table operations: Marten only needs a type it already knows how to treat
    public Type DocumentType => typeof(Envelope);
}
