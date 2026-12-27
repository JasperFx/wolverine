using JasperFx.Core;
using Raven.Client.Documents;
using Raven.Client.Documents.Indexes;
using Raven.Client.Documents.Operations;
using Raven.Client.Documents.Queries;
using Wolverine.Logging;
using Wolverine.Persistence.Durability;

namespace Wolverine.RavenDb.Internals;

public partial class RavenDbMessageStore : IMessageStoreAdmin, IReleaseOutgoingOwnership
{
    public async Task DeleteAllHandledAsync()
    {
        // Loaded and deleted through a session a batch at a time, like DeleteExpiredHandledAsync: a delete by query
        // over a field predicate can be refused against a stale index
        while (true)
        {
            using var session = _store.OpenAsyncSession();
            var handled = await session.Query<IncomingMessage>()
                .Customize(x => x.WaitForNonStaleResults())
                .Where(x => x.Status == EnvelopeStatus.Handled)
                .Take(1000)
                .ToListAsync();

            if (handled.Count == 0) return;

            foreach (var document in handled) session.Delete(document);
            await session.SaveChangesAsync();
        }
    }

    public async Task ClearAllAsync()
    {
        await _store.DeleteAllAsync<IncomingMessage>();
        await _store.DeleteAllAsync<OutgoingMessage>();
        await _store.DeleteAllAsync<DeadLetterMessage>();

        // GH-6952. A surviving registry document would have a later test load, or refuse to declare, an actor of an
        // earlier one
        if (Actors.Enabled)
        {
            await _store.DeleteAllAsync<WolverineActorReminderDocument>();
            await _store.DeleteAllAsync<WolverineActorDocument>();
            await _store.DeleteAllAsync<WolverineActorLayoutDocument>(); // GH-6946
        }
    }

    public Task RebuildAsync()
    {
        return ClearAllAsync();
    }

    public async Task<PersistedCounts> FetchCountsAsync()
    {
        using var session = _store.OpenAsyncSession();
        return new PersistedCounts
        {
            DeadLetter = await session.Query<DeadLetterMessage>().Customize(x => x.WaitForNonStaleResults()).CountAsync(),
            Handled =
                await session.Query<IncomingMessage>().Customize(x => x.WaitForNonStaleResults()).Where(m => m.Status == EnvelopeStatus.Handled).CountAsync(),
            Incoming = await session.Query<IncomingMessage>().Customize(x => x.WaitForNonStaleResults()).Where(m => m.Status == EnvelopeStatus.Incoming)
                .CountAsync(),
            Outgoing = await session.Query<OutgoingMessage>().Customize(x => x.WaitForNonStaleResults()).CountAsync(),
            Scheduled = await session.Query<IncomingMessage>().Customize(x => x.WaitForNonStaleResults()).Where(m => m.Status == EnvelopeStatus.Scheduled)
                .CountAsync(),
        };
    }

    // GH-5671. Grouped by RavenDB's map-reduce, so only distinct type names travel back
    public async Task<IReadOnlyList<StoredMessageTypeCount>?> FetchStoredMessageTypesAsync(CancellationToken token)
    {
        using var session = _store.OpenAsyncSession();

        var incoming = await session.Query<IncomingMessage>()
            .Customize(x => x.WaitForNonStaleResults())
            .GroupBy(x => new { x.MessageType, x.Status })
            .Select(g => new StoredMessageTypeRow
            {
                MessageType = g.Key.MessageType, Status = g.Key.Status, Count = g.Count()
            })
            .ToListAsync(token);

        // A dynamic group-by query can only filter on what it groups by, so archived dead letters are grouped apart and
        // dropped here: every dead letter that is not archived falls into one group per type name
        var deadLetters = await session.Query<DeadLetterMessage>()
            .Customize(x => x.WaitForNonStaleResults())
            .GroupBy(x => new { x.MessageType, x.ArchivedAt })
            .Select(g => new StoredMessageTypeRow
            {
                MessageType = g.Key.MessageType, ArchivedAt = g.Key.ArchivedAt, Count = g.Count()
            })
            .ToListAsync(token);

        return incoming
            .Where(x => x.Status != EnvelopeStatus.Handled && x.MessageType.IsNotEmpty())
            .Select(x => new StoredMessageTypeCount(x.MessageType!,
                x.Status == EnvelopeStatus.Scheduled ? StoredMessageLocation.Scheduled : StoredMessageLocation.Incoming,
                x.Count))
            .Concat(deadLetters
                .Where(x => x.ArchivedAt == null && x.MessageType.IsNotEmpty())
                .Select(x => new StoredMessageTypeCount(x.MessageType!, StoredMessageLocation.DeadLetter, x.Count)))
            .ToList();
    }

    internal class StoredMessageTypeRow
    {
        public string? MessageType { get; set; }
        public EnvelopeStatus Status { get; set; }
        public DateTimeOffset? ArchivedAt { get; set; }
        public int Count { get; set; }
    }

    public async Task<IReadOnlyList<Envelope>> AllIncomingAsync()
    {
        using var session = _store.OpenAsyncSession();
        var messages = await session.Query<IncomingMessage>().Customize(x => x.WaitForNonStaleResults()).ToListAsync();
        return messages.Select(m => m.Read()).ToList();
    }

    public async Task<IReadOnlyList<Envelope>> AllOutgoingAsync()
    {
        using var session = _store.OpenAsyncSession();
        var messages = await session.Query<OutgoingMessage>().Customize(x => x.WaitForNonStaleResults()).ToListAsync();
        return messages.Select(m => m.Read()).ToList();
    }

    public async Task ReleaseAllOwnershipAsync()
    {
        using var session = _store.OpenAsyncSession();

        var query1 = new IndexQuery
        {
            Query = $@"
from IncomingMessages as m
update
{{
    m.OwnerId = 0;
    m.LastOwnershipAt = null;
}}",
            WaitForNonStaleResults = true,
            WaitForNonStaleResultsTimeout = 10.Seconds()
        };
        var op1 = await _store.Operations.SendAsync(new PatchByQueryOperation(query1));
        await op1.WaitForCompletionAsync();

        var query2 = new IndexQuery
        {
            Query = $@"
from OutgoingMessages as m
update
{{
    m.OwnerId = 0
}}",
            WaitForNonStaleResults = true,
            WaitForNonStaleResultsTimeout = 10.Seconds()
        };

        var op2 = await _store.Operations.SendAsync(new PatchByQueryOperation(query2));
        await op2.WaitForCompletionAsync();
    }

    public async Task ReleaseAllOwnershipAsync(int ownerId)
    {
        var command = $@"
from IncomingMessages as m
where m.OwnerId = {ownerId}
update
{{
    m.OwnerId = 0;
    m.LastOwnershipAt = null;
}}";

        var op1 = await _store.Operations.SendAsync(new PatchByQueryOperation(new IndexQuery
        {
            Query = command,
            WaitForNonStaleResults = true,
            WaitForNonStaleResultsTimeout = 10.Seconds()
        }));
        await op1.WaitForCompletionAsync();

        var command2 = $@"
from OutgoingMessages as m
where m.OwnerId = {ownerId}
update
{{
    m.OwnerId = 0
}}";

        var op2 = await _store.Operations.SendAsync(new PatchByQueryOperation(new IndexQuery
        {
            Query = command2,
            WaitForNonStaleResults = true,
            WaitForNonStaleResultsTimeout = 10.Seconds()
        }));
        await op2.WaitForCompletionAsync();
    }

    // GH-6863. The outgoing half of ReleaseAllOwnershipAsync(int), for a node that was ejected while it was still alive
    async Task IReleaseOutgoingOwnership.ReleaseOutgoingOwnershipAsync(int ownerId)
    {
        var command = $@"
from OutgoingMessages as m
where m.OwnerId = {ownerId}
update
{{
    m.OwnerId = 0
}}";

        var op = await _store.Operations.SendAsync(new PatchByQueryOperation(new IndexQuery
        {
            Query = command,
            WaitForNonStaleResults = true,
            WaitForNonStaleResultsTimeout = 10.Seconds()
        }));
        await op.WaitForCompletionAsync();
    }

    public async Task CheckConnectivityAsync(CancellationToken token)
    {
        using var session = _store.OpenAsyncSession();
        var count = await session.Query<IncomingMessage>().CountAsync(token: token);
    }

    public Task MigrateAsync()
    {
        // RavenDB builds auto indexes for every other query on first use. The inbox ownership queries get a static
        // index, deployed here so it is known before they run
        return DeployOwnershipIndexAsync();
    }
}