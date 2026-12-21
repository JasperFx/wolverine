using System.Data.Common;
using Weasel.Core;
using Wolverine.Persistence.Durability.EnvelopeManagement;
using DbCommandBuilder = Weasel.Core.DbCommandBuilder;

namespace Wolverine.RDBMS;

/// <summary>
///     The read-only listings of the outbox and the inbox. Plain SQL that every relational provider built on this class
///     accepts, with the paging of <see cref="writeSkipTake" />. No statement reads a body, takes a lock or writes, so
///     any process may run them, whichever node owns the rows. Every time is read by asking the driver for a
///     <see cref="DateTimeOffset" /> rather than taking its default type, which a type mapping plugin can change: with
///     Npgsql's NodaTime plugin a <c>timestamptz</c> reads as a NodaTime <c>Instant</c> by default (GH-6806)
/// </summary>
public abstract partial class MessageDatabase<T>
{
    // The inbox rows that still wait. Handled rows are kept only for idempotency
    private static readonly string _waitingStatuses = $"'{EnvelopeStatus.Incoming}', '{EnvelopeStatus.Scheduled}'";

    public async Task<IReadOnlyList<OutgoingEnvelopeGroup>> SummarizeOutgoingAsync(CancellationToken token)
    {
        var withTimestamps = Durability.ProvisionsOutgoingTimestamp;
        var timestamps = withTimestamps
            ? $", min({DatabaseConstants.Timestamp}), max({DatabaseConstants.Timestamp})"
            : string.Empty;

        var builder = ToCommandBuilder();
        builder.Append(
            $"select {DatabaseConstants.Destination}, {DatabaseConstants.OwnerId}, count(*){timestamps} from {QuotedTableNameFor(DatabaseConstants.OutgoingTable)} " +
            $"group by {DatabaseConstants.Destination}, {DatabaseConstants.OwnerId} " +
            $"order by {DatabaseConstants.Destination}, {DatabaseConstants.OwnerId}");

        var groups = new List<OutgoingEnvelopeGroup>();
        await readAsync(builder, async reader =>
        {
            groups.Add(new OutgoingEnvelopeGroup(Uri,
                await reader.GetFieldValueAsync<string>(0, token).ConfigureAwait(false),
                Convert.ToInt32(reader.GetValue(1)),
                Convert.ToInt64(reader.GetValue(2)),
                withTimestamps ? await DatabasePersistence.ReadNullableTimestampAsync(reader, 3, token).ConfigureAwait(false) : null,
                withTimestamps ? await DatabasePersistence.ReadNullableTimestampAsync(reader, 4, token).ConfigureAwait(false) : null));
        }, token).ConfigureAwait(false);

        return groups;
    }

    public async Task<OutgoingEnvelopeResults> QueryOutgoingAsync(OutgoingEnvelopeQuery query,
        CancellationToken token)
    {
        var withTimestamp = Durability.ProvisionsOutgoingTimestamp;
        var table = QuotedTableNameFor(DatabaseConstants.OutgoingTable);

        void appendWhere(DbCommandBuilder builder)
        {
            var filters = new EnvelopeFilters(builder);
            filters.Add(DatabaseConstants.Destination, query.Destination);
            filters.Add(DatabaseConstants.OwnerId, query.OwnerId);
            filters.Add(DatabaseConstants.MessageType, query.MessageType);
        }

        // Columns: 0=id, 1=message_type, 2=destination, 3=owner_id, 4=attempts, 5=deliver_by, 6=total_rows[, 7=timestamp]
        var select = ToCommandBuilder();
        select.Append(
            $"select {DatabaseConstants.Id}, {DatabaseConstants.MessageType}, {DatabaseConstants.Destination}, {DatabaseConstants.OwnerId}, {DatabaseConstants.Attempts}, {DatabaseConstants.DeliverBy}, count(*) over() as total_rows" +
            (withTimestamp ? $", {DatabaseConstants.Timestamp}" : string.Empty) + $" from {table}");
        appendWhere(select);
        appendOldestFirst(select, withTimestamp);
        writeSkipTake(select, query.Offset, query.EffectivePageSize);

        var results = new OutgoingEnvelopeResults
        {
            PageNumber = query.EffectivePageNumber, PageSize = query.EffectivePageSize, DatabaseUri = Uri
        };

        await readAsync(select, async reader =>
        {
            results.TotalCount = Convert.ToInt32(reader.GetValue(6));
            results.Envelopes.Add(new OutgoingEnvelopeSummary
            {
                Id = await reader.GetFieldValueAsync<Guid>(0, token).ConfigureAwait(false),
                MessageType = await reader.GetFieldValueAsync<string>(1, token).ConfigureAwait(false),
                Destination = await reader.GetFieldValueAsync<string>(2, token).ConfigureAwait(false),
                OwnerId = Convert.ToInt32(reader.GetValue(3)),
                Attempts = Convert.ToInt32(reader.GetValue(4)),
                DeliverBy = await DatabasePersistence.ReadNullableTimestampAsync(reader, 5, token).ConfigureAwait(false),
                Timestamp = withTimestamp ? await DatabasePersistence.ReadNullableTimestampAsync(reader, 7, token).ConfigureAwait(false) : null
            });
        }, token).ConfigureAwait(false);

        // A page past the last one has no row to carry the total
        if (results.Envelopes.Count == 0 && query.Offset > 0)
        {
            results.TotalCount = await countAsync(table, appendWhere, token).ConfigureAwait(false);
        }

        return results;
    }

    public async Task<IReadOnlyList<IncomingEnvelopeGroup>> SummarizeIncomingAsync(CancellationToken token)
    {
        var withTimestamps = Durability.ProvisionsIncomingTimestamp;
        var timestamps = withTimestamps
            ? $", min({DatabaseConstants.Timestamp}), max({DatabaseConstants.Timestamp})"
            : string.Empty;

        var builder = ToCommandBuilder();
        builder.Append(
            $"select {DatabaseConstants.ReceivedAt}, {DatabaseConstants.OwnerId}, {DatabaseConstants.Status}, count(*){timestamps} from {QuotedTableNameFor(DatabaseConstants.IncomingTable)} " +
            $"where {DatabaseConstants.Status} in ({_waitingStatuses}) " +
            $"group by {DatabaseConstants.ReceivedAt}, {DatabaseConstants.OwnerId}, {DatabaseConstants.Status} " +
            $"order by {DatabaseConstants.ReceivedAt}, {DatabaseConstants.OwnerId}, {DatabaseConstants.Status}");

        var groups = new List<IncomingEnvelopeGroup>();
        await readAsync(builder, async reader =>
        {
            groups.Add(new IncomingEnvelopeGroup(Uri,
                await reader.IsDBNullAsync(0, token).ConfigureAwait(false)
                    ? null
                    : await reader.GetFieldValueAsync<string>(0, token).ConfigureAwait(false),
                Convert.ToInt32(reader.GetValue(1)),
                Enum.Parse<EnvelopeStatus>(await reader.GetFieldValueAsync<string>(2, token).ConfigureAwait(false)),
                Convert.ToInt64(reader.GetValue(3)),
                withTimestamps ? await DatabasePersistence.ReadNullableTimestampAsync(reader, 4, token).ConfigureAwait(false) : null,
                withTimestamps ? await DatabasePersistence.ReadNullableTimestampAsync(reader, 5, token).ConfigureAwait(false) : null));
        }, token).ConfigureAwait(false);

        return groups;
    }

    public async Task<IncomingEnvelopeResults> QueryIncomingAsync(IncomingEnvelopeQuery query,
        CancellationToken token)
    {
        var withTimestamp = Durability.ProvisionsIncomingTimestamp;
        var table = QuotedTableNameFor(DatabaseConstants.IncomingTable);

        void appendWhere(DbCommandBuilder builder)
        {
            if (query.Status.HasValue)
            {
                builder.Append($" where {DatabaseConstants.Status} = ");
                builder.AppendParameter(query.Status.Value.ToString());
            }
            else
            {
                builder.Append($" where {DatabaseConstants.Status} in ({_waitingStatuses})");
            }

            var filters = new EnvelopeFilters(builder, hasWhere: true);
            filters.Add(DatabaseConstants.ReceivedAt, query.ReceivedAt);
            filters.Add(DatabaseConstants.OwnerId, query.OwnerId);
            filters.Add(DatabaseConstants.MessageType, query.MessageType);
        }

        // Columns: 0=id, 1=message_type, 2=status, 3=owner_id, 4=received_at, 5=attempts, 6=execution_time,
        // 7=total_rows[, 8=timestamp]
        var select = ToCommandBuilder();
        select.Append(
            $"select {DatabaseConstants.Id}, {DatabaseConstants.MessageType}, {DatabaseConstants.Status}, {DatabaseConstants.OwnerId}, {DatabaseConstants.ReceivedAt}, {DatabaseConstants.Attempts}, {DatabaseConstants.ExecutionTime}, count(*) over() as total_rows" +
            (withTimestamp ? $", {DatabaseConstants.Timestamp}" : string.Empty) + $" from {table}");
        appendWhere(select);
        appendOldestFirst(select, withTimestamp);
        writeSkipTake(select, query.Offset, query.EffectivePageSize);

        var results = new IncomingEnvelopeResults
        {
            PageNumber = query.EffectivePageNumber, PageSize = query.EffectivePageSize, DatabaseUri = Uri
        };

        await readAsync(select, async reader =>
        {
            results.TotalCount = Convert.ToInt32(reader.GetValue(7));
            results.Envelopes.Add(new IncomingEnvelopeSummary
            {
                Id = await reader.GetFieldValueAsync<Guid>(0, token).ConfigureAwait(false),
                MessageType = await reader.GetFieldValueAsync<string>(1, token).ConfigureAwait(false),
                Status = Enum.Parse<EnvelopeStatus>(await reader.GetFieldValueAsync<string>(2, token)
                    .ConfigureAwait(false)),
                OwnerId = Convert.ToInt32(reader.GetValue(3)),
                ReceivedAt = await reader.IsDBNullAsync(4, token).ConfigureAwait(false)
                    ? null
                    : await reader.GetFieldValueAsync<string>(4, token).ConfigureAwait(false),
                Attempts = Convert.ToInt32(reader.GetValue(5)),
                ExecutionTime = await DatabasePersistence.ReadNullableTimestampAsync(reader, 6, token).ConfigureAwait(false),
                Timestamp = withTimestamp ? await DatabasePersistence.ReadNullableTimestampAsync(reader, 8, token).ConfigureAwait(false) : null
            });
        }, token).ConfigureAwait(false);

        // A page past the last one has no row to carry the total
        if (results.Envelopes.Count == 0 && query.Offset > 0)
        {
            results.TotalCount = await countAsync(table, appendWhere, token).ConfigureAwait(false);
        }

        return results;
    }

    // Oldest first, with the id to keep rows of the same time in one order from page to page
    private static void appendOldestFirst(DbCommandBuilder builder, bool withTimestamp)
    {
        builder.Append(withTimestamp
            ? $" order by {DatabaseConstants.Timestamp}, {DatabaseConstants.Id}"
            : $" order by {DatabaseConstants.Id}");
    }

    private async Task<int> countAsync(string table, Action<DbCommandBuilder> appendWhere, CancellationToken token)
    {
        var count = ToCommandBuilder();
        count.Append($"select count(*) from {table}");
        appendWhere(count);

        await using var conn = await DataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        try
        {
            await using var command = count.Compile();
            command.Connection = conn;
            return Convert.ToInt32(await command.ExecuteScalarAsync(token).ConfigureAwait(false));
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    private async Task readAsync(DbCommandBuilder builder, Func<DbDataReader, Task> readRow, CancellationToken token)
    {
        await using var conn = await DataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        try
        {
            await using var command = builder.Compile();
            command.Connection = conn;

            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                await readRow(reader).ConfigureAwait(false);
            }
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    // Appends "where" before the first filter and "and" before the others, and skips the filters not set
    private sealed class EnvelopeFilters(DbCommandBuilder builder, bool hasWhere = false)
    {
        private bool _hasWhere = hasWhere;

        public void Add(string column, string? value)
        {
            if (value is null) return;

            appendColumn(column);
            builder.AppendParameter(value);
        }

        public void Add(string column, int? value)
        {
            if (value is null) return;

            appendColumn(column);
            builder.AppendParameter(value.Value);
        }

        private void appendColumn(string column)
        {
            builder.Append(_hasWhere ? $" and {column} = " : $" where {column} = ");
            _hasWhere = true;
        }
    }
}
