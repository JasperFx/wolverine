using JasperFx.Core;
using Oracle.ManagedDataAccess.Client;
using Wolverine.Oracle.Util;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.RDBMS;

namespace Wolverine.Oracle;

internal partial class OracleMessageStore
{
    public IScheduledMessages ScheduledMessages => this;

    async Task<ScheduledMessageResults> IScheduledMessages.QueryAsync(ScheduledMessageQuery query, CancellationToken token)
    {
        if (ScheduledMessageSagaFilter.AppliesTo(query))
        {
            return await ScheduledMessageSagaFilter.QueryAsync(this, query, token);
        }

        var builder = ToOracleCommandBuilder();

        builder.Append(
            $"SELECT {DatabaseConstants.Id}, {DatabaseConstants.MessageType}, {DatabaseConstants.ExecutionTime}, {DatabaseConstants.ReceivedAt}, {DatabaseConstants.Attempts}, COUNT(*) OVER() as total_rows, {DatabaseConstants.Body}, {DatabaseConstants.GroupId} FROM {SchemaName}.{DatabaseConstants.IncomingTable} WHERE {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}'");

        writeScheduledMessageWhereClause(query, builder);

        builder.Append($" ORDER BY {DatabaseConstants.ExecutionTime}");

        if (query.PageNumber <= 0) query.PageNumber = 1;

        if (query.PageSize > 0)
        {
            var offset = query.PageNumber <= 1 ? 0 : (query.PageNumber - 1) * query.PageSize;
            builder.Append($" OFFSET {offset} ROWS FETCH NEXT {query.PageSize} ROWS ONLY");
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
                Id = OracleEnvelopeReader.ReadGuid(reader, 0),
                MessageType = await reader.GetFieldValueAsync<string>(1, token),
                Attempts = Convert.ToInt32(reader.GetValue(4))
            };

            if (!await reader.IsDBNullAsync(2, token))
            {
                summary.ScheduledTime = await reader.GetFieldValueAsync<DateTimeOffset>(2, token);
            }

            if (!await reader.IsDBNullAsync(3, token))
            {
                summary.Destination = await reader.GetFieldValueAsync<string>(3, token);
            }

            // The body is read only for its tenant and saga ids, which the incoming table has no columns for.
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
                results.TotalCount = Convert.ToInt32(reader.GetValue(5));
            }
        }

        await reader.CloseAsync();
        await conn.CloseAsync();

        return results;
    }

    async Task IScheduledMessages.CancelAsync(ScheduledMessageQuery query, CancellationToken token)
    {
        if (ScheduledMessageSagaFilter.MatchesWrappedMessageTypeOnly(query))
        {
        // GH-6191: by the stored message type in one statement, then the scheduled sends of that type held as
        // wrappers, by id
            await ((IScheduledMessages)this).CancelAsync(ScheduledMessageSagaFilter.ByStoredMessageType(query), token);
            if (await ScheduledMessageSagaFilter.ResolveWrappedAsync(this, query, token) is { } wrapped)
            {
                await ((IScheduledMessages)this).CancelAsync(wrapped, token);
            }

            return;
        }

        if (ScheduledMessageSagaFilter.AppliesTo(query))
        {
            var bySagaIds = await ScheduledMessageSagaFilter.ResolveCancellationAsync(this, query, token);
            if (bySagaIds == null) return;
            query = bySagaIds;
        }

        var builder = ToOracleCommandBuilder();

        builder.Append(
            $"DELETE FROM {SchemaName}.{DatabaseConstants.IncomingTable} WHERE {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}'");

        writeScheduledMessageWhereClause(query, builder);

        await using var cmd = builder.Compile();

        await using var conn = await _dataSource.OpenConnectionAsync(token);
        try
        {
            cmd.Connection = conn;
            await cmd.ExecuteNonQueryAsync(token);
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    async Task IScheduledMessages.RescheduleAsync(Guid envelopeId, DateTimeOffset newExecutionTime, CancellationToken token)
    {
        var builder = ToOracleCommandBuilder();

        builder.Append(
            $"UPDATE {SchemaName}.{DatabaseConstants.IncomingTable} SET {DatabaseConstants.ExecutionTime} = ");
        builder.AppendParameter(newExecutionTime.ToUniversalTime());
        builder.Append($" WHERE {DatabaseConstants.Id} = ");
        builder.AppendParameter(envelopeId);
        builder.Append($" AND {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}'");

        await using var cmd = builder.Compile();

        await using var conn = await _dataSource.OpenConnectionAsync(token);
        try
        {
            cmd.Connection = conn;
            await cmd.ExecuteNonQueryAsync(token);
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    async Task IScheduledMessages.RescheduleAsync(ScheduledMessageQuery query, DateTimeOffset newExecutionTime,
        CancellationToken token)
    {
        ScheduledMessageSagaFilter.AssertHasCriteria(query);

        if (ScheduledMessageSagaFilter.MatchesWrappedMessageTypeOnly(query))
        {
        // GH-6191: by the stored message type in one statement, then the scheduled sends of that type held as
        // wrappers, by id
            await ((IScheduledMessages)this).RescheduleAsync(ScheduledMessageSagaFilter.ByStoredMessageType(query), newExecutionTime, token);
            if (await ScheduledMessageSagaFilter.ResolveWrappedAsync(this, query, token) is { } wrapped)
            {
                await ((IScheduledMessages)this).RescheduleAsync(wrapped, newExecutionTime, token);
            }

            return;
        }

        if (ScheduledMessageSagaFilter.AppliesTo(query))
        {
            var byIds = await ScheduledMessageSagaFilter.ResolveCancellationAsync(this, query, token);
            if (byIds == null) return;
            query = byIds;
        }

        // GH-5167. One statement for every match; only rows still Scheduled move
        var builder = ToOracleCommandBuilder();

        builder.Append(
            $"UPDATE {SchemaName}.{DatabaseConstants.IncomingTable} SET {DatabaseConstants.ExecutionTime} = ");
        builder.AppendParameter(newExecutionTime.ToUniversalTime());
        builder.Append($" WHERE {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}'");

        writeScheduledMessageWhereClause(query, builder);

        await using var cmd = builder.Compile();

        await using var conn = await _dataSource.OpenConnectionAsync(token);
        try
        {
            cmd.Connection = conn;
            await cmd.ExecuteNonQueryAsync(token);
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    // GH-6187. One delete of the matching rows still waiting for their time, and a count of the due ones left alone
    async Task<ScheduledMessageChangeResult> IScheduledMessages.TryCancelAsync(ScheduledMessageQuery query,
        DateTimeOffset now, CancellationToken token)
    {
        ScheduledMessageSagaFilter.AssertHasCriteria(query);

        if (ScheduledMessageSagaFilter.MatchesWrappedMessageTypeOnly(query))
        {
        // GH-6191: by the stored message type in one statement, then the scheduled sends of that type held as
        // wrappers, by id
            var result = await ((IScheduledMessages)this).TryCancelAsync(ScheduledMessageSagaFilter.ByStoredMessageType(query), now, token);
            if (await ScheduledMessageSagaFilter.ResolveWrappedAsync(this, query, token) is { } wrapped)
            {
                result += await ((IScheduledMessages)this).TryCancelAsync(wrapped, now, token);
            }

            return result;
        }

        if (ScheduledMessageSagaFilter.AppliesTo(query))
        {
            var byIds = await ScheduledMessageSagaFilter.ResolveCancellationAsync(this, query, token);
            if (byIds == null) return ScheduledMessageChangeResult.None;
            query = byIds;
        }

        var builder = ToOracleCommandBuilder();
        builder.Append(
            $"DELETE FROM {SchemaName}.{DatabaseConstants.IncomingTable} WHERE {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}'");
        writeStillWaiting(builder, now);
        writeScheduledMessageWhereClause(query, builder);

        await using var conn = await _dataSource.OpenConnectionAsync(token);
        try
        {
            var tooLate = await countDueAsync(conn, query, now, token);

            await using var cmd = builder.Compile();
            cmd.Connection = conn;
            var cancelled = await cmd.ExecuteNonQueryAsync(token);

            return new ScheduledMessageChangeResult { Cancelled = cancelled, TooLate = tooLate };
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    async Task<ScheduledMessageChangeResult> IScheduledMessages.TryRescheduleAsync(ScheduledMessageQuery query,
        DateTimeOffset newExecutionTime, DateTimeOffset now, CancellationToken token)
    {
        ScheduledMessageSagaFilter.AssertHasCriteria(query);

        if (ScheduledMessageSagaFilter.MatchesWrappedMessageTypeOnly(query))
        {
        // GH-6191: by the stored message type in one statement, then the scheduled sends of that type held as
        // wrappers, by id
            var result = await ((IScheduledMessages)this).TryRescheduleAsync(ScheduledMessageSagaFilter.ByStoredMessageType(query),
                newExecutionTime, now, token);
            if (await ScheduledMessageSagaFilter.ResolveWrappedAsync(this, query, token) is { } wrapped)
            {
                result += await ((IScheduledMessages)this).TryRescheduleAsync(wrapped, newExecutionTime, now, token);
            }

            return result;
        }

        if (ScheduledMessageSagaFilter.AppliesTo(query))
        {
            var byIds = await ScheduledMessageSagaFilter.ResolveCancellationAsync(this, query, token);
            if (byIds == null) return ScheduledMessageChangeResult.None;
            query = byIds;
        }

        var builder = ToOracleCommandBuilder();
        builder.Append(
            $"UPDATE {SchemaName}.{DatabaseConstants.IncomingTable} SET {DatabaseConstants.ExecutionTime} = ");
        builder.AppendParameter(newExecutionTime.ToUniversalTime());
        builder.Append($" WHERE {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}'");
        writeStillWaiting(builder, now);
        writeScheduledMessageWhereClause(query, builder);

        await using var conn = await _dataSource.OpenConnectionAsync(token);
        try
        {
            var tooLate = await countDueAsync(conn, query, now, token);

            await using var cmd = builder.Compile();
            cmd.Connection = conn;
            var rescheduled = await cmd.ExecuteNonQueryAsync(token);

            return new ScheduledMessageChangeResult { Rescheduled = rescheduled, TooLate = tooLate };
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    private async Task<int> countDueAsync(OracleConnection conn, ScheduledMessageQuery query,
        DateTimeOffset now, CancellationToken token)
    {
        var builder = ToOracleCommandBuilder();
        builder.Append(
            $"SELECT COUNT(*) FROM {SchemaName}.{DatabaseConstants.IncomingTable} WHERE {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}'");
        builder.Append($" AND {DatabaseConstants.ExecutionTime} <= ");
        builder.AppendParameter(now.ToUniversalTime());
        writeScheduledMessageWhereClause(query, builder);

        await using var cmd = builder.Compile();
        cmd.Connection = conn;
        var count = await cmd.ExecuteScalarAsync(token);

        return count is null or DBNull ? 0 : Convert.ToInt32(count);
    }

    private static void writeStillWaiting(Weasel.Oracle.CommandBuilder builder, DateTimeOffset now)
    {
        builder.Append(
            $" AND ({DatabaseConstants.ExecutionTime} IS NULL OR {DatabaseConstants.ExecutionTime} > ");
        builder.AppendParameter(now.ToUniversalTime());
        builder.Append(")");
    }

    async Task<IReadOnlyList<ScheduledMessageCount>> IScheduledMessages.SummarizeAsync(string serviceName, CancellationToken token)
    {
        var builder = ToOracleCommandBuilder();
        builder.Append(
            $"SELECT {DatabaseConstants.MessageType}, COUNT(*) as total FROM {SchemaName}.{DatabaseConstants.IncomingTable} WHERE {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}' GROUP BY {DatabaseConstants.MessageType}");

        await using var cmd = builder.Compile();

        var results = new List<ScheduledMessageCount>();

        await using var conn = await _dataSource.OpenConnectionAsync(token);
        try
        {
            cmd.Connection = conn;
            await using var reader = await cmd.ExecuteReaderAsync(token);

            while (await reader.ReadAsync(token))
            {
                var messageType = await reader.GetFieldValueAsync<string>(0, token);
                var count = Convert.ToInt32(await reader.GetFieldValueAsync<decimal>(1, token));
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

    private void writeScheduledMessageWhereClause(ScheduledMessageQuery query, Weasel.Oracle.CommandBuilder builder)
    {
        if (query.MessageType is not null)
        {
            builder.Append($" AND {DatabaseConstants.MessageType} = ");
            builder.AppendParameter(query.MessageType);
        }

        if (query.ExecutionTimeFrom.HasValue)
        {
            builder.Append($" AND {DatabaseConstants.ExecutionTime} >= ");
            builder.AppendParameter(query.ExecutionTimeFrom.Value.ToUniversalTime());
        }

        if (query.ExecutionTimeTo.HasValue)
        {
            builder.Append($" AND {DatabaseConstants.ExecutionTime} <= ");
            builder.AppendParameter(query.ExecutionTimeTo.Value.ToUniversalTime());
        }

        if (query.GroupId is not null)
        {
            builder.Append($" AND {DatabaseConstants.GroupId} = ");
            builder.AppendParameter(query.GroupId);
        }

        if (query.MessageIds.Length > 0)
        {
            builder.Append(" AND id IN (");
            for (var i = 0; i < query.MessageIds.Length; i++)
            {
                if (i > 0) builder.Append(", ");
                builder.AppendParameter(query.MessageIds[i]);
            }
            builder.Append(")");
        }
    }
}
