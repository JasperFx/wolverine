using System.Data.Common;
using JasperFx.Core;
using Weasel.Core;
using Wolverine.Actors;

namespace Wolverine.RDBMS.Actors;

/// <summary>
///     GH-6256. The <c>wolverine_actors</c> registry over plain parameterized SQL that PostgreSQL, SQL Server, MySQL, Oracle (GH-6954, through its <see cref="ActorSqlDialect" />) and
///     SQLite (GH-6359) accept, like the recurring message store: no provider-specific upsert, and the provider's duplicate-key
///     classifier settles the one real race, two nodes inserting the same row.
/// </summary>
internal sealed partial class RdbmsActorStore : IActorStore, IActorLayoutStore
{
    private readonly DbDataSource _dataSource;
    private readonly string _table;
    private readonly string _reminders;
    private readonly string? _layouts;
    private readonly Func<Exception, bool> _isUniqueConstraintViolation;
    private readonly ActorSqlDialect _dialect;

    private const string Fields =
        $"{DatabaseConstants.ActorUri}, {DatabaseConstants.ActorAlias}, {DatabaseConstants.ActorId}, " +
        $"{DatabaseConstants.TenantId}, {DatabaseConstants.ActorStatus}, {DatabaseConstants.PlacementHash}, " +
        $"{DatabaseConstants.Declared}, {DatabaseConstants.Created}, {DatabaseConstants.LastActivity}, " +
        $"{DatabaseConstants.KeepUntil}, {DatabaseConstants.PausedReason}, {DatabaseConstants.IsParked}";

    public RdbmsActorStore(DbDataSource dataSource, string actorsTable, string remindersTable,
        Func<Exception, bool> isUniqueConstraintViolation, bool pageWithLimit = false, string? layoutsTable = null)
        : this(dataSource, actorsTable, remindersTable, isUniqueConstraintViolation,
            pageWithLimit ? new ActorSqlDialect { PageWithLimit = true } : ActorSqlDialect.Default, layoutsTable)
    {
    }

    /// <summary>
    ///     GH-6954. A store over a database that reads some SQL differently, such as Oracle
    /// </summary>
    public RdbmsActorStore(DbDataSource dataSource, string actorsTable, string remindersTable,
        Func<Exception, bool> isUniqueConstraintViolation, ActorSqlDialect dialect, string? layoutsTable = null)
    {
        _dataSource = dataSource;
        _table = actorsTable;
        _reminders = remindersTable;
        _layouts = layoutsTable;
        _isUniqueConstraintViolation = isUniqueConstraintViolation;
        _dialect = dialect;
    }

    private async Task<DbConnection> openAsync(CancellationToken token) =>
        await _dataSource.OpenConnectionAsync(token).ConfigureAwait(false);

    /// <summary>
    ///     A command in this store's dialect, written with <c>@</c> bind variables. Every command goes through an
    ///     explicitly opened connection, so that the dialect can prepare the provider's own command type
    /// </summary>
    private DbCommand command(DbConnection conn, string sql, DbTransaction? tx = null)
    {
        var cmd = conn.CreateCommand();
        _dialect.PrepareCommand?.Invoke(cmd);
        cmd.CommandText = _dialect.Sql(sql);
        cmd.Transaction = tx;
        return cmd;
    }

    public bool Enabled => true;

    public async Task<bool> RegisterAsync(ActorRecord record, CancellationToken token)
    {
        if (await markActiveAsync(record, token).ConfigureAwait(false)) return false;

        try
        {
            await insertAsync(record with { Status = ActorStatus.Active }, token).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (_isUniqueConstraintViolation(e))
        {
            // Another node, or a declaration, inserted it in between
            await markActiveAsync(record, token).ConfigureAwait(false);
            return false;
        }
    }

    private async Task<bool> markActiveAsync(ActorRecord record, CancellationToken token)
    {
        // A completed declared actor is never brought back by a straggling message, and GH-6339: a message that was
        // already running when the actor was paused does not resume it
        await using var connCmd = await openAsync(token).ConfigureAwait(false);
        await using var cmd = command(connCmd,
                $"update {_table} set {DatabaseConstants.ActorStatus} = @status, {DatabaseConstants.LastActivity} = @at " +
                $"where {DatabaseConstants.ActorUri} = @uri and {DatabaseConstants.ActorStatus} <> @completed " +
                $"and {DatabaseConstants.ActorStatus} <> @paused")
            .With("status", ActorStatus.Active.ToString())
            .With("at", record.LastActivity)
            .With("uri", record.Uri)
            .With("completed", ActorStatus.Completed.ToString())
            .With("paused", ActorStatus.Paused.ToString());

        if (await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false) > 0) return true;

        // Completed rows count as present: do not insert a second one
        return await FindAsync(record.Uri, token).ConfigureAwait(false) != null;
    }

    private async Task insertAsync(ActorRecord record, CancellationToken token)
    {
        await using var connCmd = await openAsync(token).ConfigureAwait(false);
        await using var cmd = command(connCmd,
                $"insert into {_table} ({Fields}) values (@uri, @alias, @id, @tenant, @status, @hash, @declared, @created, @activity, @keep, @paused, @parked)")
            .With("uri", record.Uri)
            .With("alias", record.Alias)
            .With("id", record.Id)
            .With("tenant", (object?)record.TenantId ?? DBNull.Value)
            .With("status", record.Status.ToString())
            .With("hash", record.PlacementHash)
            .With("declared", _dialect.Boolean(record.Declared))
            .With("created", record.Created)
            .With("activity", record.LastActivity)
            .With("keep", (object?)record.KeepUntil ?? DBNull.Value)
            .With("paused", (object?)record.PausedReason ?? DBNull.Value)
            .With("parked", record.IsParked ? _dialect.Boolean(true) : DBNull.Value);

        await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    public async Task<bool> DeclareAsync(ActorRecord record, CancellationToken token)
    {
        try
        {
            await insertAsync(record with { Declared = true }, token).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (_isUniqueConstraintViolation(e))
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<ActorRecord>> LoadSlotAsync(IReadOnlyList<string> aliases, int slot,
        int slotCount, ActorStatus status, CancellationToken token)
    {
        if (aliases.Count == 0) return [];

        var aliasParameters = aliases.Select((_, i) => $"@a{i}").Join(", ");
        await using var connCmd = await openAsync(token).ConfigureAwait(false);
        await using var cmd = command(connCmd,
                $"select {Fields} from {_table} where {DatabaseConstants.ActorStatus} = @status " +
                $"and {_dialect.Modulo(DatabaseConstants.PlacementHash, "@count")} = @slot and {DatabaseConstants.ActorAlias} in ({aliasParameters}) " +
                $"order by {DatabaseConstants.ActorUri}")
            .With("status", status.ToString())
            .With("count", (long)slotCount)
            .With("slot", (long)slot);

        for (var i = 0; i < aliases.Count; i++)
        {
            cmd.With($"a{i}", aliases[i]);
        }

        return await readAllAsync(cmd, token).ConfigureAwait(false);
    }

    // GH-6944. Ordered and limited in the database, so a slot of a million rows reads only the ones it keeps
    public async Task<IReadOnlyList<ActorRecord>> LoadMostRecentInSlotAsync(IReadOnlyList<string> aliases, int slot,
        int slotCount, ActorStatus status, int limit, CancellationToken token)
    {
        if (aliases.Count == 0 || limit <= 0) return [];

        var aliasParameters = aliases.Select((_, i) => $"@a{i}").Join(", ");
        await using var connCmd = await openAsync(token).ConfigureAwait(false);
        await using var cmd = command(connCmd,
                $"select {Fields} from {_table} where {DatabaseConstants.ActorStatus} = @status " +
                $"and {_dialect.Modulo(DatabaseConstants.PlacementHash, "@count")} = @slot and {DatabaseConstants.ActorAlias} in ({aliasParameters}) " +
                $"order by {DatabaseConstants.LastActivity} desc, {DatabaseConstants.ActorUri} " +
                (_dialect.PageWithLimit ? "limit @take" : "offset 0 rows fetch next @take rows only"))
            .With("status", status.ToString())
            .With("count", (long)slotCount)
            .With("slot", (long)slot)
            .With("take", (long)limit);

        for (var i = 0; i < aliases.Count; i++)
        {
            cmd.With($"a{i}", aliases[i]);
        }

        return await readAllAsync(cmd, token).ConfigureAwait(false);
    }

    public async Task SetStatusAsync(string uri, ActorStatus status, DateTimeOffset at, CancellationToken token)
    {
        // GH-6339. Only ResumeAsync() takes an actor out of Paused
        await using var connCmd = await openAsync(token).ConfigureAwait(false);
        await using var cmd = command(connCmd,
                $"update {_table} set {DatabaseConstants.ActorStatus} = @status, {DatabaseConstants.LastActivity} = @at " +
                $"where {DatabaseConstants.ActorUri} = @uri and {DatabaseConstants.ActorStatus} <> @completed " +
                $"and {DatabaseConstants.ActorStatus} <> @paused")
            .With("status", status.ToString())
            .With("at", at)
            .With("uri", uri)
            .With("completed", ActorStatus.Completed.ToString())
            .With("paused", ActorStatus.Paused.ToString());

        await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    public Task<bool> PauseAsync(string uri, string reason, DateTimeOffset at, CancellationToken token) =>
        pauseAsync(uri, reason, false, at, token);

    // GH-6943
    public Task<bool> ParkAsync(string uri, string reason, DateTimeOffset at, CancellationToken token) =>
        pauseAsync(uri, reason, true, at, token);

    private async Task<bool> pauseAsync(string uri, string reason, bool parked, DateTimeOffset at,
        CancellationToken token)
    {
        await using var connCmd = await openAsync(token).ConfigureAwait(false);
        await using var cmd = command(connCmd,
                $"update {_table} set {DatabaseConstants.ActorStatus} = @status, {DatabaseConstants.PausedReason} = @reason, " +
                $"{DatabaseConstants.IsParked} = @parked, " +
                $"{DatabaseConstants.LastActivity} = @at where {DatabaseConstants.ActorUri} = @uri " +
                $"and {DatabaseConstants.ActorStatus} <> @completed")
            .With("status", ActorStatus.Paused.ToString())
            .With("reason", reason)
            .With("parked", parked ? _dialect.Boolean(true) : DBNull.Value)
            .With("at", at)
            .With("uri", uri)
            .With("completed", ActorStatus.Completed.ToString());

        return await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false) > 0;
    }

    public async Task<bool> ResumeAsync(string uri, DateTimeOffset at, CancellationToken token)
    {
        await using var connCmd = await openAsync(token).ConfigureAwait(false);
        await using var cmd = command(connCmd,
                $"update {_table} set {DatabaseConstants.ActorStatus} = @status, {DatabaseConstants.PausedReason} = null, " +
                $"{DatabaseConstants.IsParked} = null, " +
                $"{DatabaseConstants.LastActivity} = @at where {DatabaseConstants.ActorUri} = @uri " +
                $"and {DatabaseConstants.ActorStatus} = @paused")
            .With("status", ActorStatus.Active.ToString())
            .With("at", at)
            .With("uri", uri)
            .With("paused", ActorStatus.Paused.ToString());

        return await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false) > 0;
    }

    public async Task CompleteAsync(string uri, DateTimeOffset at, DateTimeOffset? keepUntil, CancellationToken token)
    {
        await using var conn = await openAsync(token).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(token).ConfigureAwait(false);

        // A declared actor keeps its row, so it is never declared, and started, again. Any other completed actor keeps
        // its row only while retention says so (GH-5632)
        await using (var update = command(conn, "", tx))
        {
            update.CommandText = _dialect.Sql(
                $"update {_table} set {DatabaseConstants.ActorStatus} = @status, {DatabaseConstants.LastActivity} = @at, " +
                $"{DatabaseConstants.KeepUntil} = @keep, {DatabaseConstants.PausedReason} = null, {DatabaseConstants.IsParked} = null where {DatabaseConstants.ActorUri} = @uri" +
                (keepUntil.HasValue ? "" : $" and {DatabaseConstants.Declared} = @declared"));
            update.With("status", ActorStatus.Completed.ToString())
                .With("at", at)
                .With("keep", keepUntil.HasValue ? keepUntil.Value : DBNull.Value)
                .With("uri", uri);
            if (!keepUntil.HasValue) update.With("declared", _dialect.Boolean(true));
            await update.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        if (!keepUntil.HasValue)
        {
            await using var delete = command(conn,
                $"delete from {_table} where {DatabaseConstants.ActorUri} = @uri and {DatabaseConstants.Declared} = @declared",
                tx);
            delete.With("uri", uri).With("declared", _dialect.Boolean(false));
            await delete.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        await completeRemindersAsync(conn, tx, uri, token).ConfigureAwait(false);

        await tx.CommitAsync(token).ConfigureAwait(false);
    }

    public async Task<ActorRecord?> FindAsync(string uri, CancellationToken token)
    {
        await using var connCmd = await openAsync(token).ConfigureAwait(false);
        await using var cmd = command(connCmd, $"select {Fields} from {_table} where {DatabaseConstants.ActorUri} = @uri")
            .With("uri", uri);

        var all = await readAllAsync(cmd, token).ConfigureAwait(false);
        return all.FirstOrDefault();
    }

    public async Task<ActorPage> QueryAsync(ActorQuery query, CancellationToken token)
    {
        var pageNumber = Math.Max(1, query.PageNumber);
        var pageSize = Math.Clamp(query.PageSize, 1, 1000);

        var where = new List<string>();
        if (query.Alias.IsNotEmpty()) where.Add($"{DatabaseConstants.ActorAlias} = @alias");
        if (query.TenantId.IsNotEmpty()) where.Add($"{DatabaseConstants.TenantId} = @tenant");
        if (query.Status.HasValue) where.Add($"{DatabaseConstants.ActorStatus} = @status");

        // GH-6427. A literal prefix: LIKE with its wildcards escaped, which PostgreSQL, SQL Server and SQLite all read
        // the same way
        if (query.IdPrefix.IsNotEmpty()) where.Add($"{DatabaseConstants.ActorId} like @prefix escape '{LikeEscape}'");
        var filter = where.Count == 0 ? "" : " where " + where.Join(" and ");

        DbCommand bind(DbCommand cmd)
        {
            if (query.Alias.IsNotEmpty()) cmd.With("alias", query.Alias!);
            if (query.TenantId.IsNotEmpty()) cmd.With("tenant", query.TenantId!);
            if (query.Status.HasValue) cmd.With("status", query.Status.Value.ToString());
            if (query.IdPrefix.IsNotEmpty()) cmd.With("prefix", EscapeLike(query.IdPrefix!, _dialect.EscapeBrackets) + "%");
            return cmd;
        }

        // GH-6427. The identity breaks ties, so a page boundary never splits rows with the same last activity
        // differently from one read to the next
        var orderBy = query.OrderBy switch
        {
            ActorQueryOrder.LastActivityAscending =>
                $"{DatabaseConstants.LastActivity}, {DatabaseConstants.ActorUri}",
            ActorQueryOrder.LastActivityDescending =>
                $"{DatabaseConstants.LastActivity} desc, {DatabaseConstants.ActorUri}",
            _ => DatabaseConstants.ActorUri
        };

        await using var connCount = await openAsync(token).ConfigureAwait(false);

        await using var count = bind(command(connCount, $"select count(*) from {_table}{filter}"));
        var total = Convert.ToInt64(await count.ExecuteScalarAsync(token).ConfigureAwait(false));

        await using var connPage = await openAsync(token).ConfigureAwait(false);

        await using var page = bind(command(connPage,
                $"select {Fields} from {_table}{filter} order by {orderBy} " +
                (_dialect.PageWithLimit ? "limit @take offset @skip" : "offset @skip rows fetch next @take rows only")))
            .With("skip", (long)(pageNumber - 1) * pageSize)
            .With("take", (long)pageSize);

        var actors = await readAllAsync(page, token).ConfigureAwait(false);
        return new ActorPage(actors, total, pageNumber, pageSize);
    }

    private const char LikeEscape = '!';

    /// <summary>
    ///     GH-6427. Text matched literally by LIKE: the escape character itself, both wildcards, and SQL Server's
    ///     character classes
    /// </summary>
    internal static string EscapeLike(string text, bool escapeBrackets = true)
    {
        var builder = new System.Text.StringBuilder(text.Length + 4);
        foreach (var c in text)
        {
            if (c is LikeEscape or '%' or '_' || (escapeBrackets && c == '[')) builder.Append(LikeEscape);
            builder.Append(c);
        }

        return builder.ToString();
    }

    public async Task<IReadOnlyList<ActorCount>> CountAsync(string? tenantId, CancellationToken token)
    {
        var filter = tenantId.IsNotEmpty() ? $" where {DatabaseConstants.TenantId} = @tenant" : "";
        await using var connCmd = await openAsync(token).ConfigureAwait(false);
        await using var cmd = command(connCmd,
            $"select {DatabaseConstants.ActorAlias}, {DatabaseConstants.ActorStatus}, count(*) from {_table}{filter} " +
            $"group by {DatabaseConstants.ActorAlias}, {DatabaseConstants.ActorStatus} " +
            $"order by {DatabaseConstants.ActorAlias}, {DatabaseConstants.ActorStatus}");
        if (tenantId.IsNotEmpty()) cmd.With("tenant", tenantId!);

        var list = new List<ActorCount>();
        await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            list.Add(new ActorCount(reader.GetString(0), Enum.Parse<ActorStatus>(reader.GetString(1)),
                Convert.ToInt64(reader.GetValue(2))));
        }

        return list;
    }

    public async Task<IReadOnlyList<ActorSlotCount>> CountBySlotAsync(IReadOnlyList<string> aliases, int slotCount,
        string? tenantId, CancellationToken token)
    {
        if (aliases.Count == 0 || slotCount <= 0) return [];

        // The slot is computed once in a derived table, so the grouping is by a plain column on every provider
        var aliasParameters = aliases.Select((_, i) => $"@a{i}").Join(", ");
        var tenantFilter = tenantId.IsNotEmpty() ? $" and {DatabaseConstants.TenantId} = @tenant" : "";
        await using var connCmd = await openAsync(token).ConfigureAwait(false);
        await using var cmd = command(connCmd,
                $"select placed.alias, placed.slot, placed.status, count(*) from (" +
                $"select {DatabaseConstants.ActorAlias} as alias, {_dialect.Modulo(DatabaseConstants.PlacementHash, "@count")} as slot, " +
                $"{DatabaseConstants.ActorStatus} as status from {_table} " +
                $"where {DatabaseConstants.ActorAlias} in ({aliasParameters}){tenantFilter}) placed " +
                "group by placed.alias, placed.slot, placed.status order by placed.alias, placed.slot, placed.status")
            .With("count", (long)slotCount);

        for (var i = 0; i < aliases.Count; i++)
        {
            cmd.With($"a{i}", aliases[i]);
        }

        if (tenantId.IsNotEmpty()) cmd.With("tenant", tenantId!);

        var list = new List<ActorSlotCount>();
        await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            list.Add(new ActorSlotCount(reader.GetString(0), Convert.ToInt32(reader.GetValue(1)),
                Enum.Parse<ActorStatus>(reader.GetString(2)), Convert.ToInt64(reader.GetValue(3))));
        }

        return list;
    }

    public async Task DeleteAsync(string uri, CancellationToken token)
    {
        await using var conn = await openAsync(token).ConfigureAwait(false);
        await using var cmd = command(conn, $"delete from {_table} where {DatabaseConstants.ActorUri} = @uri");
        cmd.With("uri", uri);
        await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    public async Task<int> DeleteTenantAsync(string tenantId, CancellationToken token)
    {
        await using var conn = await openAsync(token).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(token).ConfigureAwait(false);

        await deleteTenantRemindersAsync(conn, tx, tenantId, token).ConfigureAwait(false);

        int deleted;
        await using (var actors = command(conn, $"delete from {_table} where {DatabaseConstants.TenantId} = @tenant", tx))
        {
            actors.With("tenant", tenantId);
            deleted = await actors.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        await tx.CommitAsync(token).ConfigureAwait(false);
        return deleted;
    }

    public async Task<int> PurgeCompletedAsync(IReadOnlyList<string> aliases, int slot, int slotCount,
        DateTimeOffset now, CancellationToken token)
    {
        if (aliases.Count == 0) return 0;

        var aliasParameters = aliases.Select((_, i) => $"@a{i}").Join(", ");
        await using var connCmd = await openAsync(token).ConfigureAwait(false);
        await using var cmd = command(connCmd,
                $"delete from {_table} where {DatabaseConstants.ActorStatus} = @status and {DatabaseConstants.Declared} = @declared " +
                $"and {DatabaseConstants.KeepUntil} is not null and {DatabaseConstants.KeepUntil} <= @now " +
                $"and {_dialect.Modulo(DatabaseConstants.PlacementHash, "@count")} = @slot and {DatabaseConstants.ActorAlias} in ({aliasParameters})")
            .With("status", ActorStatus.Completed.ToString())
            .With("declared", _dialect.Boolean(false))
            .With("now", now)
            .With("count", (long)slotCount)
            .With("slot", (long)slot);

        for (var i = 0; i < aliases.Count; i++)
        {
            cmd.With($"a{i}", aliases[i]);
        }

        return await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ActorRecord>> readAllAsync(DbCommand cmd, CancellationToken token)
    {
        var list = new List<ActorRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            list.Add(new ActorRecord
            {
                Uri = reader.GetString(0),
                Alias = reader.GetString(1),
                Id = reader.GetString(2),
                TenantId = await reader.IsDBNullAsync(3, token).ConfigureAwait(false) ? null : reader.GetString(3),
                Status = Enum.Parse<ActorStatus>(reader.GetString(4)),
                PlacementHash = Convert.ToInt64(reader.GetValue(5)),
                Declared = Convert.ToBoolean(reader.GetValue(6)),
                Created = await reader.GetFieldValueAsync<DateTimeOffset>(7, token).ConfigureAwait(false),
                LastActivity = await reader.GetFieldValueAsync<DateTimeOffset>(8, token).ConfigureAwait(false),
                KeepUntil = await reader.IsDBNullAsync(9, token).ConfigureAwait(false)
                    ? null
                    : await reader.GetFieldValueAsync<DateTimeOffset>(9, token).ConfigureAwait(false),
                PausedReason = await reader.IsDBNullAsync(10, token).ConfigureAwait(false) ? null : reader.GetString(10),
                IsParked = !await reader.IsDBNullAsync(11, token).ConfigureAwait(false) && Convert.ToBoolean(reader.GetValue(11))
            });
        }

        return list;
    }
}
