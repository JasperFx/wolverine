namespace Wolverine.Persistence.Durability.EnvelopeManagement;

/// <summary>
/// One inbox row, read from its columns alone. The message body is never read
/// </summary>
public class IncomingEnvelopeSummary
{
    public Guid Id { get; set; }

    /// <summary>
    /// The stored message type name
    /// </summary>
    public string MessageType { get; set; } = string.Empty;

    public EnvelopeStatus Status { get; set; }

    /// <summary>
    /// The node number that holds the row to run it, or 0 when no node owns it and any node may recover it
    /// </summary>
    public int OwnerId { get; set; }

    /// <summary>
    /// The listener address the message was received at, as it is stored
    /// </summary>
    public string? ReceivedAt { get; set; }

    public int Attempts { get; set; }

    /// <summary>
    /// When a scheduled message is due
    /// </summary>
    public DateTimeOffset? ExecutionTime { get; set; }

    /// <summary>
    /// The row's stored <c>timestamp</c>: when it was written, or when a node that claimed it, or still holds it,
    /// last restarted its stale clock. Null when the store keeps no such column (see
    /// <see cref="DurabilitySettings.AlwaysProvisionOptionalSchemaObjects" />)
    /// </summary>
    public DateTimeOffset? Timestamp { get; set; }
}
