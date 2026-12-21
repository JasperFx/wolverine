using System.Data.Common;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Transport;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Util;

namespace Wolverine.Oracle.Util;

/// <summary>
/// Oracle-specific envelope readers. Oracle stores Guids as RAW(16) which returns byte[],
/// not Guid directly. These methods handle the byte[] → Guid conversion that the shared
/// DatabasePersistence readers don't handle.
/// </summary>
internal static class OracleEnvelopeReader
{
    public static Task<Envelope> ReadIncomingAsync(DbDataReader reader, CancellationToken cancellation = default)
    {
        return ReadIncomingAsync(reader, null, cancellation);
    }

    /// <summary>
    ///     GH-6818. A reader for one page of inbox rows: every row it reads shares one <see cref="DestinationUriCache" />
    /// </summary>
    public static Func<DbDataReader, Task<Envelope>> IncomingPageReader(CancellationToken cancellation = default)
    {
        var destinations = new DestinationUriCache();
        return reader => ReadIncomingAsync(reader, destinations, cancellation);
    }

    /// <summary>
    ///     GH-6818. Pass one <see cref="DestinationUriCache" /> for every row of a page, so each distinct destination
    ///     is parsed once per page rather than once per row
    /// </summary>
    public static async Task<Envelope> ReadIncomingAsync(DbDataReader reader, DestinationUriCache? destinations,
        CancellationToken cancellation = default)
    {
        var body = await reader.GetFieldValueAsync<byte[]>(0, cancellation);
        var envelope = body.Length > 0 ? EnvelopeSerializer.Deserialize(body) : new Envelope { Message = new PlaceHolder() };
        envelope.Id = ReadGuid(reader, 1);
        envelope.Status = Enum.Parse<EnvelopeStatus>(await reader.GetFieldValueAsync<string>(2, cancellation));
        envelope.OwnerId = Convert.ToInt32(reader.GetValue(3));
        envelope.MessageType = await reader.GetFieldValueAsync<string>(6, cancellation);

        var rawUri = await reader.GetFieldValueAsync<string>(7, cancellation);
        envelope.Destination = destinations == null ? new Uri(rawUri) : destinations.Resolve(rawUri);

        // GH-6545. The execution_time column is the authority, not the scheduled time serialized in the body. A
        // replayed dead letter is copied into the inbox body and all, with execution_time cleared, and a scheduled
        // time left in its body from the failed run had the recovered message rescheduled instead of run
        envelope.ScheduledTime = await reader.IsDBNullAsync(4, cancellation)
            ? null
            : await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellation);

        envelope.Attempts = Convert.ToInt32(reader.GetValue(5));

        if (!await reader.IsDBNullAsync(8, cancellation))
        {
            envelope.KeepUntil = await reader.GetFieldValueAsync<DateTimeOffset>(8, cancellation);
        }

        return envelope;
    }

    public static async Task<Envelope> ReadOutgoingAsync(DbDataReader reader, CancellationToken cancellation = default)
    {
        var body = await reader.GetFieldValueAsync<byte[]>(0, cancellation);
        var envelope = EnvelopeSerializer.Deserialize(body);
        envelope.OwnerId = Convert.ToInt32(reader.GetValue(2));

        if (!await reader.IsDBNullAsync(4, cancellation))
        {
            envelope.DeliverBy = await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellation);
        }

        envelope.Attempts = Convert.ToInt32(reader.GetValue(5));

        return envelope;
    }

    public static async Task<DeadLetterEnvelope> ReadDeadLetterAsync(DbDataReader reader,
        CancellationToken cancellation = default, ILogger? logger = null)
    {
        var id = ReadGuid(reader, 0);
        var executionTime = await reader.IsDBNullAsync(1, cancellation).ConfigureAwait(false) ? null : await reader.GetFieldValueAsync<DateTimeOffset?>(1, cancellation);

        // Scalars first, body last — a body we cannot deserialize still yields a self-describing row.
        var messageType = await reader.GetFieldValueAsync<string>(3, cancellation);
        // GH-3166: received_at is NULL for any envelope that dead-lettered without a Destination. The
        // shared RDBMS reader was guarded at the time; this Oracle copy was not, so a single
        // destination-less row still aborted the whole Oracle DLQ read.
        var receivedAt = await reader.IsDBNullAsync(4, cancellation) ? string.Empty : await reader.GetFieldValueAsync<string>(4, cancellation);
        var source = await reader.IsDBNullAsync(5, cancellation) ? string.Empty : await reader.GetFieldValueAsync<string>(5, cancellation);
        var exceptionType = await reader.IsDBNullAsync(6, cancellation) ? string.Empty : await reader.GetFieldValueAsync<string>(6, cancellation);
        var exceptionMessage = await reader.IsDBNullAsync(7, cancellation) ? string.Empty : await reader.GetFieldValueAsync<string>(7, cancellation);
        var sentAt = await reader.GetFieldValueAsync<DateTimeOffset>(8, cancellation);

        // Oracle stores bool as NUMBER(1) - read as decimal and convert
        var replayableValue = reader.GetValue(9);
        var replayable = Convert.ToInt32(replayableValue) != 0;

        // Shared with the RDBMS reader so this copy cannot drift back into aborting the whole query on
        // one unreadable body.
        var envelope = await DatabasePersistence
            .ReadDeadLetterBodyAsync(reader, id, messageType, receivedAt, cancellation, logger);

        var deadLetter = new DeadLetterEnvelope(
            id,
            executionTime,
            envelope,
            messageType,
            receivedAt,
            source,
            exceptionType,
            exceptionMessage,
            sentAt,
            replayable
        );

        // GH-5209
        await DatabasePersistence.ReadDeadLetterExtendedFieldsAsync(reader, deadLetter, cancellation);

        return deadLetter;
    }

    public static async Task<Envelope> ReadExternalAsync(DbDataReader reader,
        ExternalMessageTable externalTable,
        CancellationToken cancellation = default)
    {
        var envelope = new Envelope
        {
            Id = await ReadGuidAsync(reader, 0),
            Data = await reader.GetFieldValueAsync<byte[]>(1, cancellation),
            Destination = externalTable.Uri,
            MessageType = externalTable.MessageType?.ToMessageTypeName(),
        };
        if (externalTable.MessageTypeColumnName.IsNotEmpty())
        {
            var messageTypeName = await reader.GetFieldValueAsync<string>(2, cancellation);
            envelope.MessageType = messageTypeName.IsNotEmpty() ? messageTypeName : envelope.MessageType;
        }
        return envelope;
    }

    /// <summary>
    /// Read a Guid from an Oracle RAW(16) column. Oracle returns byte[] for RAW columns.
    /// </summary>
    internal static Guid ReadGuid(DbDataReader reader, int ordinal)
    {
        var value = reader.GetValue(ordinal);
        if (value is Guid g) return g;
        if (value is byte[] bytes) return new Guid(bytes);
        throw new InvalidCastException($"Cannot convert {value?.GetType().Name ?? "null"} to Guid at ordinal {ordinal}");
    }

    /// <summary>
    /// Async version: Read a Guid from an Oracle RAW(16) column.
    /// </summary>
    internal static async Task<Guid> ReadGuidAsync(DbDataReader reader, int ordinal, CancellationToken cancellation = default)
    {
        var value = await reader.GetFieldValueAsync<object>(ordinal, cancellation);
        if (value is Guid g) return g;
        if (value is byte[] bytes) return new Guid(bytes);
        throw new InvalidCastException($"Cannot convert {value?.GetType().Name ?? "null"} to Guid at ordinal {ordinal}");
    }
}
