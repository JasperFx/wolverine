using System.Data.Common;
using JasperFx.Core;
using Weasel.Core;
using Wolverine.Actors;

namespace Wolverine.RDBMS.Actors;

// GH-6257. The wolverine_actor_reminders table: one row per (actor, reminder name), so replacing a reminder is one
// keyed write. Plain parameterized SQL that every relational store reads, in its ActorSqlDialect
internal sealed partial class RdbmsActorStore
{
    /// <inheritdoc />
    public TimeSpan ReminderDueTolerance => _dialect.ReminderDueTolerance;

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

    public Task<IReadOnlyList<ActorReminder>> LoadRemindersAsync(IReadOnlyList<string> aliases, int slot,
        int slotCount, CancellationToken token) => loadSlotRemindersAsync(aliases, slot, slotCount, null, token);

    /// <inheritdoc />
    public Task<IReadOnlyList<ActorReminder>> LoadRemindersDueByAsync(IReadOnlyList<string> aliases, int slot,
        int slotCount, DateTimeOffset dueBy, CancellationToken token) =>
        loadSlotRemindersAsync(aliases, slot, slotCount, dueBy, token);

    private async Task<IReadOnlyList<ActorReminder>> loadSlotRemindersAsync(IReadOnlyList<string> aliases, int slot,
        int slotCount, DateTimeOffset? dueBy, CancellationToken token)
    {
        if (aliases.Count == 0) return [];

        var aliasParameters = aliases.Select((_, i) => $"@a{i}").Join(", ");

        // GH-7121. Bound from the reading node's clock, never the database's
        var due = dueBy == null ? string.Empty : $" and {_dialect.DueAtOrBefore(DatabaseConstants.ReminderNextDue, "@dueBy")}";
        await using var connCmd = await openAsync(token).ConfigureAwait(false);
        await using var cmd = command(connCmd,
                $"select {ReminderFields} from {_reminders} where {_dialect.Modulo(DatabaseConstants.PlacementHash, "@count")} = @slot " +
                $"and {DatabaseConstants.ActorAlias} in ({aliasParameters}){due}")
            .With("count", (long)slotCount)
            .With("slot", (long)slot);

        for (var i = 0; i < aliases.Count; i++)
        {
            cmd.With($"a{i}", aliases[i]);
        }

        if (dueBy is { } time) cmd.With("dueBy", time.ToUniversalTime());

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
    ///     else writes the same reminder in between, and no statement here is expected to fail. A change with
    ///     <see cref="ActorReminderChange.IfStillDueAt" /> is the exception: two nodes can own the actor's slot for a short
    ///     time, so its statement matches the stored occurrence as well. The second node waits for the first one's row
    ///     lock, matches nothing and fails
    /// </summary>
    internal async Task ApplyReminderChangesAsync(DbConnection conn, DbTransaction tx,
        IReadOnlyList<ActorReminderChange> changes, CancellationToken token)
    {
        foreach (var change in changes)
        {
            if (change.Upsert is not { } reminder)
            {
                await using var delete = command(conn, $"delete from {_reminders} where {DatabaseConstants.ActorUri} = @uri and {DatabaseConstants.ReminderName} = @name" + stillDue(change), tx);
                delete.With("uri", change.ActorUri).With("name", change.Name);
                bindStillDue(delete, change);
                var deleted = await delete.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                if (deleted == 0 && change.IfStillDueAt.HasValue) throw new StaleActorReminderException(change);
                continue;
            }

            await using var update = command(conn, $"update {_reminders} set {DatabaseConstants.ActorAlias} = @alias, {DatabaseConstants.TenantId} = @tenant, " +
                $"{DatabaseConstants.PlacementHash} = @hash, {DatabaseConstants.ReminderMessageType} = @type, " +
                $"{DatabaseConstants.ReminderBody} = @body, {DatabaseConstants.ReminderNextDue} = @due, " +
                $"{DatabaseConstants.ReminderInterval} = @interval, {DatabaseConstants.ReminderCron} = @cron, {DatabaseConstants.ReminderPolicy} = @policy " +
                $"where {DatabaseConstants.ActorUri} = @uri and {DatabaseConstants.ReminderName} = @name" + stillDue(change), tx);
            bindReminder(update, reminder);
            bindStillDue(update, change);

            if (await update.ExecuteNonQueryAsync(token).ConfigureAwait(false) > 0) continue;
            if (change.IfStillDueAt.HasValue) throw new StaleActorReminderException(change);

            await using var insert = command(conn, $"insert into {_reminders} ({ReminderFields}) values (@uri, @name, @alias, @tenant, @hash, @type, @body, @due, @interval, @cron, @policy)", tx);
            bindReminder(insert, reminder);
            await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }

    // A range rather than an equality: the column may keep fewer decimals of a second than the value in memory
    private static string stillDue(ActorReminderChange change) => change.IfStillDueAt == null
        ? string.Empty
        : $" and {DatabaseConstants.ReminderNextDue} >= @dueFrom and {DatabaseConstants.ReminderNextDue} <= @dueTo";

    private void bindStillDue(DbCommand cmd, ActorReminderChange change)
    {
        if (change.IfStillDueAt is not { } due) return;

        cmd.With("dueFrom", due - _dialect.ReminderDueTolerance).With("dueTo", due + _dialect.ReminderDueTolerance);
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
            // GH-7121. As an instant: Npgsql refuses a DateTimeOffset with any other offset, and SQLite keeps the text it is
            // given, which it can then only compare with times written with the same offset
            .With("due", reminder.NextDue.ToUniversalTime())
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
