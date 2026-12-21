using System.Net;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;

namespace Wolverine.CosmosDb.Internals;

/// <summary>
/// The CosmosDB outbox of one unit of work. CosmosDB has no transaction that spans a handler: a transactional batch only
/// covers one partition key, and the handler's documents, the inbox and the outbox are in different partitions. So:
/// <list type="bullet">
/// <item>GH-6826. The outgoing and scheduled envelopes are held here and written at the unit of work's commit
/// (<see cref="CommitAsync" />, called by <see cref="CosmosDbOutboxFlushing" /> and <see cref="CosmosDbOutbox.SaveChangesAsync" />),
/// after the handler's own writes. A process that dies before the commit leaves nothing to send; one that dies between
/// the handler's writes and these is covered by the redelivery of the message it was handling.</item>
/// <item>GH-6826. The Eager idempotency check is a claim on a lease (<see cref="DurabilitySettings.IdempotencyLease" />)
/// that becomes the Handled record at the commit, after the outbox documents.</item>
/// <item>GH-6827. When the attempt fails, <see cref="RollbackAsync" /> gives the claim back and drops what was held.</item>
/// </list>
/// </summary>
public class CosmosDbEnvelopeTransaction : IEnvelopeTransaction
{
    private readonly int _nodeId;
    private readonly CosmosDbMessageStore _store;
    private readonly IWolverineRuntime _runtime;

    // GH-5016: owned by any node (0) under ServerlessWithOutbox, which has no node record to own them
    private readonly int _outgoingOwnerId;

    private readonly object _lock = new();

    // GH-6826: held until the commit
    private readonly List<OutgoingMessage> _outgoing = new();
    private readonly List<IncomingMessage> _incoming = new();

    // GH-6827: what a commit that failed part way already wrote, for the rollback to take back out
    private readonly List<(string Id, string PartitionKey)> _written = new();

    // GH-6826: this attempt's claim on the message, until the commit turns it into the Handled record
    private IdempotencyClaim? _claim;
    private Envelope? _claimedEnvelope;
    private DurabilitySettings? _claimSettings;

    public CosmosDbEnvelopeTransaction(Container container, MessageContext context)
    {
        if (context.Storage is CosmosDbMessageStore store)
        {
            _store = store;
            _nodeId = context.Runtime.Options.Durability.AssignedNodeNumber;
            _outgoingOwnerId = context.Runtime.Options.Durability.OutgoingOwnerId;
        }
        else
        {
            throw new InvalidOperationException(
                "This Wolverine application is not using CosmosDb as the backing message persistence");
        }

        _runtime = context.Runtime;
        Container = container;
    }

    public Container Container { get; }

    /// <summary>
    /// GH-6826. Claim the message for this attempt on a lease, by creating a claim document at its inbox identity. A
    /// second copy finds the claim and, while its lease runs, is retried once it ends
    /// (<see cref="IdempotencyLeaseHeldException" />) rather than discarded: the first attempt may yet fail, or its process
    /// may have died. A copy that finds the Handled record is the duplicate (false), and one that finds a claim whose lease
    /// ran out takes it over. Before GH-6826 this created the Handled record up front, so a process that died while the
    /// handler ran left it behind and every redelivery was refused: the message was lost
    /// </summary>
    public async Task<bool> TryMakeEagerIdempotencyCheckAsync(Envelope envelope, DurabilitySettings settings,
        CancellationToken cancellation)
    {
        var id = _store.IdentityFor(envelope);
        var partition = _store.IncomingPartitionKeyFor(envelope);
        var partitionKey = new PartitionKey(partition);

        const int maximumAttempts = 5;
        for (var attempt = 1; attempt <= maximumAttempts; attempt++)
        {
            var now = settings.Clock.GetUtcNow();
            var claim = newClaim(id, partition, envelope, settings, now);

            try
            {
                var created = await Container.CreateItemAsync(claim, partitionKey, cancellationToken: cancellation);
                return claimed(envelope, settings, claim, created.ETag);
            }
            // GH-6306: only a conflict is an existing document. Any other failure propagates as itself
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.Conflict)
            {
            }

            IdempotencyClaim existing;
            try
            {
                var read = await Container.ReadItemAsync<IdempotencyClaim>(id, partitionKey,
                    cancellationToken: cancellation);
                existing = read.Resource;
                existing.ETag = read.ETag;
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                // Given back since the create failed: try again
                continue;
            }

            // The Handled record, or an inbox document of the same identity: a duplicate
            if (existing.DocType != DocumentTypes.IdempotencyClaim) return false;

            if (existing.LeaseExpires > now)
            {
                throw new IdempotencyLeaseHeldException(envelope, existing.LeaseExpires.Value, now);
            }

            // The lease ran out, so the attempt that held it died: take the claim over, unless another copy did first
            try
            {
                var replaced = await Container.ReplaceItemAsync(claim, id, partitionKey,
                    new ItemRequestOptions { IfMatchEtag = existing.ETag }, cancellation);
                return claimed(envelope, settings, claim, replaced.ETag);
            }
            catch (CosmosException e) when (e.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
            {
                // Changed since it was read: look again
            }
        }

        var lastLook = settings.Clock.GetUtcNow();
        throw new IdempotencyLeaseHeldException(envelope, lastLook.Add(settings.IdempotencyLease), lastLook);
    }

    private static IdempotencyClaim newClaim(string id, string partition, Envelope envelope, DurabilitySettings settings,
        DateTimeOffset now)
    {
        var lease = settings.IdempotencyLease > TimeSpan.Zero ? settings.IdempotencyLease : TimeSpan.FromMinutes(5);
        return new IdempotencyClaim
        {
            Id = id,
            PartitionKey = partition,
            EnvelopeId = envelope.Id,
            LeaseExpires = now.Add(lease),

            // Only for CosmosDB to remove a claim no copy ever came back for. The lease is judged by LeaseExpires
            TimeToLive = (int)Math.Min(int.MaxValue, Math.Ceiling(lease.TotalSeconds) + 3600)
        };
    }

    private bool claimed(Envelope envelope, DurabilitySettings settings, IdempotencyClaim claim, string etag)
    {
        claim.ETag = etag;
        lock (_lock)
        {
            _claim = claim;
            _claimedEnvelope = envelope;
            _claimSettings = settings;
        }

        envelope.WasPersistedInInbox = true;
        envelope.Status = EnvelopeStatus.Handled;
        return true;
    }

    public Task PersistOutgoingAsync(Envelope envelope)
    {
        var outgoing = new OutgoingMessage(envelope)
        {
            OwnerId = _outgoingOwnerId
        };

        // GH-6826: written at the commit, not now
        lock (_lock)
        {
            _outgoing.Add(outgoing);
        }

        return Task.CompletedTask;
    }

    public async Task PersistOutgoingAsync(Envelope[] envelopes)
    {
        foreach (var envelope in envelopes)
        {
            await PersistOutgoingAsync(envelope);
        }
    }

    public Task PersistIncomingAsync(Envelope envelope)
    {
        var incoming = new IncomingMessage(envelope, _store);

        // GH-6826: written at the commit, not now
        lock (_lock)
        {
            _incoming.Add(incoming);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// GH-6826. The unit of work's commit, once the handler's own writes are done and before its outgoing messages are
    /// flushed: write the outgoing and scheduled envelopes held so far, then turn the Eager claim into the Handled
    /// record. In that order, so a process that dies in between leaves a claim whose lease runs out and a redelivery
    /// that runs again, rather than a Handled record whose messages were never written
    /// </summary>
    internal async Task CommitAsync(CancellationToken cancellation = default)
    {
        OutgoingMessage[] outgoing;
        IncomingMessage[] incoming;
        IdempotencyClaim? claim;
        Envelope? claimedEnvelope;
        DurabilitySettings? settings;
        lock (_lock)
        {
            outgoing = _outgoing.ToArray();
            incoming = _incoming.ToArray();
            _outgoing.Clear();
            _incoming.Clear();

            claim = _claim;
            claimedEnvelope = _claimedEnvelope;
            settings = _claimSettings;
        }

        foreach (var document in outgoing)
        {
            await Container.UpsertItemAsync(document, new PartitionKey(document.PartitionKey),
                cancellationToken: cancellation);
            track(document.Id, document.PartitionKey);
        }

        foreach (var document in incoming)
        {
            await Container.UpsertItemAsync(document, new PartitionKey(document.PartitionKey),
                cancellationToken: cancellation);
            track(document.Id, document.PartitionKey);
        }

        if (claim != null && claimedEnvelope != null && settings != null)
        {
            await recordHandledAsync(claim, claimedEnvelope, settings, cancellation);
        }

        lock (_lock)
        {
            _written.Clear();
            if (ReferenceEquals(_claim, claim))
            {
                _claim = null;
                _claimedEnvelope = null;
                _claimSettings = null;
            }
        }
    }

    // Replaces this attempt's claim, and only that, with the Handled record
    private async Task recordHandledAsync(IdempotencyClaim claim, Envelope envelope, DurabilitySettings settings,
        CancellationToken cancellation)
    {
        var handled = new IncomingMessage(Envelope.ForPersistedHandled(envelope, settings.Clock.GetUtcNow(), settings),
            _store);
        var partitionKey = new PartitionKey(claim.PartitionKey);

        try
        {
            await Container.ReplaceItemAsync(handled, claim.Id, partitionKey,
                new ItemRequestOptions { IfMatchEtag = claim.ETag }, cancellation);
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // The claim was removed, by its time to live: write the record anyway
            try
            {
                await Container.CreateItemAsync(handled, partitionKey, cancellationToken: cancellation);
            }
            catch (CosmosException conflict) when (conflict.StatusCode == HttpStatusCode.Conflict)
            {
                // Another copy got there first
            }
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            // The handler ran past its lease and another copy took the claim over, so the message may be handled twice.
            // That copy records it when it commits
            _runtime.Logger.LogWarning(
                "The Eager idempotency claim on message {EnvelopeId} at {Destination} was taken over by another copy because its handler ran past the {Lease} idempotency lease, so the message may be handled twice. Raise DurabilitySettings.IdempotencyLease above the handler's longest run",
                envelope.Id, envelope.Destination, settings.IdempotencyLease);
        }
    }

    private void track(string id, string partitionKey)
    {
        lock (_lock)
        {
            _written.Add((id, partitionKey));
        }
    }

    /// <summary>
    /// GH-6827. The attempt failed before its commit finished: the held envelopes are dropped, anything a commit already
    /// wrote is deleted again, and the Eager claim is given back so the retry is not refused as a duplicate of itself
    /// </summary>
    public async ValueTask RollbackAsync()
    {
        (string Id, string PartitionKey)[] written;
        IdempotencyClaim? claim;
        lock (_lock)
        {
            _outgoing.Clear();
            _incoming.Clear();
            written = _written.ToArray();
            _written.Clear();

            claim = _claim;
            _claim = null;
            _claimedEnvelope = null;
            _claimSettings = null;
        }

        foreach (var (id, partitionKey) in written)
        {
            try
            {
                await Container.DeleteItemAsync<object>(id, new PartitionKey(partitionKey));
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                // Already gone
            }
        }

        if (claim != null)
        {
            try
            {
                // Only this attempt's claim, not one another copy took over
                await Container.DeleteItemAsync<object>(claim.Id, new PartitionKey(claim.PartitionKey),
                    new ItemRequestOptions { IfMatchEtag = claim.ETag });
            }
            catch (CosmosException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.PreconditionFailed)
            {
                // Already gone, or no longer ours
            }
        }
    }
}
