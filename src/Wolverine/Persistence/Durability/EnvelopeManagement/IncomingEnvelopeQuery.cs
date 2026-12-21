namespace Wolverine.Persistence.Durability.EnvelopeManagement;

/// <summary>
/// Which inbox rows <see cref="IMessageStoreAdmin.QueryIncomingAsync" /> lists, and which page of them
/// </summary>
public class IncomingEnvelopeQuery : StoredEnvelopeQuery
{
    /// <summary>
    /// Only the rows received at this listener address, as it is stored: the listener <see cref="Uri" />'s
    /// <see cref="Uri.ToString()" />, which is also what <see cref="IncomingEnvelopeGroup.ReceivedAt" /> reports
    /// </summary>
    public string? ReceivedAt { get; set; }

    /// <summary>
    /// Only the rows with this status. Without it, the rows still waiting: <see cref="EnvelopeStatus.Incoming" /> and
    /// <see cref="EnvelopeStatus.Scheduled" />. The <see cref="EnvelopeStatus.Handled" /> rows kept for idempotency are
    /// listed only when asked for by name
    /// </summary>
    public EnvelopeStatus? Status { get; set; }
}
