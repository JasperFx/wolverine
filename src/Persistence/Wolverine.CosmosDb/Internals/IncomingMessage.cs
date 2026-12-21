using System.Text.Json.Serialization;
using Newtonsoft.Json;
using Wolverine.Runtime.Serialization;

namespace Wolverine.CosmosDb.Internals;

public class IncomingMessage
{
    public IncomingMessage()
    {
    }

    public IncomingMessage(Envelope envelope, CosmosDbMessageStore store)
    {
        Id = store.IdentityFor(envelope);
        EnvelopeId = envelope.Id;
        Status = envelope.Status;
        OwnerId = envelope.OwnerId;
        ExecutionTime = envelope.ScheduledTime?.ToUniversalTime();
        Attempts = envelope.Attempts;
        Body = envelope.Status == EnvelopeStatus.Handled ? [] : EnvelopeSerializer.Serialize(envelope);
        MessageType = envelope.MessageType!;
        ReceivedAt = envelope.Destination?.ToString();
        GroupId = envelope.StoredGroupId;
        // GH-5059. Follows the message identity, so Cosmos DB's per-partition id uniqueness rejects a duplicate
        PartitionKey = store.IncomingPartitionKeyFor(envelope);

        // GH-5036. A document stored already Handled, as the deduplication of a push receiver under
        // ServerlessWithOutbox does for every message, is kept only for idempotency. Without a keepUntil
        // neither the durability agent nor a durability pass would ever delete it
        if (envelope.Status == EnvelopeStatus.Handled)
        {
            KeepUntil = (envelope.KeepUntil ?? store.Clock.GetUtcNow().Add(store.KeepAfterMessageHandling))
                .ToUniversalTime();
        }
    }

    [JsonProperty("id")]
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("docType")]
    [JsonPropertyName("docType")]
    public string DocType { get; set; } = DocumentTypes.Incoming;

    [JsonProperty("partitionKey")]
    [JsonPropertyName("partitionKey")]
    public string PartitionKey { get; set; } = string.Empty;

    [JsonProperty("envelopeId")]
    [JsonPropertyName("envelopeId")]
    public Guid EnvelopeId { get; set; }

    [JsonProperty("status")]
    [JsonPropertyName("status")]
    public EnvelopeStatus Status { get; set; } = EnvelopeStatus.Incoming;

    [JsonProperty("ownerId")]
    [JsonPropertyName("ownerId")]
    public int OwnerId { get; set; }

    [JsonProperty("executionTime")]
    [JsonPropertyName("executionTime")]
    public DateTimeOffset? ExecutionTime { get; set; }

    [JsonProperty("attempts")]
    [JsonPropertyName("attempts")]
    public int Attempts { get; set; }

    [JsonProperty("body")]
    [JsonPropertyName("body")]
    public byte[] Body { get; set; } = [];

    [JsonProperty("messageType")]
    [JsonPropertyName("messageType")]
    public string MessageType { get; set; } = string.Empty;

    [JsonProperty("receivedAt")]
    [JsonPropertyName("receivedAt")]
    public string? ReceivedAt { get; set; }

    [JsonProperty("keepUntil")]
    [JsonPropertyName("keepUntil")]
    public DateTimeOffset? KeepUntil { get; set; }

    /// <summary>
    /// GH-5167. The envelope's group id, for scheduled message management to query by
    /// </summary>
    [JsonProperty("groupId")]
    [JsonPropertyName("groupId")]
    public string? GroupId { get; set; }

    [JsonProperty("_etag")]
    [JsonPropertyName("_etag")]
    public string? ETag { get; set; }

    public Envelope Read()
    {
        Envelope envelope;
        if (Body == null || Body.Length == 0)
        {
            envelope = new Envelope
            {
                Id = EnvelopeId,
                MessageType = MessageType,
                Destination = ReceivedAt != null ? new Uri(ReceivedAt) : null,
                Data = []
            };
        }
        else
        {
            envelope = EnvelopeSerializer.Deserialize(Body);
        }

        envelope.Id = EnvelopeId;
        envelope.OwnerId = OwnerId;
        envelope.Status = Status;
        envelope.Attempts = Attempts;
        envelope.ScheduledTime = ExecutionTime;

        // GH-6754 / GH-6755: how long a Handled document is kept, which the admin reads reported as null
        if (KeepUntil.HasValue) envelope.KeepUntil = KeepUntil;

        return envelope;
    }
}
