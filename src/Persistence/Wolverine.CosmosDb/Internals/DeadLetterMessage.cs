using System.Text.Json.Serialization;
using JasperFx.Core.Reflection;
using Newtonsoft.Json;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;

namespace Wolverine.CosmosDb.Internals;

public class DeadLetterMessage
{
    public DeadLetterMessage()
    {
    }

    public DeadLetterMessage(Envelope envelope, Exception? exception) : this(envelope, exception, null)
    {
    }

    public DeadLetterMessage(Envelope envelope, Exception? exception, IDeadLetterFingerprinter? fingerprinter)
        : this(envelope, exception, fingerprinter, TimeProvider.System)
    {
    }

    // GH-6821. The store passes the application's clock (DurabilitySettings.Clock) for FailedAt
    internal DeadLetterMessage(Envelope envelope, Exception? exception, IDeadLetterFingerprinter? fingerprinter,
        TimeProvider clock)
    {
        // GH-5209. Fingerprint before serializing, so the failure-group header travels inside the stored envelope
        var fingerprint = DeadLetterFingerprinting.Apply(fingerprinter, envelope, exception);
        FailureGroup = fingerprint.Group;
        FailureTitle = fingerprint.Title;
        FailedAt = clock.GetUtcNow();
        SagaId = envelope.SagaId;
        Tag = DeadLetterQueueConstants.DeadLetterTagOf(envelope);

        Id = $"deadletter|{envelope.Id}";
        EnvelopeId = envelope.Id;
        MessageType = envelope.MessageType;
        ReceivedAt = envelope.Destination?.ToString();
        SentAt = envelope.SentAt;
        ScheduledTime = envelope.ScheduledTime;
        Source = envelope.Source;
        ExceptionType = exception.DeadLetterExceptionType();
        ExceptionMessage = exception.DeadLetterExceptionMessage();
        Body = EnvelopeSerializer.Serialize(envelope);
        PartitionKey = DocumentTypes.DeadLetterPartition;
    }

    [JsonProperty("id")]
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("docType")]
    [JsonPropertyName("docType")]
    public string DocType { get; set; } = DocumentTypes.DeadLetter;

    [JsonProperty("partitionKey")]
    [JsonPropertyName("partitionKey")]
    public string PartitionKey { get; set; } = DocumentTypes.DeadLetterPartition;

    [JsonProperty("envelopeId")]
    [JsonPropertyName("envelopeId")]
    public Guid EnvelopeId { get; set; }

    [JsonProperty("messageType")]
    [JsonPropertyName("messageType")]
    public string? MessageType { get; set; }

    [JsonProperty("receivedAt")]
    [JsonPropertyName("receivedAt")]
    public string? ReceivedAt { get; set; }

    [JsonProperty("sentAt")]
    [JsonPropertyName("sentAt")]
    public DateTimeOffset? SentAt { get; set; }

    [JsonProperty("scheduledTime")]
    [JsonPropertyName("scheduledTime")]
    public DateTimeOffset? ScheduledTime { get; set; }

    [JsonProperty("source")]
    [JsonPropertyName("source")]
    public string? Source { get; set; }

    [JsonProperty("exceptionType")]
    [JsonPropertyName("exceptionType")]
    public string? ExceptionType { get; set; }

    [JsonProperty("exceptionMessage")]
    [JsonPropertyName("exceptionMessage")]
    public string? ExceptionMessage { get; set; }

    [JsonProperty("replayable")]
    [JsonPropertyName("replayable")]
    public bool Replayable { get; set; }

    [JsonProperty("body")]
    [JsonPropertyName("body")]
    public byte[] Body { get; set; } = [];

    [JsonProperty("expirationTime")]
    [JsonPropertyName("expirationTime")]
    public DateTimeOffset ExpirationTime { get; set; }

    // GH-5209
    [JsonProperty("failureGroup")]
    [JsonPropertyName("failureGroup")]
    public string? FailureGroup { get; set; }

    [JsonProperty("failureTitle")]
    [JsonPropertyName("failureTitle")]
    public string? FailureTitle { get; set; }

    [JsonProperty("failedAt")]
    [JsonPropertyName("failedAt")]
    public DateTimeOffset? FailedAt { get; set; }

    [JsonProperty("archivedAt")]
    [JsonPropertyName("archivedAt")]
    public DateTimeOffset? ArchivedAt { get; set; }

    // GH-5557
    [JsonProperty("sagaId")]
    [JsonPropertyName("sagaId")]
    public string? SagaId { get; set; }

    // GH-5556
    [JsonProperty("tag")]
    [JsonPropertyName("tag")]
    public string? Tag { get; set; }

    [JsonProperty("_etag")]
    [JsonPropertyName("_etag")]
    public string? ETag { get; set; }

    public DeadLetterEnvelope ToEnvelope()
    {
        return new DeadLetterEnvelope(EnvelopeId, ScheduledTime, readBody(), MessageType ?? "",
            ReceivedAt ?? "", Source ?? "", ExceptionType ?? "", ExceptionMessage ?? "",
            SentAt ?? DateTimeOffset.MinValue, Replayable)
        {
            FailureGroup = FailureGroup,
            FailureTitle = FailureTitle,
            FailedAt = FailedAt,
            FirstFailedAt = FailedAt,
            ArchivedAt = ArchivedAt,
            SagaId = SagaId,
            Tag = Tag
        };
    }

    // Same placeholder contract as DatabasePersistence.ReadDeadLetterBodyAsync (CritterWatch#902,
    // GH-3773): a document whose stored body was never written by EnvelopeSerializer — hand-seeded
    // raw JSON, or an incompatible serialization version — must cost the operator that row, not the
    // whole queue read. The scalar fields on this document still describe the poison row.
    private Envelope readBody()
    {
        if (Body is { Length: > 0 })
        {
            try
            {
                return EnvelopeSerializer.Deserialize(Body);
            }
            catch (Exception)
            {
                // fall through to the placeholder
            }
        }

        var envelope = new Envelope
        {
            Id = EnvelopeId,
            MessageType = MessageType,
            Message = new PlaceHolder()
        };

        if (ReceivedAt is not null && Uri.TryCreate(ReceivedAt, UriKind.Absolute, out var destination))
        {
            envelope.Destination = destination;
        }

        return envelope;
    }
}
