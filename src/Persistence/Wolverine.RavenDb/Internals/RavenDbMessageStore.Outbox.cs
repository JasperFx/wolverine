using Raven.Client.Documents;
using Raven.Client.Exceptions;
using Wolverine.Persistence.Durability;
using Wolverine.Transports;

namespace Wolverine.RavenDb.Internals;

public partial class RavenDbMessageStore : IMessageOutbox
{
    // Only called from DurabilityAgent stuff
    public async Task<IReadOnlyList<Envelope>> LoadOutgoingAsync(Uri destination)
    {
        // GH-6204. Only the rows no node owns, a page at a time, as the relational stores do. A row a live node owns is
        // that node's to send: its durable sending agent may be holding it while the broker is down, or sending it
        // right now, and recovering it here as well sent the message twice. The durability agent found this
        // destination with a query that waits for the index, and this one does too
        using var session = _store.OpenAsyncSession();
        var outgoing = await session
            .Query<OutgoingMessage>()
            .Customize(x => x.WaitForNonStaleResults())
            .Where(x => x.Destination == destination && x.OwnerId == TransportConstants.AnyNode)
            .Take(_options.Durability.RecoveryBatchSize)
            .ToListAsync();

        return outgoing.Select(x => x.Read()).ToList();
    }

    public async Task StoreOutgoingAsync(Envelope envelope, int ownerId)
    {
        using var session = _store.OpenAsyncSession();
        var outgoing = new OutgoingMessage(envelope)
        {
            OwnerId = ownerId
        };
        
        await session.StoreAsync(outgoing);
        await session.SaveChangesAsync();

        // GH-4371. Nothing on RavenDB reads this today -- there is no RavenDB queue transport -- but
        // the flag means "this envelope is in the outbox", and a store that has written the row and
        // reports otherwise is wrong. Oracle carried exactly that lie until its queue sender's move
        // branch turned out to have been unreachable for its whole life.
        envelope.WasPersistedInOutbox = true;
    }

    /// <summary>
    /// GH-4369. One session, one SaveChangesAsync: RavenDB sends everything staged in a session as a
    /// single batch command, so this is one HTTP round trip for the whole batch instead of one per
    /// envelope. Exactly the shape <see cref="DeleteOutgoingAsync(Envelope[])" /> below has always had.
    /// </summary>
    public async Task StoreOutgoingAsync(IReadOnlyList<Envelope> envelopes, int ownerId)
    {
        if (envelopes.Count == 0) return;

        using var session = _store.OpenAsyncSession();
        foreach (var envelope in envelopes)
        {
            await session.StoreAsync(new OutgoingMessage(envelope)
            {
                OwnerId = ownerId
            });
        }

        await session.SaveChangesAsync();

        foreach (var envelope in envelopes)
        {
            envelope.WasPersistedInOutbox = true;
        }
    }

    public async Task DeleteOutgoingAsync(Envelope[] envelopes)
    {
        using var session = _store.OpenAsyncSession();
        foreach (var envelope in envelopes)
        {
            session.Delete(envelope.Id.ToString());
        }
        
        await session.SaveChangesAsync();
    }

    public async Task DeleteOutgoingAsync(Envelope envelope)
    {
        using var session = _store.OpenAsyncSession();
        session.Delete(envelope.Id.ToString());
        await session.SaveChangesAsync();
    }

    // Only called from DurabilityAgent
    public async Task DiscardAndReassignOutgoingAsync(Envelope[] discards, Envelope[] reassigned, int nodeId)
    {
        // Releasing rows back to any node (a sending agent letting go of what it holds, or a recovery that stopped part
        // way) is unconditional, as it always was
        if (nodeId == TransportConstants.AnyNode)
        {
            using var session = _store.OpenAsyncSession();
            foreach (var discard in discards)
            {
                session.Delete(discard.Id.ToString());
            }

            foreach (var envelope in reassigned)
            {
                session.Advanced.Patch<OutgoingMessage, int>(envelope.Id.ToString(), x => x.OwnerId, nodeId);
            }

            await session.SaveChangesAsync();
            return;
        }

        if (discards.Length > 0)
        {
            using var session = _store.OpenAsyncSession();
            foreach (var discard in discards)
            {
                session.Delete(discard.Id.ToString());
            }

            await session.SaveChangesAsync();
        }

        if (reassigned.Length > 0)
        {
            await claimUnownedOutgoingAsync(reassigned, nodeId);
        }
    }

    /// <summary>
    /// GH-6204. The outbox recovery claiming the rows it read as unowned: only those still unowned are taken. Two nodes
    /// recovering the same destination at once both read the same unowned rows, and an unconditional patch let the
    /// second take every row from the first after the first had read its claim back and started sending, so both sent.
    /// Here the owner is read and written against the same change vector: SaveChanges commits the page as one
    /// transaction, and if another node changed any of its documents first, optimistic concurrency aborts all of it and
    /// the page is read again without what the other node took. The recovery then reads back what this node actually
    /// owns (<see cref="LoadClaimedOutgoingAsync"/>), and sends only that
    /// </summary>
    private async Task claimUnownedOutgoingAsync(Envelope[] reassigned, int nodeId)
    {
        // The whole page in ONE request: RavenDB refuses a session's 31st request
        var ids = reassigned.Select(x => x.Id.ToString()).Distinct().ToArray();

        const int maxAttempts = 3;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            using var session = _store.OpenAsyncSession();
            session.Advanced.UseOptimisticConcurrency = true;

            var documents = await session.LoadAsync<OutgoingMessage>(ids);

            var claimedAny = false;
            foreach (var document in documents.Values)
            {
                if (document == null || document.OwnerId != TransportConstants.AnyNode) continue;

                document.OwnerId = nodeId;
                claimedAny = true;
            }

            if (!claimedAny) return;

            try
            {
                await session.SaveChangesAsync();
                return;
            }
            catch (ConcurrencyException) when (attempt + 1 < maxAttempts)
            {
                // None of the page was committed. Read it again, leaving out what another node claimed
            }
            catch (ConcurrencyException)
            {
                // Still contended on the last attempt. Nothing was claimed, so the read back finds nothing to send, and
                // whatever is still unowned is recovered on a later pass
                return;
            }
        }
    }
}