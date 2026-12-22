using System.Data.Common;
using System.Globalization;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;
using Weasel.Core;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;
using DbCommandBuilder = Weasel.Core.DbCommandBuilder;

namespace Wolverine.RDBMS;

public static class DatabasePersistence
{
    /// <summary>
    ///     GH-5073. The order an inbox recovery claim updates its candidate rows in.
    /// </summary>
    /// <remarks>
    ///     A claim updates its page one row at a time inside one transaction, so every row it wins stays
    ///     locked until the page commits. Two claims over the same rows in different orders then wait on each
    ///     other: the review of GH-5073 deadlocked PostgreSQL, SQL Server and MySQL that way on most attempts.
    ///     The page query has no ORDER BY, so nothing promises two recovery commands load a page in the same
    ///     order. Claiming in one total order makes every claimer take its locks in the same sequence, and the
    ///     loser simply waits for the winner's commit and then finds the rows already owned.
    /// </remarks>
    internal static IReadOnlyList<Envelope> InClaimOrder(IReadOnlyList<Envelope> candidates)
    {
        return candidates
            .OrderBy(x => x.Id)
            .ThenBy(x => x.Destination?.ToString(), StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    ///     Mirror onto the in-memory envelopes what a scheduled-message promotion just did to their rows,
    ///     before they are handed to <see cref="IWolverineRuntime.EnqueueDirectlyAsync" />.
    /// </summary>
    /// <remarks>
    ///     <para>GH-2576 is the <c>Store</c> half: without it an ancillary store's scheduled message wakes up
    ///     with a null store and its mark-as-handled SQL goes to the main store, leaving the row Incoming.</para>
    ///
    ///     <para>GH-4673 is the status half, and it fails the same way for a different reason. The promotion
    ///     UPDATE sets the row to <c>Incoming</c> owned by this node, but the envelope was READ while it was
    ///     still <c>Scheduled</c>, so its in-memory <c>Status</c> still said so. That is not cosmetic:
    ///     <c>Envelope.IsScheduledForLater</c> answers true on status ALONE — "if it's been scheduled and
    ///     persisted, it has to be scheduled", regardless of the clock — so when the envelope reached a
    ///     bridged or non-local listener, <c>MarkReceived</c> re-asserted <c>Scheduled</c> and
    ///     <c>DurableReceiver.receiveOneAsync</c> then declined to execute it, silently, because it only
    ///     enqueues an envelope whose status is <c>Incoming</c>.</para>
    ///
    ///     <para>The row was left <c>Incoming</c> under a LIVE owner, which no recovery path can reclaim:
    ///     inbox recovery only takes <c>owner_id = 0</c>, and the orphan sweep only releases nodes proven
    ///     dead. So the message was wedged for the life of the process with nothing logged.</para>
    ///
    ///     <para>Stamping both here keeps the five database stores from drifting; each previously carried
    ///     its own copy of the <c>Store</c> loop.</para>
    /// </remarks>
    public static void MarkPromotedFromScheduled(IReadOnlyList<Envelope> envelopes, IMessageStore store,
        int ownerId)
    {
        foreach (var envelope in envelopes)
        {
            envelope.Store = store;
            envelope.Status = EnvelopeStatus.Incoming;
            envelope.OwnerId = ownerId;
        }
    }

    /// <summary>
    ///     GH-6190. The envelopes a scheduled-message poll read whose rows its promotion actually claimed. The poll
    ///     reads the due rows without locking them and promotes them in a separate statement, so a row cancelled
    ///     (deleted) or rescheduled (moved later) in between is not promoted, and must not run either.
    ///     <paramref name="claimed" /> are the (id, received_at) pairs the promotion reported back.
    /// </summary>
    public static IReadOnlyList<Envelope> ClaimedByPromotion(IReadOnlyList<Envelope> envelopes,
        IEnumerable<(Guid Id, string ReceivedAt)> claimed)
    {
        var rows = claimed.ToHashSet();
        if (rows.Count == envelopes.Count) return envelopes;

        return envelopes.Where(x => rows.Contains((x.Id, x.Destination!.ToString()))).ToList();
    }

    /// <summary>
    ///     GH-6190. Reads the (id, received_at) pairs a promotion statement returned.
    /// </summary>
    public static async Task<List<(Guid Id, string ReceivedAt)>> ReadClaimedRowsAsync(DbCommand command,
        CancellationToken cancellation)
    {
        var claimed = new List<(Guid Id, string ReceivedAt)>();
        await using var reader = await command.ExecuteReaderAsync(cancellation);
        while (await reader.ReadAsync(cancellation))
        {
            claimed.Add((await reader.GetFieldValueAsync<Guid>(0, cancellation),
                await reader.GetFieldValueAsync<string>(1, cancellation)));
        }

        return claimed;
    }

    public static DbCommand BuildOutgoingStorageCommand(Envelope envelope, int ownerId,
        IMessageDatabase database)
    {
        var builder = database.ToCommandBuilder();

        var owner = builder.AddNamedParameter("owner", ownerId);
        ConfigureOutgoingCommand(database, builder, envelope, owner);
        return builder.Compile();
    }

    public static DbCommand BuildOutgoingStorageCommand(Envelope[] envelopes, int ownerId,
        IMessageDatabase database)
    {
        var builder = database.ToCommandBuilder();

        var owner = builder.AddNamedParameter("owner", ownerId);

        foreach (var envelope in envelopes) ConfigureOutgoingCommand(database, builder, envelope, owner);

        return builder.Compile();
    }

    /// <summary>
    /// GH-4320. Register a parameter and write its placeholder, WITHOUT touching parameter typing.
    ///
    /// <para>
    /// Deliberately <c>AddParameter(value)</c> with no dbType, exactly as the original code did:
    /// that path never calls <c>SetParameterType</c>, so ADO.NET infers the type from the value.
    /// The first attempt at this optimization (#4356, reverted in #4358) used Weasel's
    /// <c>AppendParameter</c> helpers instead, which resolve to typed overloads that DO set an
    /// explicit provider type -- and through the generic DbCommandBuilder a Guid then reached SQL
    /// Server as <c>sql_variant</c> against a <c>uniqueidentifier</c> column. The saving here is
    /// the per-envelope List + LINQ + string.Join, nothing more.
    /// </para>
    /// </summary>
    private static void appendValue(DbCommandBuilder builder, object? value)
    {
        var parameter = builder.AddParameter(value);
        builder.Append('@');
        builder.Append(parameter.ParameterName);
    }

    private static void ConfigureOutgoingCommand(IMessageDatabase settings, DbCommandBuilder builder, Envelope envelope,
        DbParameter owner)
    {
        builder.Append(
            $"insert into {settings.TableNameFor(DatabaseConstants.OutgoingTable)} ({DatabaseConstants.OutgoingFields}) values ");
        appendOutgoingRow(builder, envelope, owner);
        builder.Append(';');
    }

    // The parenthesized values of one outbox row, in the order of DatabaseConstants.OutgoingFields
    private static void appendOutgoingRow(DbCommandBuilder builder, Envelope envelope, DbParameter owner)
    {
        builder.Append('(');
        appendValue(builder, EnvelopeSerializer.Serialize(envelope));
        builder.Append(", ");
        appendValue(builder, envelope.Id);
        builder.Append($", @{owner.ParameterName}, ");
        appendValue(builder, envelope.Destination!.ToString());
        builder.Append(", ");
        appendValue(builder, envelope.DeliverBy);
        builder.Append(", ");
        appendValue(builder, envelope.Attempts);
        builder.Append(", ");
        appendValue(builder, envelope.MessageType);
        builder.Append(')');
    }

    public static DbCommand BuildIncomingStorageCommand(IEnumerable<Envelope> envelopes,
        IMessageDatabase database)
    {
        var builder = database.ToCommandBuilder();

        foreach (var envelope in envelopes) BuildIncomingStorageCommand(database, builder, envelope);

        return builder.Compile();
    }

    public static void BuildIncomingStorageCommand(IMessageDatabase settings, DbCommandBuilder builder,
        Envelope envelope)
    {
        builder.Append(
            $@"insert into {settings.TableNameFor(DatabaseConstants.IncomingTable)}({DatabaseConstants.IncomingFields}) values ");
        appendIncomingRow(builder, envelope);
        builder.Append(';');
    }

    /// <summary>
    ///     GH-6817. The batched inbox insert as ONE statement with a row per envelope, rather than one statement per
    ///     envelope. Microsoft.Data.Sqlite binds every parameter of a command against every statement in it, so
    ///     the statement-per-envelope form costs (envelopes x parameters) lookups, each of which allocates: about
    ///     200 KB per message in a batch of 100. One statement binds each parameter once
    /// </summary>
    internal static DbCommand BuildMultiRowIncomingStorageCommand(IReadOnlyList<Envelope> envelopes,
        IMessageDatabase database)
    {
        var builder = database.ToCommandBuilder();
        builder.Append(
            $@"insert into {database.TableNameFor(DatabaseConstants.IncomingTable)}({DatabaseConstants.IncomingFields}) values ");

        for (var i = 0; i < envelopes.Count; i++)
        {
            if (i > 0) builder.Append(", ");
            appendIncomingRow(builder, envelopes[i]);
        }

        builder.Append(';');
        return builder.Compile();
    }

    /// <summary>
    ///     GH-6817. The outgoing twin of <see cref="BuildMultiRowIncomingStorageCommand" />
    /// </summary>
    internal static DbCommand BuildMultiRowOutgoingStorageCommand(IReadOnlyList<Envelope> envelopes, int ownerId,
        IMessageDatabase database)
    {
        var builder = database.ToCommandBuilder();
        var owner = builder.AddNamedParameter("owner", ownerId);

        builder.Append(
            $"insert into {database.TableNameFor(DatabaseConstants.OutgoingTable)} ({DatabaseConstants.OutgoingFields}) values ");

        for (var i = 0; i < envelopes.Count; i++)
        {
            if (i > 0) builder.Append(", ");
            appendOutgoingRow(builder, envelopes[i], owner);
        }

        builder.Append(';');
        return builder.Compile();
    }

    // The parenthesized values of one inbox row, in the order of DatabaseConstants.IncomingFields
    private static void appendIncomingRow(DbCommandBuilder builder, Envelope envelope)
    {
        // Don't store any data if the envelope is already marked as handled
        var data = envelope.Status == EnvelopeStatus.Handled ? [] : EnvelopeSerializer.Serialize(envelope);

        builder.Append('(');
        appendValue(builder, data);
        builder.Append(", ");
        appendValue(builder, envelope.Id);
        builder.Append(", ");
        appendValue(builder, envelope.Status.ToString());
        builder.Append(", ");
        appendValue(builder, envelope.OwnerId);
        builder.Append(", ");
        appendValue(builder, envelope.ScheduledTime);
        builder.Append(", ");
        appendValue(builder, envelope.Attempts);
        builder.Append(", ");
        appendValue(builder, envelope.MessageType);
        builder.Append(", ");
        appendValue(builder, envelope.Destination?.ToString());
        builder.Append(", ");
        appendValue(builder, envelope.KeepUntil);
        builder.Append(", ");
        appendValue(builder, DatabaseConstants.StorableGroupId(envelope));
        builder.Append(')');
    }

    public static Task<Envelope> ReadIncomingAsync(DbDataReader reader, CancellationToken cancellation = default)
    {
        return ReadIncomingAsync(reader, null, cancellation);
    }

    /// <summary>
    ///     GH-6818. A reader for one page of inbox rows: every row it reads shares one <see cref="DestinationUriCache" />.
    ///     Take a new one for each page
    /// </summary>
    internal static Func<DbDataReader, Task<Envelope>> IncomingPageReader(CancellationToken cancellation = default)
    {
        var destinations = new DestinationUriCache();
        return reader => ReadIncomingAsync(reader, destinations, cancellation);
    }

    /// <summary>
    ///     GH-6818. Reads one inbox row. Pass one <see cref="DestinationUriCache" /> for every row of a page, so each
    ///     distinct destination is parsed into a <see cref="Uri" /> once per page rather than once per row
    /// </summary>
    internal static async Task<Envelope> ReadIncomingAsync(DbDataReader reader, DestinationUriCache? destinations,
        CancellationToken cancellation = default)
    {
        var body = await reader.GetFieldValueAsync<byte[]>(0, cancellation);
        var envelope = body.Length > 0 ? EnvelopeSerializer.Deserialize(body) : new Envelope{Message = new PlaceHolder()};
        envelope.Id = await reader.GetFieldValueAsync<Guid>(1, cancellation);
        envelope.Status = Enum.Parse<EnvelopeStatus>(await reader.GetFieldValueAsync<string>(2, cancellation));
        envelope.OwnerId = await reader.GetFieldValueAsync<int>(3, cancellation);
        envelope.MessageType = await reader.GetFieldValueAsync<string>(6, cancellation);

        var rawUri = await reader.GetFieldValueAsync<string>(7, cancellation);
        envelope.Destination = destinations == null ? new Uri(rawUri) : destinations.Resolve(rawUri);

        // GH-6545. The execution_time column is the authority, not the scheduled time serialized in the body. A
        // replayed dead letter is copied into the inbox body and all, with execution_time cleared, and a scheduled
        // time left in its body from the failed run had the recovered message rescheduled instead of run
        envelope.ScheduledTime = await reader.IsDBNullAsync(4, cancellation)
            ? null
            : await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellation);

        envelope.Attempts = await reader.GetFieldValueAsync<int>(5, cancellation);

        if (!await reader.IsDBNullAsync(8, cancellation))
        {
            envelope.KeepUntil = await reader.GetFieldValueAsync<DateTimeOffset>(8, cancellation);
        }

        return envelope;
    }

    public static async Task<DeadLetterEnvelope> ReadDeadLetterAsync(DbDataReader reader,
        CancellationToken cancellation = default, ILogger? logger = null)
    {
        var id = await reader.GetFieldValueAsync<Guid>(0, cancellation);
        // GH-6016: read the timestamps tolerantly. MySQL keeps them as datetime, which MySqlConnector hands back as
        // DateTime and refuses to cast to DateTimeOffset?
        var executionTime = await ReadNullableTimestampAsync(reader, 1, cancellation).ConfigureAwait(false);

        // Read every scalar column BEFORE deserializing the body, so that a body we cannot read still
        // yields a row describing itself. See the placeholder note below.
        var messageType = await reader.GetFieldValueAsync<string>(3, cancellation);
        // GH-3166: received_at is written as envelope.Destination?.ToString() (DatabasePersistence's dead
        // letter insert), so it is NULL for any envelope that dead-lettered without a destination (e.g. a
        // locally-published message that failed before routing). Guard the read the same way `source` is —
        // an unguarded GetFieldValueAsync<string> throws on DBNull, which previously poisoned the whole
        // DLQ "Query Messages" fetch and surfaced as "No messages loaded".
        var receivedAt = await reader.IsDBNullAsync(4, cancellation) ? string.Empty : await reader.GetFieldValueAsync<string>(4, cancellation);
        var source = await reader.IsDBNullAsync(5, cancellation) ? string.Empty : await reader.GetFieldValueAsync<string>(5, cancellation);
        var exceptionType = await reader.IsDBNullAsync(6, cancellation) ? string.Empty : await reader.GetFieldValueAsync<string>(6, cancellation);
        var exceptionMessage = await reader.IsDBNullAsync(7, cancellation) ? string.Empty : await reader.GetFieldValueAsync<string>(7, cancellation);
        var sentAt = await ReadNullableTimestampAsync(reader, 8, cancellation) ?? default;
        var replayable = await reader.GetFieldValueAsync<bool>(9, cancellation);

        var envelope = await ReadDeadLetterBodyAsync(reader, id, messageType, receivedAt, cancellation, logger);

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

        await ReadDeadLetterExtendedFieldsAsync(reader, deadLetter, cancellation);

        return deadLetter;
    }

    /// <summary>
    /// GH-5557. The widest saga id the dead letter tables' <see cref="DatabaseConstants.SagaId"/> column holds
    /// </summary>
    public const int MaxDeadLetterSagaIdLength = 500;

    /// <summary>
    /// GH-5557. The saga id to record for a dead letter. A saga id wider than the column is left out rather than
    /// truncated (a truncated id could match another saga), so the dead letter itself is never refused for it
    /// </summary>
    public static string? DeadLetterSagaId(Envelope envelope)
    {
        var sagaId = envelope.SagaId;
        return sagaId is { Length: > 0 and <= MaxDeadLetterSagaIdLength } ? sagaId : null;
    }

    /// <summary>
    /// GH-5209. Reads <see cref="DatabaseConstants.DeadLetterExtendedFields"/> when the query selected them
    /// right after <see cref="DatabaseConstants.DeadLetterFields"/>, as <see cref="DatabaseConstants.DeadLetterQueryFields"/>
    /// does. A reader over only the original fields is left alone.
    /// </summary>
    public static async Task ReadDeadLetterExtendedFieldsAsync(DbDataReader reader, DeadLetterEnvelope deadLetter,
        CancellationToken cancellation)
    {
        const int start = 10;
        if (reader.FieldCount < start + 9 ||
            !reader.GetName(start).Equals(DatabaseConstants.FailureGroup, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        deadLetter.FailureGroup = await readNullableStringAsync(reader, start, cancellation);
        deadLetter.FailureTitle = await readNullableStringAsync(reader, start + 1, cancellation);
        deadLetter.FailedAt = await ReadNullableTimestampAsync(reader, start + 2, cancellation);
        deadLetter.FirstFailedAt = await ReadNullableTimestampAsync(reader, start + 3, cancellation);
        deadLetter.ReplayCount = await reader.IsDBNullAsync(start + 4, cancellation)
            ? 0
            : Convert.ToInt32(reader.GetValue(start + 4));
        deadLetter.LastReplayedAt = await ReadNullableTimestampAsync(reader, start + 5, cancellation);
        deadLetter.ArchivedAt = await ReadNullableTimestampAsync(reader, start + 6, cancellation);
        deadLetter.SagaId = await readNullableStringAsync(reader, start + 7, cancellation);
        deadLetter.Tag = await readNullableStringAsync(reader, start + 8, cancellation);
    }

    private static async Task<string?> readNullableStringAsync(DbDataReader reader, int ordinal,
        CancellationToken cancellation)
    {
        return await reader.IsDBNullAsync(ordinal, cancellation)
            ? null
            : await reader.GetFieldValueAsync<string>(ordinal, cancellation);
    }

    internal static async Task<DateTimeOffset?> ReadNullableTimestampAsync(DbDataReader reader, int ordinal,
        CancellationToken cancellation)
    {
        if (await reader.IsDBNullAsync(ordinal, cancellation)) return null;

        try
        {
            return await reader.GetFieldValueAsync<DateTimeOffset>(ordinal, cancellation);
        }
        catch (InvalidCastException)
        {
            return reader.GetValue(ordinal) switch
            {
                DateTimeOffset offset => offset,
                DateTime time => new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)),
                var other => DateTimeOffset.Parse(Convert.ToString(other, System.Globalization.CultureInfo.InvariantCulture)!,
                    System.Globalization.CultureInfo.InvariantCulture)
            };
        }
    }

    /// <summary>
    ///     GH-6806. Read <c>select min(timestamp)</c> for <see cref="Wolverine.Logging.PersistedCounts.OldestOutgoing" />.
    ///     <c>min()</c> always returns one row; an empty outbox yields <see cref="DBNull" />.
    /// </summary>
    /// <remarks>
    ///     Ask the reader for <see cref="DateTimeOffset" /> rather than taking <c>ExecuteScalar</c>'s default
    ///     CLR type. Npgsql materialises <c>timestamptz</c> as <see cref="DateTime" /> by default, and as
    ///     <c>NodaTime.Instant</c> once the NodaTime plugin is registered — a type this assembly must not
    ///     take a dependency on. SQL Server <c>datetime2</c> cannot be read as <see cref="DateTimeOffset" />,
    ///     so that case falls back to the provider's native <see cref="DateTime" /> / TEXT forms.
    ///     A value with no offset is UTC: assuming local silently shifts the head by the machine's offset
    ///     (GH-3645, GH-4588).
    /// </remarks>
    internal static async Task<DateTimeOffset?> ReadOldestOutgoingTimestampAsync(DbDataReader reader,
        CancellationToken cancellation = default)
    {
        if (!await reader.ReadAsync(cancellation) || await reader.IsDBNullAsync(0, cancellation))
        {
            return null;
        }

        try
        {
            return (await reader.GetFieldValueAsync<DateTimeOffset>(0, cancellation)).ToUniversalTime();
        }
        catch (InvalidCastException)
        {
            return reader.GetValue(0) switch
            {
                DateTimeOffset value => value.ToUniversalTime(),

                // SQL Server datetime2 and MySQL DATETIME: Kind is Unspecified for these columns
                DateTime value => new DateTimeOffset(
                    value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value,
                    TimeSpan.Zero).ToUniversalTime(),

                // SQLite stores the column as TEXT, e.g. "2026-09-23 19:26:15"
                string value when DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) => parsed,

                _ => null
            };
        }
    }

    // GH-3166 hardened the per-column reads; this hardens the body itself. A single unreadable `body`
    // — a row written by something other than EnvelopeSerializer (hand-seeded raw JSON is the observed
    // case), or one serialized by an incompatible Wolverine version — used to throw straight out of the
    // per-row read and abort the enclosing DeadLetterEnvelopeQuery for the WHOLE database. The console
    // then showed "No dead letter queue entries found", hiding every other, perfectly readable dead
    // letter in that store. One bad row must cost you that row, not the queue.
    // Public so the Oracle reader — which has to duplicate the surrounding column reads for RAW(16) Guids
    // and NUMBER(1) bools — shares this guard rather than re-growing its own copy of the bug.
    public static async Task<Envelope> ReadDeadLetterBodyAsync(DbDataReader reader, Guid id, string messageType,
        string receivedAt, CancellationToken cancellation, ILogger? logger = null)
    {
        try
        {
            if (await reader.IsDBNullAsync(2, cancellation))
            {
                return BuildUnreadableDeadLetterEnvelope(id, messageType, receivedAt);
            }

            var body = await reader.GetFieldValueAsync<byte[]>(2, cancellation);

            // GH-5719. A zero-length body is Wolverine's own "could not serialize this dead letter" marker, written
            // by ConfigureDeadLetterCommands when EnvelopeSerializer refused the envelope (no Message and no Data).
            // That failure was already logged once, on the write. Reading the row back is expected, not a second
            // failure, so it gets the placeholder quietly instead of an Error on every read of the queue.
            if (body.Length == 0)
            {
                return BuildUnreadableDeadLetterEnvelope(id, messageType, receivedAt);
            }

            return EnvelopeSerializer.Deserialize(body);
        }
        catch (Exception e)
        {
            logger?.LogError(e,
                "Unable to deserialize the stored body of dead letter envelope {Id} of message type {MessageType}. Returning a placeholder so the rest of the dead letter queue stays readable",
                id, messageType);

            return BuildUnreadableDeadLetterEnvelope(id, messageType, receivedAt);
        }
    }

    private static Envelope BuildUnreadableDeadLetterEnvelope(Guid id, string messageType, string receivedAt)
    {
        var envelope = new Envelope
        {
            Id = id,
            MessageType = messageType,
            Message = new PlaceHolder()
        };

        // received_at IS the destination Uri string (see the GH-3166 note above), so we can usually still
        // tell the operator which endpoint the poison row belongs to.
        if (receivedAt.IsNotEmpty() && Uri.TryCreate(receivedAt, UriKind.Absolute, out var destination))
        {
            envelope.Destination = destination;
        }

        return envelope;
    }

    /// <summary>
    /// GH-5139. The received_at of a dead letter: its destination, or <see cref="DatabaseConstants.UnknownReceivedAt"/>
    /// when it has none (a locally published message that failed before routing, GH-3166). received_at is part of the
    /// primary key under MessageIdentity.IdAndDestination, and NOT NULL on SQL Server either way, so a
    /// NULL here refused the dead letter
    /// </summary>
    public static string DeadLetterReceivedAt(Envelope envelope)
    {
        return envelope.Destination?.ToString() ?? DatabaseConstants.UnknownReceivedAt;
    }

    public static void ConfigureDeadLetterCommands(DurabilitySettings durability, Envelope envelope,
        Exception? exception, DbCommandBuilder builder,
        IMessageDatabase wolverineDatabase)
    {
        // GH-5209. Fingerprint before serializing, so the failure-group header travels inside the stored envelope
        var fingerprint = DeadLetterFingerprinting.Apply(durability.DeadLetterFingerprinter, envelope, exception);

        byte[] data = [];
        try
        {
            data = EnvelopeSerializer.Serialize(envelope);
        }
        catch (WolverineSerializationException e)
        {
            // GH-5719. The dead letter is still recorded, just without a body, and reads back as a placeholder
            wolverineDatabase.Logger.LogError(e,
                "Error trying to serialize dead letter envelope {Id} of message type {MessageType}. The dead letter is still recorded, with an empty body",
                envelope.Id, envelope.MessageType);
        }

        var id = builder.AddParameter(envelope.Id);
        var now = builder.AddParameter(durability.Clock.GetUtcNow());

        var values = new List<string>
        {
            "@" + id.ParameterName,
            "@" + builder.AddParameter(envelope.ScheduledTime).ParameterName,
            "@" + builder.AddParameter(data).ParameterName,
            "@" + builder.AddParameter(envelope.MessageType ?? "unknown").ParameterName,
            "@" + builder.AddParameter(DeadLetterReceivedAt(envelope)).ParameterName,
            "@" + builder.AddParameter(envelope.Source ?? "unknown").ParameterName,
            "@" + builder.AddParameter(exception.DeadLetterExceptionType()).ParameterName,
            "@" + builder.AddParameter(exception.DeadLetterExceptionMessage()).ParameterName,
            "@" + builder.AddParameter(envelope.SentAt.ToUniversalTime()).ParameterName,
            "@" + builder.AddParameter(false).ParameterName,
            "@" + builder.AddParameter(fingerprint.Group).ParameterName,
            "@" + builder.AddParameter(fingerprint.Title).ParameterName,
            "@" + now.ParameterName,
            "@" + builder.AddParameter(DeadLetterSagaId(envelope)).ParameterName,
            "@" + builder.AddParameter(DeadLetterQueueConstants.DeadLetterTagOf(envelope)).ParameterName
        };

        // GH-5209. A message that was replayed out of dead letter storage and failed again picks its replay
        // history back up from the history table the replay wrote
        var history = wolverineDatabase.TableNameFor(DatabaseConstants.DeadLetterHistoryTable);
        string historyOf(string column) =>
            $"(select h.{column} from {history} h where h.{DatabaseConstants.Id} = @{id.ParameterName})";

        values.Add($"coalesce({historyOf(DatabaseConstants.FirstFailedAt)}, @{now.ParameterName})");
        values.Add($"coalesce({historyOf(DatabaseConstants.ReplayCount)}, 0)");
        values.Add(historyOf(DatabaseConstants.LastReplayedAt));

        var deadLetterFields =
            $"{DatabaseConstants.DeadLetterFields}, {DatabaseConstants.FailureGroup}, {DatabaseConstants.FailureTitle}, {DatabaseConstants.FailedAt}, {DatabaseConstants.SagaId}, {DatabaseConstants.Tag}, {DatabaseConstants.FirstFailedAt}, {DatabaseConstants.ReplayCount}, {DatabaseConstants.LastReplayedAt}";
        if (durability.DeadLetterQueueExpirationEnabled)
        {
            // If there is a deliver by, use that
            var expiration = envelope.DeliverBy.HasValue 
                ? builder.AddParameter(envelope.DeliverBy.Value)
                : builder.AddParameter(durability.Clock.GetUtcNow().Add(durability.DeadLetterQueueExpiration));
            
            values.Add("@" + expiration.ParameterName);
            deadLetterFields += ", " + DatabaseConstants.Expires;
        }

        builder.Append(
            $"insert into {wolverineDatabase.TableNameFor(DatabaseConstants.DeadLetterTable)} ({deadLetterFields}) values ({values.Join(", ")});");
    }

    /// <summary>
    /// GH-5209. The grouping key columns of a grouped dead letter summary. Rows recorded before failure
    /// fingerprinting have no failure group, and are grouped by exception type
    /// </summary>
    public static string DeadLetterGroupingColumns(DeadLetterGrouping grouping)
    {
        return grouping switch
        {
            DeadLetterGrouping.FailureGroup =>
                $"{DatabaseConstants.FailureGroup}, case when {DatabaseConstants.FailureGroup} is null then {DatabaseConstants.ExceptionType} end",
            DeadLetterGrouping.MessageType => DatabaseConstants.MessageType,
            DeadLetterGrouping.Endpoint => DatabaseConstants.ReceivedAt,
            DeadLetterGrouping.ExceptionType => DatabaseConstants.ExceptionType,
            _ => throw new ArgumentOutOfRangeException(nameof(grouping))
        };
    }

    /// <summary>
    /// GH-5209. How many columns <see cref="DeadLetterGroupingColumns"/> selects
    /// </summary>
    public static int DeadLetterGroupingColumnCount(DeadLetterGrouping grouping) =>
        grouping == DeadLetterGrouping.FailureGroup ? 2 : 1;

    /// <summary>
    /// GH-5209. The aggregates of a grouped dead letter summary, selected after the grouping columns and read in
    /// this order by <see cref="ReadDeadLetterGroupSummaryAsync"/>
    /// </summary>
    public static readonly string DeadLetterSummaryAggregates =
        $"max({DatabaseConstants.ExceptionType}), max({DatabaseConstants.FailureTitle}), count(*), " +
        $"min(coalesce({DatabaseConstants.FirstFailedAt}, {DatabaseConstants.FailedAt}, {DatabaseConstants.SentAt})), " +
        $"max(coalesce({DatabaseConstants.FailedAt}, {DatabaseConstants.SentAt}))";

    /// <summary>
    /// GH-5209. Reads one row of a grouped dead letter summary
    /// </summary>
    public static async Task<DeadLetterGroupSummary> ReadDeadLetterGroupSummaryAsync(DbDataReader reader,
        int offset, string serviceName, DeadLetterGrouping grouping, string? key, Uri database, CancellationToken token)
    {
        var exceptionType = await reader.IsDBNullAsync(offset, token)
            ? null
            : Convert.ToString(reader.GetValue(offset));
        var title = await reader.IsDBNullAsync(offset + 1, token)
            ? null
            : Convert.ToString(reader.GetValue(offset + 1));
        var count = Convert.ToInt32(reader.GetValue(offset + 2));

        var first = await ReadNullableTimestampAsync(reader, offset + 3, token);
        var last = await ReadNullableTimestampAsync(reader, offset + 4, token);

        var predates = grouping == DeadLetterGrouping.FailureGroup && key.IsEmpty();
        if (predates)
        {
            key = DeadLetterFingerprint.UnfingerprintedGroupFor(exceptionType);
            title = DeadLetterFingerprint.UnfingerprintedTitleFor(exceptionType);
        }
        else if (grouping == DeadLetterGrouping.Endpoint && key.IsEmpty())
        {
            key = UnknownReceivedAt;
        }

        return new DeadLetterGroupSummary(serviceName, database, grouping, key ?? string.Empty, count)
        {
            Title = grouping == DeadLetterGrouping.FailureGroup ? title ?? key : null,
            ExceptionType = grouping is DeadLetterGrouping.FailureGroup or DeadLetterGrouping.ExceptionType
                ? exceptionType
                : null,
            PredatesFingerprinting = predates,
            FirstFailedAt = first,
            LastFailedAt = last
        };
    }

    // GH-3166's sentinel for dead letters without a destination
    internal const string UnknownReceivedAt = "unknown://none";

    public static async Task<Envelope> ReadOutgoingAsync(DbDataReader reader, CancellationToken cancellation = default)
    {
        var body = await reader.GetFieldValueAsync<byte[]>(0, cancellation);
        var envelope = EnvelopeSerializer.Deserialize(body);
        envelope.OwnerId = await reader.GetFieldValueAsync<int>(2, cancellation);

        if (!await reader.IsDBNullAsync(4, cancellation))
        {
            envelope.DeliverBy = await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellation);
        }

        envelope.Attempts = await reader.GetFieldValueAsync<int>(5, cancellation);

        return envelope;
    }
}