namespace Wolverine.Persistence.Durability.EnvelopeManagement;

/// <summary>
/// The outbox rows of one message store that wait for one destination and are held by one owner, from
/// <see cref="IMessageStoreAdmin.SummarizeOutgoingAsync" />
/// </summary>
/// <param name="Database">The message store's <see cref="IMessageStore.Uri" /></param>
/// <param name="Destination">Where the rows are going, as it is stored</param>
/// <param name="OwnerId">The node number that holds the rows to send them, or 0 when no node owns them</param>
/// <param name="Count">How many rows</param>
/// <param name="OldestTimestamp">
/// The oldest stored <c>timestamp</c> of the rows, or null when the store keeps no such column
/// </param>
/// <param name="NewestTimestamp">
/// The newest stored <c>timestamp</c> of the rows, or null when the store keeps no such column
/// </param>
public sealed record OutgoingEnvelopeGroup(
    Uri Database,
    string Destination,
    int OwnerId,
    long Count,
    DateTimeOffset? OldestTimestamp,
    DateTimeOffset? NewestTimestamp);
