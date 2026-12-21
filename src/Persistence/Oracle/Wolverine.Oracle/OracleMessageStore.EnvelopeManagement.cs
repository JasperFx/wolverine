using System.Data.Common;
using Wolverine.Oracle.Util;
using Wolverine.Persistence.Durability.EnvelopeManagement;
using Wolverine.RDBMS;

namespace Wolverine.Oracle;

/// <summary>
///     The read-only listings of the outbox and the inbox, as <c>MessageDatabase</c> has them for the other relational
///     stores. No statement reads a body, takes a lock or writes, so any process may run them, and every time is read
///     as a <see cref="DateTimeOffset" /> the way the other stores read it
/// </summary>
internal partial class OracleMessageStore
{
    // The inbox rows that still wait. Handled rows are kept only for idempotency
    private static readonly string _waitingStatuses = $"'{EnvelopeStatus.Incoming}', '{EnvelopeStatus.Scheduled}'";

    public async Task<IReadOnlyList<OutgoingEnvelopeGroup>> SummarizeOutgoingAsync(CancellationToken token)
    {
        var withTimestamps = _durability.ProvisionsOutgoingTimestamp;
        var timestamps = withTimestamps
            ? $", MIN({DatabaseConstants.Timestamp}), MAX({DatabaseConstants.Timestamp})"
            : string.Empty;

        var builder = ToOracleCommandBuilder();
        builder.Append(
            $"SELECT {DatabaseConstants.Destination}, {DatabaseConstants.OwnerId}, COUNT(*){timestamps} FROM {SchemaName}.{DatabaseConstants.OutgoingTable} " +
            $"GROUP BY {DatabaseConstants.Destination}, {DatabaseConstants.OwnerId} " +
            $"ORDER BY {DatabaseConstants.Destination}, {DatabaseConstants.OwnerId}");

        var groups = new List<OutgoingEnvelopeGroup>();
        await readAsync(builder, async reader =>
        {
            groups.Add(new OutgoingEnvelopeGroup(Uri,
                await reader.GetFieldValueAsync<string>(0, token),
                Convert.ToInt32(reader.GetValue(1)),
                Convert.ToInt64(reader.GetValue(2)),
                withTimestamps ? await DatabasePersistence.ReadNullableTimestampAsync(reader, 3, token) : null,
                withTimestamps ? await DatabasePersistence.ReadNullableTimestampAsync(reader, 4, token) : null));
        }, token);

        return groups;
    }

    public async Task<OutgoingEnvelopeResults> QueryOutgoingAsync(OutgoingEnvelopeQuery query, CancellationToken token)
    {
        var withTimestamp = _durability.ProvisionsOutgoingTimestamp;
        var table = $"{SchemaName}.{DatabaseConstants.OutgoingTable}";

        void appendWhere(Weasel.Oracle.CommandBuilder builder)
        {
            builder.Append(" WHERE 1 = 1");
            appendFilter(builder, DatabaseConstants.Destination, query.Destination);
            appendFilter(builder, DatabaseConstants.OwnerId, query.OwnerId);
            appendFilter(builder, DatabaseConstants.MessageType, query.MessageType);
        }

        // Columns: 0=id, 1=message_type, 2=destination, 3=owner_id, 4=attempts, 5=deliver_by, 6=total_rows[, 7=timestamp]
        var select = ToOracleCommandBuilder();
        select.Append(
            $"SELECT {DatabaseConstants.Id}, {DatabaseConstants.MessageType}, {DatabaseConstants.Destination}, {DatabaseConstants.OwnerId}, {DatabaseConstants.Attempts}, {DatabaseConstants.DeliverBy}, COUNT(*) OVER() AS total_rows" +
            (withTimestamp ? $", {DatabaseConstants.Timestamp}" : string.Empty) + $" FROM {table}");
        appendWhere(select);
        appendOldestFirstPage(select, withTimestamp, query);

        var results = new OutgoingEnvelopeResults
        {
            PageNumber = query.EffectivePageNumber, PageSize = query.EffectivePageSize, DatabaseUri = Uri
        };

        await readAsync(select, async reader =>
        {
            results.TotalCount = Convert.ToInt32(reader.GetValue(6));
            results.Envelopes.Add(new OutgoingEnvelopeSummary
            {
                Id = OracleEnvelopeReader.ReadGuid(reader, 0),
                MessageType = await reader.GetFieldValueAsync<string>(1, token),
                Destination = await reader.GetFieldValueAsync<string>(2, token),
                OwnerId = Convert.ToInt32(reader.GetValue(3)),
                Attempts = Convert.ToInt32(reader.GetValue(4)),
                DeliverBy = await DatabasePersistence.ReadNullableTimestampAsync(reader, 5, token),
                Timestamp = withTimestamp ? await DatabasePersistence.ReadNullableTimestampAsync(reader, 7, token) : null
            });
        }, token);

        // A page past the last one has no row to carry the total
        if (results.Envelopes.Count == 0 && query.Offset > 0)
        {
            results.TotalCount = await countAsync(table, appendWhere, token);
        }

        return results;
    }

    public async Task<IReadOnlyList<IncomingEnvelopeGroup>> SummarizeIncomingAsync(CancellationToken token)
    {
        var withTimestamps = _durability.ProvisionsIncomingTimestamp;
        var timestamps = withTimestamps
            ? $", MIN({DatabaseConstants.Timestamp}), MAX({DatabaseConstants.Timestamp})"
            : string.Empty;

        var builder = ToOracleCommandBuilder();
        builder.Append(
            $"SELECT {DatabaseConstants.ReceivedAt}, {DatabaseConstants.OwnerId}, {DatabaseConstants.Status}, COUNT(*){timestamps} FROM {SchemaName}.{DatabaseConstants.IncomingTable} " +
            $"WHERE {DatabaseConstants.Status} IN ({_waitingStatuses}) " +
            $"GROUP BY {DatabaseConstants.ReceivedAt}, {DatabaseConstants.OwnerId}, {DatabaseConstants.Status} " +
            $"ORDER BY {DatabaseConstants.ReceivedAt}, {DatabaseConstants.OwnerId}, {DatabaseConstants.Status}");

        var groups = new List<IncomingEnvelopeGroup>();
        await readAsync(builder, async reader =>
        {
            groups.Add(new IncomingEnvelopeGroup(Uri,
                await reader.IsDBNullAsync(0, token) ? null : await reader.GetFieldValueAsync<string>(0, token),
                Convert.ToInt32(reader.GetValue(1)),
                Enum.Parse<EnvelopeStatus>(await reader.GetFieldValueAsync<string>(2, token)),
                Convert.ToInt64(reader.GetValue(3)),
                withTimestamps ? await DatabasePersistence.ReadNullableTimestampAsync(reader, 4, token) : null,
                withTimestamps ? await DatabasePersistence.ReadNullableTimestampAsync(reader, 5, token) : null));
        }, token);

        return groups;
    }

    public async Task<IncomingEnvelopeResults> QueryIncomingAsync(IncomingEnvelopeQuery query, CancellationToken token)
    {
        var withTimestamp = _durability.ProvisionsIncomingTimestamp;
        var table = $"{SchemaName}.{DatabaseConstants.IncomingTable}";

        void appendWhere(Weasel.Oracle.CommandBuilder builder)
        {
            if (query.Status.HasValue)
            {
                builder.Append($" WHERE {DatabaseConstants.Status} = ");
                builder.AppendParameter(query.Status.Value.ToString());
            }
            else
            {
                builder.Append($" WHERE {DatabaseConstants.Status} IN ({_waitingStatuses})");
            }

            appendFilter(builder, DatabaseConstants.ReceivedAt, query.ReceivedAt);
            appendFilter(builder, DatabaseConstants.OwnerId, query.OwnerId);
            appendFilter(builder, DatabaseConstants.MessageType, query.MessageType);
        }

        // Columns: 0=id, 1=message_type, 2=status, 3=owner_id, 4=received_at, 5=attempts, 6=execution_time,
        // 7=total_rows[, 8=timestamp]
        var select = ToOracleCommandBuilder();
        select.Append(
            $"SELECT {DatabaseConstants.Id}, {DatabaseConstants.MessageType}, {DatabaseConstants.Status}, {DatabaseConstants.OwnerId}, {DatabaseConstants.ReceivedAt}, {DatabaseConstants.Attempts}, {DatabaseConstants.ExecutionTime}, COUNT(*) OVER() AS total_rows" +
            (withTimestamp ? $", {DatabaseConstants.Timestamp}" : string.Empty) + $" FROM {table}");
        appendWhere(select);
        appendOldestFirstPage(select, withTimestamp, query);

        var results = new IncomingEnvelopeResults
        {
            PageNumber = query.EffectivePageNumber, PageSize = query.EffectivePageSize, DatabaseUri = Uri
        };

        await readAsync(select, async reader =>
        {
            results.TotalCount = Convert.ToInt32(reader.GetValue(7));
            results.Envelopes.Add(new IncomingEnvelopeSummary
            {
                Id = OracleEnvelopeReader.ReadGuid(reader, 0),
                MessageType = await reader.GetFieldValueAsync<string>(1, token),
                Status = Enum.Parse<EnvelopeStatus>(await reader.GetFieldValueAsync<string>(2, token)),
                OwnerId = Convert.ToInt32(reader.GetValue(3)),
                ReceivedAt = await reader.IsDBNullAsync(4, token) ? null : await reader.GetFieldValueAsync<string>(4, token),
                Attempts = Convert.ToInt32(reader.GetValue(5)),
                ExecutionTime = await DatabasePersistence.ReadNullableTimestampAsync(reader, 6, token),
                Timestamp = withTimestamp ? await DatabasePersistence.ReadNullableTimestampAsync(reader, 8, token) : null
            });
        }, token);

        // A page past the last one has no row to carry the total
        if (results.Envelopes.Count == 0 && query.Offset > 0)
        {
            results.TotalCount = await countAsync(table, appendWhere, token);
        }

        return results;
    }

    private static void appendFilter(Weasel.Oracle.CommandBuilder builder, string column, string? value)
    {
        if (value is null) return;

        builder.Append($" AND {column} = ");
        builder.AppendParameter(value);
    }

    private static void appendFilter(Weasel.Oracle.CommandBuilder builder, string column, int? value)
    {
        if (value is null) return;

        builder.Append($" AND {column} = ");
        builder.AppendParameter(value.Value);
    }

    // Oldest first, with the id to keep rows of the same time in one order from page to page
    private static void appendOldestFirstPage(Weasel.Oracle.CommandBuilder builder, bool withTimestamp,
        StoredEnvelopeQuery query)
    {
        builder.Append(withTimestamp
            ? $" ORDER BY {DatabaseConstants.Timestamp}, {DatabaseConstants.Id}"
            : $" ORDER BY {DatabaseConstants.Id}");
        builder.Append($" OFFSET {query.Offset} ROWS FETCH NEXT {query.EffectivePageSize} ROWS ONLY");
    }

    private async Task<int> countAsync(string table, Action<Weasel.Oracle.CommandBuilder> appendWhere,
        CancellationToken token)
    {
        var count = ToOracleCommandBuilder();
        count.Append($"SELECT COUNT(*) FROM {table}");
        appendWhere(count);

        await using var conn = CreateConnection();
        await conn.OpenAsync(token);
        try
        {
            await using var cmd = count.Compile();
            cmd.Connection = conn;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(token));
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    private async Task readAsync(Weasel.Oracle.CommandBuilder builder, Func<DbDataReader, Task> readRow,
        CancellationToken token)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync(token);
        try
        {
            await using var cmd = builder.Compile();
            cmd.Connection = conn;

            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                await readRow(reader);
            }
        }
        finally
        {
            await conn.CloseAsync();
        }
    }
}
