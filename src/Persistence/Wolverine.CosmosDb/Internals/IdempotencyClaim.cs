using System.Text.Json.Serialization;
using Newtonsoft.Json;

namespace Wolverine.CosmosDb.Internals;

/// <summary>
/// GH-6826. An Eager idempotency check's claim on a message, held while its handler runs. It sits at the message's inbox
/// identity and partition, so the claim, a concurrent copy's claim and the Handled record all collide on one document.
/// It becomes the Handled record when the handler commits, and is deleted when the attempt fails. A claim whose
/// <see cref="LeaseExpires" /> has passed was left by a process that died, and the next copy of the message takes it
/// over. <see cref="TimeToLive" /> lets CosmosDB remove an abandoned claim no copy ever came back for, on a container
/// with time to live turned on; nothing relies on when that happens
/// </summary>
public class IdempotencyClaim
{
    [JsonProperty("id")]
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("docType")]
    [JsonPropertyName("docType")]
    public string DocType { get; set; } = DocumentTypes.IdempotencyClaim;

    [JsonProperty("partitionKey")]
    [JsonPropertyName("partitionKey")]
    public string PartitionKey { get; set; } = string.Empty;

    [JsonProperty("envelopeId")]
    [JsonPropertyName("envelopeId")]
    public Guid EnvelopeId { get; set; }

    [JsonProperty("leaseExpires")]
    [JsonPropertyName("leaseExpires")]
    public DateTimeOffset? LeaseExpires { get; set; }

    [JsonProperty("ttl", NullValueHandling = NullValueHandling.Ignore)]
    [JsonPropertyName("ttl")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TimeToLive { get; set; }

    [JsonProperty("_etag")]
    [JsonPropertyName("_etag")]
    public string? ETag { get; set; }
}
