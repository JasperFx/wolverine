using Raven.Client.Documents;
using Raven.Client.Exceptions;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime.Serialization;

namespace Wolverine.RavenDb.Internals;

/// <summary>
/// GH-6200. Scheduled messages still waiting, unsent, in the outbox, for cancelling and rescheduling them before the
/// sending agent hands them to a broker that schedules natively. A change is made with optimistic concurrency on the
/// outgoing document, and only while the expected node still owns it
/// </summary>
public partial class RavenDbMessageStore : IOutboxScheduledMessages
{
    public async Task<IReadOnlyList<Envelope>> LoadOutgoingForScheduledChangesAsync(ScheduledMessageQuery query,
        CancellationToken token)
    {
        using var session = _store.OpenAsyncSession();

        if (query.MessageIds.Length > 0)
        {
            var found = await session.LoadAsync<OutgoingMessage>(query.MessageIds.Select(x => x.ToString()), token);
            return found.Values
                .Where(x => x != null)
                .Where(x => query.MessageType == null || x.MessageType == query.MessageType)
                .Select(x => x.Read())
                .ToList();
        }

        IQueryable<OutgoingMessage> queryable =
            session.Query<OutgoingMessage>().Customize(x => x.WaitForNonStaleResults());
        if (query.MessageType != null)
        {
            queryable = queryable.Where(x => x.MessageType == query.MessageType);
        }

        var outgoing = await queryable.ToListAsync(token);
        return outgoing.Select(x => x.Read()).ToList();
    }

    public Task<bool> TryDeleteOutgoingAsync(Guid envelopeId, int ownerId, CancellationToken token)
    {
        return tryChangeOwnedOutgoingAsync(envelopeId, ownerId, (session, document) => session.Delete(document),
            token);
    }

    public Task<bool> TryReplaceOutgoingAsync(Envelope envelope, int ownerId, CancellationToken token)
    {
        return tryChangeOwnedOutgoingAsync(envelope.Id, ownerId,
            (_, document) => document.Body = EnvelopeSerializer.Serialize(envelope), token);
    }

    public async Task<IReadOnlyList<Envelope>> LoadClaimedOutgoingAsync(Envelope[] claimed, int ownerId)
    {
        if (claimed.Length == 0) return claimed;

        using var session = _store.OpenAsyncSession();
        var found = await session.LoadAsync<OutgoingMessage>(claimed.Select(x => x.Id.ToString()));

        return found.Values
            .Where(x => x != null && x.OwnerId == ownerId)
            .Select(x => x.Read())
            .ToList();
    }

    private async Task<bool> tryChangeOwnedOutgoingAsync(Guid envelopeId, int ownerId,
        Action<Raven.Client.Documents.Session.IAsyncDocumentSession, OutgoingMessage> change, CancellationToken token)
    {
        using var session = _store.OpenAsyncSession();

        // The owner is read and the change is written against the same change vector, so a claim in between fails it
        session.Advanced.UseOptimisticConcurrency = true;

        var document = await session.LoadAsync<OutgoingMessage>(envelopeId.ToString(), token);
        if (document == null || document.OwnerId != ownerId) return false;

        change(session, document);

        try
        {
            await session.SaveChangesAsync(token);
            return true;
        }
        catch (ConcurrencyException)
        {
            return false;
        }
    }
}
