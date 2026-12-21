namespace Wolverine.Persistence.Durability.EnvelopeManagement;

/// <summary>
/// The inbox rows of one message store with one listener address, owner and status, from
/// <see cref="IMessageStoreAdmin.SummarizeIncomingAsync" />
/// </summary>
/// <param name="Database">The message store's <see cref="IMessageStore.Uri" /></param>
/// <param name="ReceivedAt">The listener address the rows were received at, as it is stored</param>
/// <param name="OwnerId">The node number that holds the rows to run them, or 0 when no node owns them</param>
/// <param name="Status"><see cref="EnvelopeStatus.Incoming" /> or <see cref="EnvelopeStatus.Scheduled" /></param>
/// <param name="Count">How many rows</param>
/// <param name="OldestTimestamp">
/// The oldest stored <c>timestamp</c> of the rows, or null when the store keeps no such column
/// </param>
/// <param name="NewestTimestamp">
/// The newest stored <c>timestamp</c> of the rows, or null when the store keeps no such column
/// </param>
public sealed record IncomingEnvelopeGroup(
    Uri Database,
    string? ReceivedAt,
    int OwnerId,
    EnvelopeStatus Status,
    long Count,
    DateTimeOffset? OldestTimestamp,
    DateTimeOffset? NewestTimestamp);
