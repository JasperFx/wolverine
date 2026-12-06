using System.Data.Common;
using System.Globalization;
using JasperFx.Core;
using Weasel.Core;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Transports.Sending;
using DbCommandBuilder = Weasel.Core.DbCommandBuilder;

namespace Wolverine.RDBMS;

/// <summary>
/// GH-3475. The <c>wolverine_native_scheduled</c> table: the broker's handle on every message a broker scheduled
/// natively for a transport that can cancel it, so that any node can cancel or reschedule it. Main store only, behind
/// <see cref="DurabilitySettings.TrackNativeScheduledMessages"/>. Plain parameterized statements, so one
/// implementation serves PostgreSQL, SQL Server, MySQL and SQLite
/// </summary>
public abstract partial class MessageDatabase<T> : INativeScheduledMessageStore
{
    private const string NativeScheduledFields =
        $"{DatabaseConstants.Id}, {DatabaseConstants.Destination}, {DatabaseConstants.TenantId}, " +
        $"{DatabaseConstants.MessageType}, {DatabaseConstants.GroupId}, {DatabaseConstants.SagaId}, " +
        $"{DatabaseConstants.ExecutionTime}, {DatabaseConstants.NativeHandle}, {DatabaseConstants.Body}";

    /// <inheritdoc />
    public INativeScheduledMessageStore NativeScheduledMessages { get; private set; } =
        NullNativeScheduledMessageStore.Instance;

    bool INativeScheduledMessageStore.Enabled => true;

    private string nativeScheduledTable => QuotedTableNameFor(DatabaseConstants.NativeScheduledTableName);

    async Task INativeScheduledMessageStore.StoreNativeScheduledAsync(NativeScheduledMessage message,
        CancellationToken token)
    {
        if (message.NativeHandle == null)
        {
            throw new ArgumentOutOfRangeException(nameof(message), "Only a message with a native handle is kept");
        }

        var builder = ToCommandBuilder();

        // Replaces the row a reschedule leaves behind, in the same batch
        builder.Append($"delete from {nativeScheduledTable} where {DatabaseConstants.Id} = ");
        appendNativeValue(builder, message.EnvelopeId);
        builder.Append(";");

        builder.Append($"insert into {nativeScheduledTable} ({NativeScheduledFields}) values (");
        appendNativeValue(builder, message.EnvelopeId);
        builder.Append(", ");
        appendNativeValue(builder, message.Destination.ToString());
        builder.Append(", ");
        appendNativeValue(builder, message.TenantId);
        builder.Append(", ");
        appendNativeValue(builder, message.MessageType);
        builder.Append(", ");
        appendNativeValue(builder, message.GroupId);
        builder.Append(", ");
        appendNativeValue(builder, message.SagaId);
        builder.Append(", ");
        appendNativeValue(builder, message.ScheduledTime.ToUniversalTime());
        builder.Append(", ");
        appendNativeValue(builder, Convert.ToString(message.NativeHandle, CultureInfo.InvariantCulture));
        builder.Append(", ");
        appendNativeValue(builder, message.SerializedEnvelope);
        builder.Append(")");

        await using var conn = await DataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        try
        {
            await using var tx = await conn.BeginTransactionAsync(token).ConfigureAwait(false);
            await using var cmd = builder.Compile();
            cmd.Connection = conn;
            cmd.Transaction = tx;
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            await tx.CommitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    async Task<IReadOnlyList<NativeScheduledMessage>> INativeScheduledMessageStore.FindNativeScheduledAsync(
        ScheduledMessageQuery query, CancellationToken token)
    {
        var builder = ToCommandBuilder();
        builder.Append($"select {NativeScheduledFields} from {nativeScheduledTable} where 1 = 1");

        if (query.MessageIds.Length > 0)
        {
            writeMessageIdArrayQueryList(builder, query.MessageIds);
        }

        appendNativeFilter(builder, DatabaseConstants.MessageType, query.MessageType);
        appendNativeFilter(builder, DatabaseConstants.GroupId, query.GroupId);
        appendNativeFilter(builder, DatabaseConstants.TenantId, query.TenantId.IsEmpty() ? null : query.TenantId);
        appendNativeFilter(builder, DatabaseConstants.SagaId, query.SagaId.IsEmpty() ? null : query.SagaId);

        // The execution time window is applied by the caller, with the clock it works on

        var list = new List<NativeScheduledMessage>();

        await using var conn = await DataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        try
        {
            await using var cmd = builder.Compile();
            cmd.Connection = conn;
            await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);

            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(await readNativeScheduledAsync(reader, token).ConfigureAwait(false));
            }
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }

        return list;
    }

    async Task INativeScheduledMessageStore.DeleteNativeScheduledAsync(Guid[] envelopeIds, CancellationToken token)
    {
        if (envelopeIds.Length == 0) return;

        var builder = ToCommandBuilder();
        builder.Append($"delete from {nativeScheduledTable} where 1 = 1");
        writeMessageIdArrayQueryList(builder, envelopeIds);

        await executeNativeScheduledAsync(builder, token).ConfigureAwait(false);
    }

    async Task INativeScheduledMessageStore.DeleteDueNativeScheduledAsync(DateTimeOffset now, CancellationToken token)
    {
        var builder = ToCommandBuilder();
        builder.Append($"delete from {nativeScheduledTable} where 1 = 1");
        writeAlreadyDue(builder, now);

        await executeNativeScheduledAsync(builder, token).ConfigureAwait(false);
    }

    private async Task executeNativeScheduledAsync(DbCommandBuilder builder, CancellationToken token)
    {
        await using var conn = await DataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        try
        {
            await using var cmd = builder.Compile();
            cmd.Connection = conn;
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    private static async Task<NativeScheduledMessage> readNativeScheduledAsync(DbDataReader reader,
        CancellationToken token)
    {
        var id = await reader.GetFieldValueAsync<Guid>(0, token).ConfigureAwait(false);
        var destination = new Uri(await reader.GetFieldValueAsync<string>(1, token).ConfigureAwait(false));
        var executionTime = await reader.GetFieldValueAsync<DateTimeOffset>(6, token).ConfigureAwait(false);

        return new NativeScheduledMessage(id, destination, executionTime)
        {
            TenantId = await nullableStringAsync(reader, 2, token).ConfigureAwait(false),
            MessageType = await nullableStringAsync(reader, 3, token).ConfigureAwait(false),
            GroupId = await nullableStringAsync(reader, 4, token).ConfigureAwait(false),
            SagaId = await nullableStringAsync(reader, 5, token).ConfigureAwait(false),
            NativeHandle = await reader.GetFieldValueAsync<string>(7, token).ConfigureAwait(false),
            SerializedEnvelope = await reader.IsDBNullAsync(8, token).ConfigureAwait(false)
                ? null
                : await reader.GetFieldValueAsync<byte[]>(8, token).ConfigureAwait(false)
        };
    }

    private static async Task<string?> nullableStringAsync(DbDataReader reader, int index, CancellationToken token)
    {
        return await reader.IsDBNullAsync(index, token).ConfigureAwait(false)
            ? null
            : await reader.GetFieldValueAsync<string>(index, token).ConfigureAwait(false);
    }

    private static void appendNativeFilter(DbCommandBuilder builder, string column, string? value)
    {
        if (value == null) return;

        builder.Append($" and {column} = ");
        appendNativeValue(builder, value);
    }

    // GH-4320's rule: let ADO.NET infer the type, so a Guid reaches SQL Server as a uniqueidentifier
    private static void appendNativeValue(DbCommandBuilder builder, object? value)
    {
        var parameter = builder.AddParameter(value);
        builder.Append('@');
        builder.Append(parameter.ParameterName);
    }
}
