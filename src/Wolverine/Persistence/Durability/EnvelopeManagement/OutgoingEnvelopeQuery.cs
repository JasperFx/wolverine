namespace Wolverine.Persistence.Durability.EnvelopeManagement;

/// <summary>
/// Which outbox rows <see cref="IMessageStoreAdmin.QueryOutgoingAsync" /> lists, and which page of them
/// </summary>
public class OutgoingEnvelopeQuery : StoredEnvelopeQuery
{
    /// <summary>
    /// Only the rows waiting for this destination, as it is stored: the destination <see cref="Uri" />'s
    /// <see cref="Uri.ToString()" />, which is also what <see cref="OutgoingEnvelopeGroup.Destination" /> reports
    /// </summary>
    public string? Destination { get; set; }
}
