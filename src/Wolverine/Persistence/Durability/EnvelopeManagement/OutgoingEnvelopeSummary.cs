namespace Wolverine.Persistence.Durability.EnvelopeManagement;

/// <summary>
/// One outbox row, read from its columns alone. The message body is never read
/// </summary>
public class OutgoingEnvelopeSummary
{
    public Guid Id { get; set; }

    /// <summary>
    /// The stored message type name
    /// </summary>
    public string MessageType { get; set; } = string.Empty;

    /// <summary>
    /// Where the message is going, as it is stored
    /// </summary>
    public string Destination { get; set; } = string.Empty;

    /// <summary>
    /// The node number that holds the row to send it, or 0 when no node owns it and any node may recover it
    /// </summary>
    public int OwnerId { get; set; }

    public int Attempts { get; set; }

    /// <summary>
    /// When the message expires, if it was sent with a deadline
    /// </summary>
    public DateTimeOffset? DeliverBy { get; set; }

    /// <summary>
    /// The row's stored <c>timestamp</c>: when it was written, or when a durability pass last restarted its stale clock.
    /// Null when the store keeps no such column (see <see cref="DurabilitySettings.AlwaysProvisionOptionalSchemaObjects" />)
    /// </summary>
    public DateTimeOffset? Timestamp { get; set; }
}
