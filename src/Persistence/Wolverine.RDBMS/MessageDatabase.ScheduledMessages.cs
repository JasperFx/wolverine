using DbConnection = System.Data.Common.DbConnection;
using JasperFx.Core;
using Weasel.Core;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;

namespace Wolverine.RDBMS;

public abstract partial class MessageDatabase<T>
{
    public IScheduledMessages ScheduledMessages => this;

    public async Task<ScheduledMessageResults> QueryAsync(ScheduledMessageQuery query, CancellationToken token)
    {
        if (ScheduledMessageSagaFilter.AppliesTo(query))
        {
            return await ScheduledMessageSagaFilter.QueryAsync(this, query, token);
        }

        var builder = ToCommandBuilder();

        var topSelect = toTopClause(query);

        // Columns: 0=id, 1=message_type, 2=execution_time, 3=received_at, 4=attempts, 5=total_rows, 6=body, 7=group_id
        // The body is read only for its tenant and saga ids, which the incoming table has no columns for.
        builder.Append(
            $"select{topSelect} {DatabaseConstants.Id}, {DatabaseConstants.MessageType}, {DatabaseConstants.ExecutionTime}, {DatabaseConstants.ReceivedAt}, {DatabaseConstants.Attempts}, count(*) OVER() as total_rows, {DatabaseConstants.Body}, {DatabaseConstants.GroupId} from {QuotedTableNameFor(DatabaseConstants.IncomingTable)} where {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}'");

        writeScheduledMessageWhereClause(query, builder);

        // GH-6222. The id breaks ties, so messages due at the same time keep their order from one page to the next
        builder.Append($" order by {DatabaseConstants.ExecutionTime}, {DatabaseConstants.Id}");

        if (query.PageNumber <= 0) query.PageNumber = 1;

        if (query.PageSize > 0)
        {
            var offset = query.PageNumber <= 1 ? 0 : (query.PageNumber - 1) * query.PageSize;
            writePagingAfter(builder, offset, query.PageSize);
        }

        await using var conn = CreateConnection();
        await conn.OpenAsync(token);

        await using var cmd = builder.Compile();
        cmd.Connection = conn;

        await using var reader = await cmd.ExecuteReaderAsync(token);

        var results = new ScheduledMessageResults { PageNumber = query.PageNumber, DatabaseUri = Uri };

        while (await reader.ReadAsync(token))
        {
            var summary = new ScheduledMessageSummary
            {
                Id = await reader.GetFieldValueAsync<Guid>(0, token),
                MessageType = await reader.GetFieldValueAsync<string>(1, token),
                Attempts = await reader.GetFieldValueAsync<int>(4, token)
            };

            if (!await reader.IsDBNullAsync(2, token))
            {
                summary.ScheduledTime = await reader.GetFieldValueAsync<DateTimeOffset>(2, token);
            }

            if (!await reader.IsDBNullAsync(3, token))
            {
                summary.Destination = await reader.GetFieldValueAsync<string>(3, token);
            }

            if (!await reader.IsDBNullAsync(6, token))
            {
                summary.ReadEnvelopeIdentity(await reader.GetFieldValueAsync<byte[]>(6, token));
            }

            if (!await reader.IsDBNullAsync(7, token))
            {
                summary.GroupId = await reader.GetFieldValueAsync<string>(7, token);
            }

            results.Messages.Add(summary);

            if (results.TotalCount == 0)
            {
                results.TotalCount = await reader.GetFieldValueAsync<int>(5, token);
            }
        }

        await reader.CloseAsync();
        await conn.CloseAsync();

        return results;
    }

    public async Task CancelAsync(ScheduledMessageQuery query, CancellationToken token)
    {
        if (ScheduledMessageSagaFilter.MatchesWrappedMessageTypeOnly(query))
        {
        // GH-6191: by the stored message type in one statement, then the scheduled sends of that type held as
        // wrappers, by id
            await CancelAsync(ScheduledMessageSagaFilter.ByStoredMessageType(query), token);
            if (await ScheduledMessageSagaFilter.ResolveWrappedAsync(this, query, token) is { } wrapped)
            {
                await CancelAsync(wrapped, token);
            }

            return;
        }

        if (ScheduledMessageSagaFilter.AppliesTo(query))
        {
            var bySagaIds = await ScheduledMessageSagaFilter.ResolveCancellationAsync(this, query, token);
            if (bySagaIds == null) return;
            query = bySagaIds;
        }

        var builder = ToCommandBuilder();

        builder.Append(
            $"delete from {QuotedTableNameFor(DatabaseConstants.IncomingTable)} where {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}'");

        writeScheduledMessageWhereClause(query, builder);

        await using var cmd = builder.Compile();

        await using var conn = await DataSource.OpenConnectionAsync(token);
        try
        {
            cmd.Connection = conn;
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    public async Task RescheduleAsync(Guid envelopeId, DateTimeOffset newExecutionTime, CancellationToken token)
    {
        var builder = ToCommandBuilder();

        builder.Append(
            $"update {QuotedTableNameFor(DatabaseConstants.IncomingTable)} set {DatabaseConstants.ExecutionTime} = ");
        builder.AppendParameter(newExecutionTime.ToUniversalTime());
        builder.Append($" where {DatabaseConstants.Id} = ");
        builder.AppendParameter(envelopeId);
        builder.Append($" and {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}'");

        await using var cmd = builder.Compile();

        await using var conn = await DataSource.OpenConnectionAsync(token);
        try
        {
            cmd.Connection = conn;
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    public async Task RescheduleAsync(ScheduledMessageQuery query, DateTimeOffset newExecutionTime,
        CancellationToken token)
    {
        ScheduledMessageSagaFilter.AssertHasCriteria(query);

        if (ScheduledMessageSagaFilter.MatchesWrappedMessageTypeOnly(query))
        {
        // GH-6191: by the stored message type in one statement, then the scheduled sends of that type held as
        // wrappers, by id
            await RescheduleAsync(ScheduledMessageSagaFilter.ByStoredMessageType(query), newExecutionTime, token);
            if (await ScheduledMessageSagaFilter.ResolveWrappedAsync(this, query, token) is { } wrapped)
            {
                await RescheduleAsync(wrapped, newExecutionTime, token);
            }

            return;
        }

        if (ScheduledMessageSagaFilter.AppliesTo(query))
        {
            var byIds = await ScheduledMessageSagaFilter.ResolveCancellationAsync(this, query, token);
            if (byIds == null) return;
            query = byIds;
        }

        // GH-5167. One statement for every match. Only rows still Scheduled move: a message the scheduler has
        // already promoted for execution is no longer Scheduled and may still run
        var builder = ToCommandBuilder();

        builder.Append(
            $"update {QuotedTableNameFor(DatabaseConstants.IncomingTable)} set {DatabaseConstants.ExecutionTime} = ");
        builder.AppendParameter(newExecutionTime.ToUniversalTime());
        builder.Append($" where {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}'");

        writeScheduledMessageWhereClause(query, builder);

        await using var cmd = builder.Compile();

        await using var conn = await DataSource.OpenConnectionAsync(token);
        try
        {
            cmd.Connection = conn;
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    /// <summary>
    /// GH-6187. One delete of the matching rows still waiting for their time, and a count of the matching rows that
    /// are already due. A due row stays: the scheduler may have read it already and will run it either way
    /// </summary>
    public async Task<ScheduledMessageChangeResult> TryCancelAsync(ScheduledMessageQuery query, DateTimeOffset now,
        CancellationToken token)
    {
        ScheduledMessageSagaFilter.AssertHasCriteria(query);

        if (ScheduledMessageSagaFilter.MatchesWrappedMessageTypeOnly(query))
        {
        // GH-6191: by the stored message type in one statement, then the scheduled sends of that type held as
        // wrappers, by id
            var result = await TryCancelAsync(ScheduledMessageSagaFilter.ByStoredMessageType(query), now, token);
            if (await ScheduledMessageSagaFilter.ResolveWrappedAsync(this, query, token) is { } wrapped)
            {
                result += await TryCancelAsync(wrapped, now, token);
            }

            return result;
        }

        if (ScheduledMessageSagaFilter.AppliesTo(query))
        {
            var byIds = await ScheduledMessageSagaFilter.ResolveCancellationAsync(this, query, token);
            if (byIds == null) return ScheduledMessageChangeResult.None;
            query = byIds;
        }

        var builder = ToCommandBuilder();
        builder.Append(
            $"delete from {QuotedTableNameFor(DatabaseConstants.IncomingTable)} where {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}'");
        writeStillWaiting(builder, now);
        writeScheduledMessageWhereClause(query, builder);

        await using var conn = await DataSource.OpenConnectionAsync(token);
        try
        {
            var tooLate = await countDueAsync(conn, query, now, token);

            await using var cmd = builder.Compile();
            cmd.Connection = conn;
            var cancelled = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);

            return new ScheduledMessageChangeResult { Cancelled = cancelled, TooLate = tooLate };
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    /// <summary>
    /// GH-6187. One update of the matching rows still waiting for their time, and a count of the matching rows that
    /// are already due
    /// </summary>
    public async Task<ScheduledMessageChangeResult> TryRescheduleAsync(ScheduledMessageQuery query,
        DateTimeOffset newExecutionTime, DateTimeOffset now, CancellationToken token)
    {
        ScheduledMessageSagaFilter.AssertHasCriteria(query);

        if (ScheduledMessageSagaFilter.MatchesWrappedMessageTypeOnly(query))
        {
        // GH-6191: by the stored message type in one statement, then the scheduled sends of that type held as
        // wrappers, by id
            var result = await TryRescheduleAsync(ScheduledMessageSagaFilter.ByStoredMessageType(query),
                newExecutionTime, now, token);
            if (await ScheduledMessageSagaFilter.ResolveWrappedAsync(this, query, token) is { } wrapped)
            {
                result += await TryRescheduleAsync(wrapped, newExecutionTime, now, token);
            }

            return result;
        }

        if (ScheduledMessageSagaFilter.AppliesTo(query))
        {
            var byIds = await ScheduledMessageSagaFilter.ResolveCancellationAsync(this, query, token);
            if (byIds == null) return ScheduledMessageChangeResult.None;
            query = byIds;
        }

        var builder = ToCommandBuilder();
        builder.Append(
            $"update {QuotedTableNameFor(DatabaseConstants.IncomingTable)} set {DatabaseConstants.ExecutionTime} = ");
        builder.AppendParameter(newExecutionTime.ToUniversalTime());
        builder.Append($" where {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}'");
        writeStillWaiting(builder, now);
        writeScheduledMessageWhereClause(query, builder);

        await using var conn = await DataSource.OpenConnectionAsync(token);
        try
        {
            var tooLate = await countDueAsync(conn, query, now, token);

            await using var cmd = builder.Compile();
            cmd.Connection = conn;
            var rescheduled = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);

            return new ScheduledMessageChangeResult { Rescheduled = rescheduled, TooLate = tooLate };
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    private async Task<int> countDueAsync(DbConnection conn, ScheduledMessageQuery query, DateTimeOffset now,
        CancellationToken token)
    {
        var builder = ToCommandBuilder();
        builder.Append(
            $"select count(*) from {QuotedTableNameFor(DatabaseConstants.IncomingTable)} where {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}'");
        writeAlreadyDue(builder, now);
        writeScheduledMessageWhereClause(query, builder);

        await using var cmd = builder.Compile();
        cmd.Connection = conn;
        var count = await cmd.ExecuteScalarAsync(token).ConfigureAwait(false);

        return count is null or DBNull ? 0 : Convert.ToInt32(count);
    }

    /// <summary>
    /// GH-6187. Only rows whose execution time is still ahead of <paramref name="now"/>, or that have none
    /// </summary>
    protected virtual void writeStillWaiting(DbCommandBuilder builder, DateTimeOffset now)
    {
        builder.Append(
            $" and ({DatabaseConstants.ExecutionTime} is null or {DatabaseConstants.ExecutionTime} > ");
        builder.AppendParameter(now.ToUniversalTime());
        builder.Append(")");
    }

    /// <summary>
    /// GH-6187. Only rows whose execution time has come by <paramref name="now"/>
    /// </summary>
    protected virtual void writeAlreadyDue(DbCommandBuilder builder, DateTimeOffset now)
    {
        builder.Append($" and {DatabaseConstants.ExecutionTime} <= ");
        builder.AppendParameter(now.ToUniversalTime());
    }

    public async Task<IReadOnlyList<ScheduledMessageCount>> SummarizeAsync(string serviceName, CancellationToken token)
    {
        var builder = ToCommandBuilder();
        builder.Append(
            $"select {DatabaseConstants.MessageType}, count(*) as total from {QuotedTableNameFor(DatabaseConstants.IncomingTable)} where {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}' group by {DatabaseConstants.MessageType}");

        await using var cmd = builder.Compile();

        var results = new List<ScheduledMessageCount>();

        await using var conn = await DataSource.OpenConnectionAsync(token);
        try
        {
            cmd.Connection = conn;
            await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);

            while (await reader.ReadAsync(token))
            {
                var messageType = await reader.GetFieldValueAsync<string>(0, token);
                var count = await reader.GetFieldValueAsync<int>(1, token);
                results.Add(new ScheduledMessageCount(serviceName, messageType, Uri, count));
            }
        }
        finally
        {
            await conn.CloseAsync();
        }

        // GH-6191: scheduled sends held as wrappers are counted by their real message type
        return await ScheduledMessageSagaFilter.CountWrappedByMessageTypeAsync(this, results, token);
    }

    protected virtual string toTopClause(ScheduledMessageQuery query)
    {
        return "";
    }

    private void writeScheduledMessageWhereClause(ScheduledMessageQuery query, DbCommandBuilder builder)
    {
        if (query.MessageType is not null)
        {
            builder.Append($" and {DatabaseConstants.MessageType} = ");
            builder.AppendParameter(query.MessageType);
        }

        if (query.ExecutionTimeFrom.HasValue)
        {
            builder.Append($" and {DatabaseConstants.ExecutionTime} >= ");
            builder.AppendParameter(query.ExecutionTimeFrom.Value.ToUniversalTime());
        }

        if (query.ExecutionTimeTo.HasValue)
        {
            builder.Append($" and {DatabaseConstants.ExecutionTime} <= ");
            builder.AppendParameter(query.ExecutionTimeTo.Value.ToUniversalTime());
        }

        if (query.GroupId is not null)
        {
            builder.Append($" and {DatabaseConstants.GroupId} = ");
            builder.AppendParameter(query.GroupId);
        }

        if (query.MessageIds.Length > 0)
        {
            writeMessageIdArrayQueryList(builder, query.MessageIds);
        }
    }
}
