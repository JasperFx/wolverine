using System.Data.Common;
using JasperFx.Core;
using Weasel.Core;
using Wolverine.Actors;

namespace Wolverine.RDBMS.Actors;

// GH-6257. The wolverine_actor_reminders table: one row per (actor, reminder name), so replacing a reminder is one
// keyed write. Plain parameterized SQL that every relational store reads, in its ActorSqlDialect
internal sealed partial class RdbmsActorStore
{
    private const string ReminderFields =
        $"{DatabaseConstants.ActorUri}, {DatabaseConstants.ReminderName}, {DatabaseConstants.ActorAlias}, " +
        $"{DatabaseConstants.TenantId}, {DatabaseConstants.PlacementHash}, {DatabaseConstants.ReminderMessageType}, " +
        $"{DatabaseConstants.ReminderBody}, {DatabaseConstants.ReminderNextDue}, {DatabaseConstants.ReminderInterval}, " +
        $"{DatabaseConstants.ReminderCron}, {DatabaseConstants.ReminderPolicy}";

    private async Task completeRemindersAsync(DbConnection conn, DbTransaction tx, string uri, CancellationToken token)
    {
        await using var cmd = command(conn, $"delete from {_reminders} where {DatabaseConstants.ActorUri} = @uri", tx);
        cmd.With("uri", uri);
        await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private async Task deleteTenantRemindersAsync(DbConnection conn, DbTransaction tx, string tenantId,
        CancellationToken token)
    {
        await using var cmd = command(conn, $"delete from {_reminders} where {DatabaseConstants.TenantId} = @tenant", tx);
        cmd.With("tenant", tenantId);
        await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ActorReminder>> LoadRemindersAsync(IReadOnlyList<string> aliases, int slot,
        int slotCount, CancellationToken token)
    {
        if (aliases.Count == 0) return [];

        var aliasParameters = aliases.Select((_, i) => $"@a{i}").Join(", ");
        await using var connCmd = await openAsync(token).ConfigureAwait(false);
        await using var cmd = command(connCmd,
                $"select {ReminderFields} from {_reminders} where {_dialect.Modulo(DatabaseConstants.PlacementHash, "@count")} = @slot " +
                $"and {DatabaseConstants.ActorAlias} in ({aliasParameters})")
            .With("count", (long)slotCount)
            .With("slot", (long)slot);

        for (var i = 0; i < aliases.Count; i++)
        {
            cmd.With($"a{i}", aliases[i]);
        }

        return await readRemindersAsync(cmd, token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ActorReminder>> RemindersForAsync(string actorUri, CancellationToken token)
    {
        await using var connCmd = await openAsync(token).ConfigureAwait(false);
        await using var cmd = command(connCmd,
                $"select {ReminderFields} from {_reminders} where {DatabaseConstants.ActorUri} = @uri " +
                $"order by {DatabaseConstants.ReminderName}")
            .With("uri", actorUri);

        return await readRemindersAsync(cmd, token).ConfigureAwait(false);
    }

    public async Task ApplyReminderChangesAsync(IReadOnlyList<ActorReminderChange> changes, CancellationToken token)
    {
        if (changes.Count == 0) return;

        await using var conn = await openAsync(token).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(token).ConfigureAwait(false);
        await ApplyReminderChangesAsync(conn, tx, changes, token).ConfigureAwait(false);
        await tx.CommitAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    ///     Write reminder changes inside the caller's transaction, which is the actor's own when its state lives in this
    ///     database. Update, then insert if nothing was updated: an actor processes one message at a time, so nothing
    ///     else writes the same reminder in between, and no statement here is expected to fail
    /// </summary>
    internal async Task ApplyReminderChangesAsync(DbConnection conn, DbTransaction tx,
        IReadOnlyList<ActorReminderChange> changes, CancellationToken token)
    {
        foreach (var change in changes)
        {
            if (change.Upsert is not { } reminder)
            {
                await using var delete = command(conn, $"delete from {_reminders} where {DatabaseConstants.ActorUri} = @uri and {DatabaseConstants.ReminderName} = @name", tx);
                delete.With("uri", change.ActorUri).With("name", change.Name);
                await delete.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                continue;
            }

            await using var update = command(conn, $"update {_reminders} set {DatabaseConstants.ActorAlias} = @alias, {DatabaseConstants.TenantId} = @tenant, " +
                $"{DatabaseConstants.PlacementHash} = @hash, {DatabaseConstants.ReminderMessageType} = @type, " +
                $"{DatabaseConstants.ReminderBody} = @body, {DatabaseConstants.ReminderNextDue} = @due, " +
                $"{DatabaseConstants.ReminderInterval} = @interval, {DatabaseConstants.ReminderCron} = @cron, {DatabaseConstants.ReminderPolicy} = @policy " +
                $"where {DatabaseConstants.ActorUri} = @uri and {DatabaseConstants.ReminderName} = @name", tx);
            bindReminder(update, reminder);

            if (await update.ExecuteNonQueryAsync(token).ConfigureAwait(false) > 0) continue;

            await using var insert = command(conn, $"insert into {_reminders} ({ReminderFields}) values (@uri, @name, @alias, @tenant, @hash, @type, @body, @due, @interval, @cron, @policy)", tx);
            bindReminder(insert, reminder);
            await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }

    public async Task InsertRemindersIfAbsentAsync(IReadOnlyList<ActorReminder> reminders, CancellationToken token)
    {
        foreach (var reminder in reminders)
        {
            try
            {
                await using var connInsert = await openAsync(token).ConfigureAwait(false);
                await using var insert = command(connInsert,
                    $"insert into {_reminders} ({ReminderFields}) values (@uri, @name, @alias, @tenant, @hash, @type, @body, @due, @interval, @cron, @policy)");
                bindReminder(insert, reminder);
                await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            catch (Exception e) when (_isUniqueConstraintViolation(e))
            {
                // Already there: leave it alone
            }
        }
    }

    private static void bindReminder(DbCommand cmd, ActorReminder reminder)
    {
        cmd.With("uri", reminder.ActorUri)
            .With("name", reminder.Name)
            .With("alias", reminder.Alias)
            .With("tenant", (object?)reminder.TenantId ?? DBNull.Value)
            .With("hash", reminder.PlacementHash)
            .With("type", reminder.MessageType)
            .With("body", reminder.Body)
            .With("due", reminder.NextDue)
            .With("interval", reminder.Interval.HasValue ? (long)reminder.Interval.Value.TotalMilliseconds : DBNull.Value)
            .With("cron", (object?)reminder.Cron ?? DBNull.Value)
            .With("policy", (object?)ActorReminderPolicy.Write(reminder.Policy, reminder.Fired) ?? DBNull.Value);
    }

    private static async Task<IReadOnlyList<ActorReminder>> readRemindersAsync(DbCommand cmd, CancellationToken token)
    {
        var list = new List<ActorReminder>();
        await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            // GH-6948. Null for a reminder stored before reminder policies, which behaves as it always did
            var (policy, fired) = ActorReminderPolicy.Read(
                await reader.IsDBNullAsync(10, token).ConfigureAwait(false) ? null : reader.GetString(10));

            list.Add(new ActorReminder
            {
                Policy = policy,
                Fired = fired,
                ActorUri = reader.GetString(0),
                Name = reader.GetString(1),
                Alias = reader.GetString(2),
                TenantId = await reader.IsDBNullAsync(3, token).ConfigureAwait(false) ? null : reader.GetString(3),
                PlacementHash = Convert.ToInt64(reader.GetValue(4)),
                MessageType = reader.GetString(5),
                Body = reader.GetString(6),
                NextDue = await reader.GetFieldValueAsync<DateTimeOffset>(7, token).ConfigureAwait(false),
                Interval = await reader.IsDBNullAsync(8, token).ConfigureAwait(false)
                    ? null
                    : TimeSpan.FromMilliseconds(Convert.ToInt64(reader.GetValue(8))),
                Cron = await reader.IsDBNullAsync(9, token).ConfigureAwait(false) ? null : reader.GetString(9)
            });
        }

        return list;
    }
}
