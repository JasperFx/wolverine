namespace Wolverine.Persistence.Durability.ScheduledMessageManagement;

/// <summary>
/// GH-6200. Implemented by a message store whose outbox can give back scheduled messages that have not been sent yet,
/// so cancelling and rescheduling scheduled messages reaches a message bound for a broker that schedules natively
/// (Azure Service Bus, Amazon SQS and the like) while it still waits in the outbox. Every change is conditional on the
/// row's owner, the same rule the outbox recovery claims rows by, so a row a sending agent has claimed in the meantime
/// is never changed under it. A store that does not implement this leaves its outbox alone
/// </summary>
public interface IOutboxScheduledMessages
{
    /// <summary>
    /// Every outbox row that may hold a scheduled message matching the query: the rows of the named envelope ids, else
    /// the rows of the named message type, else every row. The caller matches the rest of the query, and whether the
    /// message is scheduled at all, against the envelopes. <see cref="Envelope.OwnerId"/> is the row's owner
    /// </summary>
    Task<IReadOnlyList<Envelope>> LoadOutgoingForScheduledChangesAsync(ScheduledMessageQuery query,
        CancellationToken token);

    /// <summary>
    /// Delete the outbox row of this envelope id, but only while <paramref name="ownerId"/> still owns it. True when
    /// the row was deleted
    /// </summary>
    Task<bool> TryDeleteOutgoingAsync(Guid envelopeId, int ownerId, CancellationToken token);

    /// <summary>
    /// Write <paramref name="envelope"/>, carrying its new scheduled time, over its outbox row, but only while
    /// <paramref name="ownerId"/> still owns the row. True when the row was changed
    /// </summary>
    Task<bool> TryReplaceOutgoingAsync(Envelope envelope, int ownerId, CancellationToken token);

    /// <summary>
    /// Read back, as they are now, the outgoing envelopes the outbox recovery just reassigned to
    /// <paramref name="ownerId"/>, leaving out any row it does not own. An unowned row can be cancelled or rescheduled
    /// between the recovery reading a page of unowned rows and claiming them, and the recovery must send what it
    /// actually claimed, never the copy it read before
    /// </summary>
    Task<IReadOnlyList<Envelope>> LoadClaimedOutgoingAsync(Envelope[] claimed, int ownerId);
}
