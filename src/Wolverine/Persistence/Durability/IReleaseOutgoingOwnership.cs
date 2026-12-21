namespace Wolverine.Persistence.Durability;

/// <summary>
///     GH-6863. A message store that can hand a node's outbox rows back to the cluster (<c>owner_id = 0</c>) without
///     touching its inbox rows. A node that finds it was ejected while it was still alive uses it on itself: it drops the
///     outgoing envelopes it held in memory, and the rows of the ones nobody else has recovered yet go back for
///     recovery. A store without it releases the inbox rows too, through
///     <see cref="IMessageStoreAdmin.ReleaseAllOwnershipAsync(int)" />.
/// </summary>
internal interface IReleaseOutgoingOwnership
{
    Task ReleaseOutgoingOwnershipAsync(int ownerId);
}
