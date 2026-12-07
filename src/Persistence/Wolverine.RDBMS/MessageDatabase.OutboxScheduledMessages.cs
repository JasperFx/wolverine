using Weasel.Core;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime.Serialization;
using DbCommandBuilder = Weasel.Core.DbCommandBuilder;

namespace Wolverine.RDBMS;

/// <summary>
/// GH-6200. Scheduled messages still waiting, unsent, in the outbox table, for cancelling and rescheduling them before
/// the sending agent hands them to a broker that schedules natively. Every change is conditional on the row's owner,
/// and the outbox recovery reads back what it claimed before it sends (<see cref="LoadClaimedOutgoingAsync"/>). Plain
/// parameterized statements, so one implementation serves PostgreSQL, SQL Server, MySQL and SQLite
/// </summary>
public abstract partial class MessageDatabase<T> : IOutboxScheduledMessages
{
    // The id list of the claim read-back: SQL Server spends one parameter per id
    private const int ClaimedReadBackChunkSize = 500;

    private string outgoingTable => QuotedTableNameFor(DatabaseConstants.OutgoingTable);

    public async Task<IReadOnlyList<Envelope>> LoadOutgoingForScheduledChangesAsync(ScheduledMessageQuery query,
        CancellationToken token)
    {
        var builder = ToCommandBuilder();
        builder.Append($"select {DatabaseConstants.OutgoingFields} from {outgoingTable} where 1 = 1");

        // The scheduled time, group, tenant and saga ids are only in the body, so the caller matches those
        if (query.MessageIds.Length > 0)
        {
            writeMessageIdArrayQueryList(builder, query.MessageIds);
        }

        if (query.MessageType != null)
        {
            builder.Append($" and {DatabaseConstants.MessageType} = ");
            appendOutboxValue(builder, query.MessageType);
        }

        return await fetchOutgoingAsync(builder, token).ConfigureAwait(false);
    }

    public async Task<bool> TryDeleteOutgoingAsync(Guid envelopeId, int ownerId, CancellationToken token)
    {
        var builder = ToCommandBuilder();
        builder.Append($"delete from {outgoingTable} where {DatabaseConstants.OwnerId} = ");
        appendOutboxValue(builder, ownerId);
        writeMessageIdArrayQueryList(builder, [envelopeId]);

        return await executeOutboxChangeAsync(builder, token).ConfigureAwait(false) > 0;
    }

    public async Task<bool> TryReplaceOutgoingAsync(Envelope envelope, int ownerId, CancellationToken token)
    {
        var builder = ToCommandBuilder();
        builder.Append($"update {outgoingTable} set {DatabaseConstants.Body} = ");
        appendOutboxValue(builder, EnvelopeSerializer.Serialize(envelope));
        builder.Append($" where {DatabaseConstants.OwnerId} = ");
        appendOutboxValue(builder, ownerId);
        writeMessageIdArrayQueryList(builder, [envelope.Id]);

        return await executeOutboxChangeAsync(builder, token).ConfigureAwait(false) > 0;
    }

    public async Task<IReadOnlyList<Envelope>> LoadClaimedOutgoingAsync(Envelope[] claimed, int ownerId)
    {
        if (claimed.Length == 0 || HasDisposed) return claimed;

        var list = new List<Envelope>(claimed.Length);
        foreach (var chunk in claimed.Chunk(ClaimedReadBackChunkSize))
        {
            var builder = ToCommandBuilder();
            builder.Append(
                $"select {DatabaseConstants.OutgoingFields} from {outgoingTable} where {DatabaseConstants.OwnerId} = ");
            appendOutboxValue(builder, ownerId);
            writeMessageIdArrayQueryList(builder, chunk.Select(x => x.Id).ToArray());

            list.AddRange(await fetchOutgoingAsync(builder, _cancellation).ConfigureAwait(false));
        }

        return list;
    }

    private async Task<IReadOnlyList<Envelope>> fetchOutgoingAsync(DbCommandBuilder builder, CancellationToken token)
    {
        await using var conn = await DataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        try
        {
            await using var cmd = builder.Compile();
            cmd.Connection = conn;

            var list = new List<Envelope>();
            await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(await DatabasePersistence.ReadOutgoingAsync(reader, token).ConfigureAwait(false));
            }

            return list;
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    private async Task<int> executeOutboxChangeAsync(DbCommandBuilder builder, CancellationToken token)
    {
        await using var conn = await DataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        try
        {
            await using var cmd = builder.Compile();
            cmd.Connection = conn;
            return await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    // GH-4320's rule: let ADO.NET infer the type, so a Guid reaches SQL Server as a uniqueidentifier
    private static void appendOutboxValue(DbCommandBuilder builder, object value)
    {
        var parameter = builder.AddParameter(value);
        builder.Append('@');
        builder.Append(parameter.ParameterName);
    }
}
