using System.Text.Json.Serialization;
using Newtonsoft.Json;
using Wolverine.Runtime.Serialization;

namespace Wolverine.CosmosDb.Internals;

public class OutgoingMessage
{
    public OutgoingMessage()
    {
    }

    public OutgoingMessage(Envelope envelope)
    {
        Id = $"outgoing|{envelope.Id}";
        EnvelopeId = envelope.Id;
        OwnerId = envelope.OwnerId;
        Attempts = envelope.Attempts;
        Body = EnvelopeSerializer.Serialize(envelope);
        MessageType = envelope.MessageType!;
        Destination = envelope.Destination?.ToString();
        DeliverBy = envelope.DeliverBy?.ToUniversalTime();
        PartitionKey = envelope.Destination?.ToString() ?? DocumentTypes.SystemPartition;
        // wall clock: compared with the durability pass's stale cutoff (DurabilityPassContext.Now), which stays on the
        // real clock because the relational stores' outbox timestamp is written by the database clock
        Timestamp = DateTimeOffset.UtcNow;
    }

    [JsonProperty("id")]
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("docType")]
    [JsonPropertyName("docType")]
    public string DocType { get; set; } = DocumentTypes.Outgoing;

    [JsonProperty("partitionKey")]
    [JsonPropertyName("partitionKey")]
    public string PartitionKey { get; set; } = string.Empty;

    [JsonProperty("envelopeId")]
    [JsonPropertyName("envelopeId")]
    public Guid EnvelopeId { get; set; }

    [JsonProperty("ownerId")]
    [JsonPropertyName("ownerId")]
    public int OwnerId { get; set; }

    [JsonProperty("destination")]
    [JsonPropertyName("destination")]
    public string? Destination { get; set; }

    [JsonProperty("deliverBy")]
    [JsonPropertyName("deliverBy")]
    public DateTimeOffset? DeliverBy { get; set; }

    [JsonProperty("body")]
    [JsonPropertyName("body")]
    public byte[] Body { get; set; } = [];

    [JsonProperty("attempts")]
    [JsonPropertyName("attempts")]
    public int Attempts { get; set; }

    [JsonProperty("messageType")]
    [JsonPropertyName("messageType")]
    public string MessageType { get; set; } = string.Empty;

    /// <summary>
    /// GH-5016. When this outbox document was written, for the stale owner-0 query of a
    /// <see cref="DurabilityMode.ServerlessWithOutbox"/> durability pass. Documents written before this
    /// property existed have no timestamp at all, and always count as stale
    /// </summary>
    [JsonProperty("timestamp")]
    [JsonPropertyName("timestamp")]
    public DateTimeOffset? Timestamp { get; set; }

    [JsonProperty("_etag")]
    [JsonPropertyName("_etag")]
    public string? ETag { get; set; }

    public Envelope Read()
    {
        var envelope = EnvelopeSerializer.Deserialize(Body);
        envelope.OwnerId = OwnerId;
        envelope.Attempts = Attempts;
        return envelope;
    }
}
