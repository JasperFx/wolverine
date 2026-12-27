using Microsoft.Extensions.Logging;
using Raven.Client;
using Raven.Client.Documents;
using Raven.Client.Documents.Commands.Batches;
using Raven.Client.Documents.Operations;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;
using Wolverine.Persistence.Durability;
using Wolverine.Transports;

namespace Wolverine.RavenDb.Internals;

public partial class RavenDbMessageStore : IMessageInboxHeartbeat
{
    private int ownershipBatchSize => Math.Clamp(_options.Durability.RecoveryBatchSize, 1, 256);

    private bool matches(IAsyncDocumentSession session, IncomingMessage document, Envelope envelope)
    {
        return document.EnvelopeId == envelope.Id && document.ReceivedAt == envelope.Destination &&
               document.Id.Equals(IdentityFor(envelope), StringComparison.OrdinalIgnoreCase) &&
               session.Advanced.GetMetadataFor(document).GetString(Constants.Documents.Metadata.Collection) ==
               _store.Conventions.GetCollectionName(typeof(IncomingMessage));
    }

    // One conditional patch per distinct document, one request per batch. A heartbeat cannot
    // take ownership or undo a concurrent completion, release or more recent heartbeat.
    public async Task RestartStaleClockAsync(int ownerId, IReadOnlyList<Envelope> envelopes)
    {
        if (ownerId == TransportConstants.AnyNode || !_options.Durability.InboxStaleTime.HasValue) return;

        var now = Clock.GetUtcNow();
        var token = _options.Durability.Cancellation;
        foreach (var page in envelopes.DistinctBy(IdentityFor, StringComparer.OrdinalIgnoreCase).Chunk(ownershipBatchSize))
        {
            using var session = _store.OpenAsyncSession();
            foreach (var envelope in page)
            {
                session.Advanced.Defer(ownershipPatch(envelope, ownerId, now, heartbeat: true));
            }

            await session.SaveChangesAsync(token);
        }
    }

    private PatchCommandData ownershipPatch(Envelope envelope, int owner, DateTimeOffset now, bool heartbeat = false)
    {
        return new PatchCommandData(IdentityFor(envelope), null, new PatchRequest
        {
            Script = """
                if (this["@metadata"]["@collection"] !== args.collection ||
                    this.EnvelopeId !== args.id || this.ReceivedAt !== args.destination ||
                    this.Status !== args.incoming) return;
                if (args.heartbeat && (this.OwnerId !== args.owner ||
                    (this.LastOwnershipAt && this.LastOwnershipAt >= args.now))) return;
                this.OwnerId = args.owner;
                this.LastOwnershipAt = args.owner === 0 ? null : args.now;
                """,
            Values =
            {
                ["collection"] = _store.Conventions.GetCollectionName(typeof(IncomingMessage)),
                ["incoming"] = _store.Conventions.SaveEnumsAsIntegers ? (int)EnvelopeStatus.Incoming : nameof(EnvelopeStatus.Incoming),
                ["id"] = envelope.Id.ToString(),
                ["destination"] = envelope.Destination?.ToString(),
                ["heartbeat"] = heartbeat,
                ["owner"] = owner,
                ["now"] = now
            }
        });
    }

    internal record Ownership(string Id, Guid EnvelopeId, Uri? Destination, int Owner, DateTimeOffset? Clock);

    internal async Task ReleaseStaleIncomingAsync(CancellationToken token)
    {
        if (_options.Durability.InboxStaleTime is not { } threshold) return;
        var cutoff = Clock.GetUtcNow() - threshold;
        // Project a bounded window before changing any rows. No offsets into a shrinking
        // result set, and a contested first batch cannot block the rest of the window.
        var pages = Math.Clamp(_options.Durability.DocumentStoreInboxRecoveryMaxPagesPerPass ?? 8, 1, 8);
        using var session = _store.OpenAsyncSession(new SessionOptions { NoCaching = true });
        var candidates = await session.Query<IncomingMessage>()
            .Where(x => x.Status == EnvelopeStatus.Incoming && x.OwnerId != 0 &&
                        x.LastOwnershipAt != null && x.LastOwnershipAt <= cutoff)
            .OrderBy(x => x.LastOwnershipAt).ThenBy(x => x.Id)
            .Take(pages * ownershipBatchSize)
            .Select(x => new { x.Id, x.EnvelopeId, x.ReceivedAt, x.OwnerId, x.LastOwnershipAt })
            .ToListAsync(token);

        foreach (var page in candidates.Chunk(ownershipBatchSize))
        {
            var observed = page.Select(x => new Ownership(x.Id, x.EnvelopeId, x.ReceivedAt, x.OwnerId, x.LastOwnershipAt));
            try
            {
                await releaseAsync(_store, _store.Database, observed.ToArray(),
                    (row, candidate) => row.LastOwnershipAt == candidate.Clock && row.LastOwnershipAt <= cutoff, token);
            }
            catch (ConcurrencyException e)
            {
                _logger.LogWarning(e, "A RavenDB inbox release batch remained contested after three attempts");
            }
        }
    }

    // The index is only a hint. Check current documents by key and fence the write with
    // their change vectors. Never create missing documents or overwrite their payload.
    private async Task releaseAsync(IDocumentStore store, string database, Ownership[] candidates,
        Func<IncomingMessage, Ownership, bool> eligible, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            using var session = store.OpenAsyncSession(new SessionOptions { Database = database, NoCaching = true });
            var current = await session.LoadAsync<IncomingMessage>(candidates.Select(x => x.Id), token);
            var pending = false;
            foreach (var candidate in candidates)
            {
                if (!current.TryGetValue(candidate.Id, out var row) || row == null ||
                    row.Status != EnvelopeStatus.Incoming || row.OwnerId == 0 || row.OwnerId != candidate.Owner ||
                    !matches(session, row, new Envelope { Id = candidate.EnvelopeId, Destination = candidate.Destination }) ||
                    !eligible(row, candidate)) continue;

                session.Advanced.Defer(new PatchCommandData(row.Id, session.Advanced.GetChangeVectorFor(row),
                    new PatchRequest { Script = "this.OwnerId = 0; this.LastOwnershipAt = null;" }));
                pending = true;
            }

            if (!pending) return;
            try
            {
                await session.SaveChangesAsync(token);
                return;
            }
            catch (ConcurrencyException) when (attempt < 2)
            {
                // The whole batch was rejected. Skip the rows that moved on and retry the others.
            }
        }
    }
}
