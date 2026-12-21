using System.Collections.Frozen;
using System.Globalization;
using System.Xml;

namespace Wolverine.Runtime.Serialization;

public static class EnvelopeSerializer
{
    /// <summary>
    ///     The header keys that <see cref="ReadDataElement" /> promotes straight back into a typed
    ///     <see cref="Envelope" /> property instead of leaving in <see cref="Envelope.Headers" />.
    ///     These are skipped when the loose <see cref="Envelope.Headers" /> are written to the wire
    ///     format so that a reserved key sitting in <c>Headers</c> — put there by a custom
    ///     <c>IEnvelopeMapper</c> copying raw broker headers, or by user code — can never overwrite
    ///     the authoritative typed property on the next read. See GH-3408.
    ///     Note that this deliberately does NOT include every constant on <see cref="EnvelopeConstants" />:
    ///     <c>causation-id</c> is intentionally carried in <c>Headers</c> (see <c>DeliveryOptions</c>) and
    ///     is never promoted by the reader, so it must keep round-tripping as an ordinary header.
    /// </summary>
    internal static readonly FrozenSet<string> ReservedHeaderKeys = new[]
    {
        EnvelopeConstants.SourceKey,
        EnvelopeConstants.MessageTypeKey,
        EnvelopeConstants.ReplyUriKey,
        EnvelopeConstants.ContentTypeKey,
        EnvelopeConstants.CorrelationIdKey,
        EnvelopeConstants.SagaIdKey,
        EnvelopeConstants.ConversationIdKey,
        EnvelopeConstants.DestinationKey,
        EnvelopeConstants.AcceptedContentTypesKey,
        EnvelopeConstants.IdKey,
        EnvelopeConstants.ParentIdKey,
        EnvelopeConstants.GroupIdKey,
        EnvelopeConstants.DeduplicationIdKey,
        EnvelopeConstants.ReplyRequestedKey,
        EnvelopeConstants.AckRequestedKey,
        EnvelopeConstants.IsResponseKey,
        EnvelopeConstants.ExecutionTimeKey,
        EnvelopeConstants.KeepUntilKey,
        EnvelopeConstants.AttemptsKey,
        EnvelopeConstants.DeliverByKey,
        EnvelopeConstants.TenantIdKey,
        EnvelopeConstants.TopicNameKey,
        EnvelopeConstants.UserNameKey,
        EnvelopeConstants.PartitionKey
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Caps applied to inbound envelopes during deserialization. Defaults to
    /// <see cref="EnvelopeReaderLimits.Default"/>. Wolverine publishes the
    /// configured <see cref="WolverineOptions"/> values into this property
    /// at host startup. The slot is process-global; when several Wolverine
    /// hosts run in the same process, the last one to start determines the
    /// active limits.
    /// </summary>
    public static EnvelopeReaderLimits Limits { get; set; } = EnvelopeReaderLimits.Default;

    public static void ReadDataElement(Envelope env, string key, string value)
    {
        try
        {
            switch (key)
            {
                case EnvelopeConstants.SourceKey:
                    env.Source = value;
                    break;

                case EnvelopeConstants.MessageTypeKey:
                    env.MessageType = value;
                    break;

                case EnvelopeConstants.ReplyUriKey:
                    env.ReplyUri = new Uri(value);
                    break;

                case EnvelopeConstants.ContentTypeKey:
                    env.ContentType = value;
                    break;

                case EnvelopeConstants.CorrelationIdKey:
                    env.CorrelationId = value;
                    break;

                case EnvelopeConstants.SagaIdKey:
                    env.SagaId = value;
                    break;

                case EnvelopeConstants.ConversationIdKey:
                    if (Guid.TryParse(value, out var cid))
                    {
                        env.ConversationId = cid;
                    }

                    break;

                case EnvelopeConstants.DestinationKey:
                    env.Destination = new Uri(value);
                    break;

                case EnvelopeConstants.AcceptedContentTypesKey:
                    // GH-4323: virtually always the default — reuse the shared array
                    env.AcceptedContentTypes = value == EnvelopeConstants.JsonContentType
                        ? Envelope.DefaultAcceptedContentTypes
                        : value.Split(',');
                    break;

                case EnvelopeConstants.IdKey:
                    if (Guid.TryParse(value, out var id))
                    {
                        env.Id = id;
                    }

                    break;

                case EnvelopeConstants.ParentIdKey:
                    env.ParentId = value;
                    break;

                case EnvelopeConstants.GroupIdKey:
                    env.GroupId = value;
                    break;

                case EnvelopeConstants.DeduplicationIdKey:
                    env.DeduplicationId = value;
                    break;

                case EnvelopeConstants.ReplyRequestedKey:
                    env.ReplyRequested = value;
                    break;

                case EnvelopeConstants.AckRequestedKey:
                    env.AckRequested = value.Equals("true", StringComparison.OrdinalIgnoreCase);
                    break;

                case EnvelopeConstants.IsResponseKey:
                    env.IsResponse = value.Equals("true", StringComparison.OrdinalIgnoreCase);
                    break;

                case EnvelopeConstants.ExecutionTimeKey:
                    // Don't read it twice
                    if (env.ScheduledTime.HasValue) return;

                    if (tryReadTimestamp(value, out var scheduledTime))
                    {
                        env.ScheduledTime = scheduledTime;
                    }
                    break;

                case EnvelopeConstants.KeepUntilKey:
                    // Don't read it twice
                    if (env.KeepUntil.HasValue) return;

                    if (tryReadTimestamp(value, out var keepUntil))
                    {
                        env.KeepUntil = keepUntil;
                    }
                    break;

                case EnvelopeConstants.AttemptsKey:
                    env.Attempts = int.Parse(value);
                    break;

                case EnvelopeConstants.DeliverByKey:
                    // Don't read it twice
                    if (env.DeliverBy.HasValue) return;

                    if (tryReadTimestamp(value, out var deliverBy))
                    {
                        env.DeliverBy = deliverBy;
                    }
                    break;

                case EnvelopeConstants.TenantIdKey:
                    env.TenantId = value;
                    break;

                case EnvelopeConstants.TopicNameKey:
                    env.TopicName = value;
                    break;

                case EnvelopeConstants.UserNameKey:
                    env.UserName = value;
                    break;

                case EnvelopeConstants.PartitionKey:
                    env.PartitionKey = value;
                    break;

                default:
                    env.Headers.Add(key, value);
                    break;
            }
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"Error trying to read data for {key} = '{value}'", e);
        }
    }

    /// <summary>
    ///     Parse a timestamp header that may have been written by either of Wolverine's two writers:
    ///     the binary envelope format (<c>"o"</c>, see <see cref="BinaryWriterExtensions" />) or a transport
    ///     <see cref="Wolverine.Transports.EnvelopeMapper{TIncoming,TOutgoing}" /> header
    ///     (<see cref="EnvelopeConstants.TransportHeaderDateTimeFormat" />). Returns false rather than throwing
    ///     on an unrecognized value: a malformed timestamp must not be able to fail the whole envelope read,
    ///     because callers up the stack treat a deserialization failure as "corrupt, discard" and the message
    ///     is then lost outright instead of being retried or dead-lettered. See GH-1716 and GH-3613.
    /// </summary>
    private static bool tryReadTimestamp(string value, out DateTimeOffset parsed)
    {
        // The transport-header format goes first because it is the one common input XmlConvert
        // rejects: with the old order, every timestamp written by an EnvelopeMapper paid a full
        // exception throw/catch per read (GH-4335). An exact-format parse can never claim a value
        // meant for the parses below, so the reorder changes cost, not semantics.
        if (DateTimeOffset.TryParseExact(value, EnvelopeConstants.TransportHeaderDateTimeFormat,
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out parsed))
        {
            return true;
        }

        try
        {
            parsed = XmlConvert.ToDateTime(value, XmlDateTimeSerializationMode.Utc);
            return true;
        }
        catch (Exception)
        {
            // Not an xsd/round-trip value; fall through to the loosest attempt below. XmlConvert
            // stays ahead of TryParse because the two disagree on offset-less values (Utc vs local).
        }

        return DateTimeOffset.TryParse(value, out parsed);
    }

    public static Envelope[] ReadMany(byte[] buffer)
    {
        using var ms = new MemoryStream(buffer, false);
        using var br = new BinaryReader(ms);
        return readMany(br, buffer.Length);
    }

    /// <summary>
    ///     GH-5146. Read a batch of envelopes straight off <paramref name="buffer" /> without copying it into
    ///     a <c>byte[]</c> first. Each envelope's <see cref="Envelope.Data" /> is still its own copy, so the
    ///     caller may reuse the memory once this returns.
    /// </summary>
    public static Envelope[] ReadMany(ReadOnlyMemory<byte> buffer)
    {
        using var ms = new ReadOnlyMemoryStream(buffer);
        using var br = new BinaryReader(ms);
        return readMany(br, buffer.Length);
    }

    private static Envelope[] readMany(BinaryReader br, int bufferLength)
    {
        var limits = Limits;
        var numberOfMessages = br.ReadInt32();
        if (numberOfMessages < 0 || numberOfMessages > limits.MaxBatchSize)
        {
            throw new InvalidEnvelopeException(
                $"Envelope batch size {numberOfMessages} is outside the allowed range [0..{limits.MaxBatchSize}].");
        }

        // Each envelope is at least ~16 bytes on the wire (SentAt int64 +
        // headerCount int32 + byteCount int32). Reject claims that can't fit
        // in the buffer we actually received.
        const int MinBytesPerEnvelope = 16;
        if ((long)numberOfMessages * MinBytesPerEnvelope > bufferLength)
        {
            throw new InvalidEnvelopeException(
                $"Envelope batch size {numberOfMessages} is impossible for a {bufferLength}-byte buffer.");
        }

        var messages = new Envelope[numberOfMessages];
        for (var i = 0; i < numberOfMessages; i++)
        {
            messages[i] = readSingle(br);
        }

        return messages;
    }

    public static Envelope Deserialize(byte[] buffer)
    {
        using var ms = new MemoryStream(buffer, false);
        using var br = new BinaryReader(ms);
        return readSingle(br);
    }

    /// <summary>
    ///     GH-5146. Read one envelope straight off <paramref name="buffer" /> without copying it into a
    ///     <c>byte[]</c> first. The envelope's <see cref="Envelope.Data" /> is still its own copy, so the
    ///     caller may reuse the memory once this returns.
    /// </summary>
    public static Envelope Deserialize(ReadOnlyMemory<byte> buffer)
    {
        using var ms = new ReadOnlyMemoryStream(buffer);
        using var br = new BinaryReader(ms);
        return readSingle(br);
    }

    /// <summary>
    /// The tenant id carried by a stored envelope body, or null when the body is empty or cannot be read.
    /// Used by the scheduled-message listings, where the tenant lives only in the serialized envelope, so
    /// one unreadable row costs that row its tenant rather than failing the whole page.
    /// </summary>
    public static string? TryReadTenantId(byte[]? body)
    {
        return TryReadTenantAndSagaId(body).TenantId;
    }

    /// <summary>
    /// The tenant and saga ids carried by a stored envelope body, both null when the body is empty or
    /// cannot be read. The scheduled-message listings read both from one deserialization.
    /// </summary>
    public static (string? TenantId, string? SagaId) TryReadTenantAndSagaId(byte[]? body)
    {
        var (tenantId, sagaId, _) = TryReadStoredIdentity(body);
        return (tenantId, sagaId);
    }

    /// <summary>
    /// The tenant and saga ids carried by a stored envelope body and, GH-6191, the real message type when the body
    /// is the wrapper of a scheduled send held for an endpoint without native scheduling (null otherwise). All null
    /// when the body is empty or cannot be read.
    /// </summary>
    public static (string? TenantId, string? SagaId, string? WrappedMessageType) TryReadStoredIdentity(byte[]? body)
    {
        if (body == null || body.Length == 0) return (null, null, null);

        try
        {
            var envelope = Deserialize(body);

            // GH-5167. A message scheduled for an endpoint without native scheduling is stored as a wrapper whose
            // data is the real envelope, and the tenant and saga ids are the real envelope's
            if (envelope.MessageType == Wolverine.Transports.TransportConstants.ScheduledEnvelope &&
                envelope.Data is { Length: > 0 } inner)
            {
                var wrapped = Deserialize(inner);
                return (envelope.TenantId ?? wrapped.TenantId, envelope.SagaId ?? wrapped.SagaId, wrapped.MessageType);
            }

            return (envelope.TenantId, envelope.SagaId, null);
        }
        catch (Exception)
        {
            return (null, null, null);
        }
    }

    public static void ReadEnvelopeData(Envelope envelope, byte[] buffer)
    {
        using var ms = new MemoryStream(buffer, false);
        using var br = new BinaryReader(ms);
        envelope.SentAt = DateTime.FromBinary(br.ReadInt64());
        readEnvelopeBody(br, envelope, Limits);
    }

    /// <summary>
    ///     GH-5146. <see cref="ReadEnvelopeData(Envelope, byte[])" /> over memory, without copying it into a
    ///     <c>byte[]</c> first.
    /// </summary>
    public static void ReadEnvelopeData(Envelope envelope, ReadOnlyMemory<byte> buffer)
    {
        using var ms = new ReadOnlyMemoryStream(buffer);
        using var br = new BinaryReader(ms);
        envelope.SentAt = DateTime.FromBinary(br.ReadInt64());
        readEnvelopeBody(br, envelope, Limits);
    }

    private static Envelope readSingle(BinaryReader br)
    {
        var msg = new Envelope
        {
            SentAt = DateTime.FromBinary(br.ReadInt64())
        };
        readEnvelopeBody(br, msg, Limits);
        return msg;
    }

    private static void readEnvelopeBody(BinaryReader br, Envelope envelope, EnvelopeReaderLimits limits)
    {
        var headerCount = br.ReadInt32();
        if (headerCount < 0 || headerCount > limits.MaxHeaderCount)
        {
            throw new InvalidEnvelopeException(
                $"Envelope header count {headerCount} is outside the allowed range [0..{limits.MaxHeaderCount}].");
        }

        for (var j = 0; j < headerCount; j++)
        {
            readHeader(br, envelope);
        }

        var byteCount = br.ReadInt32();
        if (byteCount < 0 || byteCount > limits.MaxDataSize)
        {
            throw new InvalidEnvelopeException(
                $"Envelope data size {byteCount} bytes is outside the allowed range [0..{limits.MaxDataSize}].");
        }

        var remaining = br.BaseStream.Length - br.BaseStream.Position;
        if (byteCount > remaining)
        {
            throw new InvalidEnvelopeException(
                $"Envelope claims {byteCount} bytes of data but only {remaining} remain in the buffer.");
        }

        envelope.Data = br.ReadBytes(byteCount);
    }

    private static void readHeader(BinaryReader br, Envelope envelope)
    {
        var key = RepeatedWireStrings.ReadString(br);
        switch (key)
        {
            // The same value on every message of a type, or between the same two nodes
            case EnvelopeConstants.SourceKey:
            case EnvelopeConstants.MessageTypeKey:
            case EnvelopeConstants.ContentTypeKey:
            case EnvelopeConstants.AcceptedContentTypesKey:
            case EnvelopeConstants.ReplyRequestedKey:
            case EnvelopeConstants.AckRequestedKey:
            case EnvelopeConstants.IsResponseKey:
            case EnvelopeConstants.AttemptsKey:
            case EnvelopeConstants.TopicNameKey:
                ReadDataElement(envelope, key, RepeatedWireStrings.ReadString(br));
                break;

            case EnvelopeConstants.DestinationKey:
            case EnvelopeConstants.ReplyUriKey:
                RepeatedWireStrings.ReadUri(br, out var uri, out var text);
                if (uri == null)
                {
                    // Fails the way it always has, naming the header and its value
                    ReadDataElement(envelope, key, text);
                }
                else if (key == EnvelopeConstants.DestinationKey)
                {
                    envelope.Destination = uri;
                }
                else
                {
                    envelope.ReplyUri = uri;
                }

                break;

            case EnvelopeConstants.IdKey:
                if (RepeatedWireStrings.TryReadGuid(br, out var id)) envelope.Id = id;
                break;

            case EnvelopeConstants.ConversationIdKey:
                if (RepeatedWireStrings.TryReadGuid(br, out var conversationId)) envelope.ConversationId = conversationId;
                break;

            default:
                ReadDataElement(envelope, key, br.ReadString());
                break;
        }
    }

    // GH-4327: generous fixed allowance for the header/metadata portion of a serialized envelope.
    // Undershooting only costs one growth doubling; the old unsized stream started at 0 and
    // doubled its way past the whole body, copying the payload multiple times per persisted
    // envelope on the way.
    private const int HeaderSizeEstimate = 512;

    public static byte[] Serialize(IList<Envelope> messages)
    {
        var size = HeaderSizeEstimate * messages.Count + sizeof(int);
        for (var i = 0; i < messages.Count; i++)
        {
            size += messages[i].Data?.Length ?? 0;
        }

        using var stream = new MemoryStream(size);
        using var writer = new BinaryWriter(stream);
        writer.Write(messages.Count);
        foreach (var message in messages) writeSingle(writer, message);
        writer.Flush();
        return stream.ToArray();
    }

    public static byte[] Serialize(Envelope env)
    {
        using var stream = new MemoryStream((env.Data?.Length ?? 0) + HeaderSizeEstimate);
        using var writer = new BinaryWriter(stream);
        writeSingle(writer, env);
        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>
    /// Serialize an envelope straight to a base64 string (the SQS body encoding) without
    /// materializing the intermediate byte[] that <see cref="Serialize(Envelope)"/> returns.
    /// </summary>
    public static string SerializeToBase64(Envelope env)
    {
        using var stream = new MemoryStream((env.Data?.Length ?? 0) + HeaderSizeEstimate);
        using var writer = new BinaryWriter(stream);
        writeSingle(writer, env);
        writer.Flush();

        // GetBuffer avoids the ToArray copy; the base64 string is the one unavoidable allocation
        return Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length);
    }

    private static void writeSingle(BinaryWriter writer, Envelope env)
    {
        writer.Write(env.SentAt.UtcDateTime.ToBinary());

        // Write a placeholder for the header count, then seek back to fill it in
        // after writing headers. This avoids allocating a second MemoryStream + BinaryWriter.
        var countPosition = writer.BaseStream.Position;
        writer.Write(0);

        var count = writeHeaders(writer, env);

        var endPosition = writer.BaseStream.Position;
        writer.BaseStream.Position = countPosition;
        writer.Write(count);
        writer.BaseStream.Position = endPosition;

        // GH-4333: write straight from the body rather than through Data. On the pooled path Data would
        // materialize an independent array first -- a full copy of the payload -- purely to hand it to a
        // writer that only reads it. This is the copy the durable inbox insert used to pay per message.
        var body = env.Body;
        writer.Write(body.Length);
        writer.Write(body.Span);
    }

    private static int writeHeaders(BinaryWriter writer, Envelope env)
    {
        var count = 0;

        writer.WriteProp(ref count, EnvelopeConstants.SourceKey, env.Source);
        writer.WriteProp(ref count, EnvelopeConstants.MessageTypeKey, env.MessageType);
        writer.WriteProp(ref count, EnvelopeConstants.ReplyUriKey, env.ReplyUri);
        writer.WriteProp(ref count, EnvelopeConstants.ContentTypeKey, env.ContentType);
        writer.WriteProp(ref count, EnvelopeConstants.CorrelationIdKey, env.CorrelationId);
        writer.WriteProp(ref count, EnvelopeConstants.ConversationIdKey, env.ConversationId);
        writer.WriteProp(ref count, EnvelopeConstants.DestinationKey, env.Destination);
        writer.WriteProp(ref count, EnvelopeConstants.SagaIdKey, env.SagaId);
        writer.WriteProp(ref count, EnvelopeConstants.ParentIdKey, env.ParentId);
        writer.WriteProp(ref count, EnvelopeConstants.TenantIdKey, env.TenantId);
        writer.WriteProp(ref count, EnvelopeConstants.TopicNameKey, env.TopicName);
        writer.WriteProp(ref count, EnvelopeConstants.UserNameKey, env.UserName);

        if (env.AcceptedContentTypes.Length != 0)
        {
            // GH-4323: the shared default joins to the constant — skip the per-envelope Join
            writer.WriteProp(ref count, EnvelopeConstants.AcceptedContentTypesKey,
                ReferenceEquals(env.AcceptedContentTypes, Envelope.DefaultAcceptedContentTypes)
                    ? EnvelopeConstants.JsonContentType
                    : string.Join(",", env.AcceptedContentTypes));
        }

        writer.WriteProp(ref count, EnvelopeConstants.IdKey, env.Id);
        writer.WriteProp(ref count, EnvelopeConstants.ReplyRequestedKey, env.ReplyRequested);
        writer.WriteProp(ref count, EnvelopeConstants.AckRequestedKey, env.AckRequested);
        writer.WriteProp(ref count, EnvelopeConstants.IsResponseKey, env.IsResponse);
        writer.WriteProp(ref count, EnvelopeConstants.GroupIdKey, env.GroupId);
        writer.WriteProp(ref count, EnvelopeConstants.DeduplicationIdKey, env.DeduplicationId);
        writer.WriteProp(ref count, EnvelopeConstants.PartitionKey, env.PartitionKey);

        if (env.ScheduledTime.HasValue)
        {
            var dateString = env.ScheduledTime.Value.ToUniversalTime()
                .ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture);
            count++;
            writer.Write(EnvelopeConstants.ExecutionTimeKey);
            writer.Write(dateString);
        }

        if (env.KeepUntil.HasValue)
        {
            var dateString = env.KeepUntil.Value.ToUniversalTime()
                .ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture);
            count++;
            writer.Write(EnvelopeConstants.KeepUntilKey);
            writer.Write(dateString);
        }

        writer.WriteProp(ref count, EnvelopeConstants.AttemptsKey, env.Attempts);
        writer.WriteProp(ref count, EnvelopeConstants.DeliverByKey, env.DeliverBy);

        if (!env.HasHeaders)
        {
            return count;
        }

        foreach (var pair in env.Headers)
        {
            if (pair.Value is null)
            {
                continue;
            }

            // A reserved key sitting in the loose Headers would be written *after* the typed
            // properties above, and the reader promotes reserved keys straight back into those
            // typed properties -- so writing it would let the header silently overwrite the real
            // TenantId/SagaId/Id/etc. Skip it instead. See GH-3408.
            if (ReservedHeaderKeys.Contains(pair.Key))
            {
                continue;
            }

            count++;
            writer.Write(pair.Key);
            writer.Write(pair.Value);
        }

        return count;
    }
}