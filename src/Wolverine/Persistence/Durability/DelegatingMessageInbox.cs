using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Wolverine.Persistence.Durability;

/// <summary>
/// This is necessary when the Wolverine system has "ancillary" message
/// stores that are in separate databases
/// </summary>
internal class DelegatingMessageInbox : IMessageInbox, IMessageInboxHeartbeat, IDeadLetterFaultStorage,
    IMessageInboxPerDatabaseRelease
{
    private readonly IMessageInbox _inner;
    private readonly MessageStoreCollection _stores;

    private readonly ILogger _logger;

    public DelegatingMessageInbox(IMessageInbox inner, MessageStoreCollection stores, ILogger? logger = null)
    {
        _inner = inner;
        _stores = stores;
        _logger = logger ?? NullLogger.Instance;
    }

    // GH-5171. Same routing as the writes below: Envelope.Store first, then the inner inbox
    internal object CoalescingPartitionFor(Envelope envelope)
    {
        return EnvelopeStoreCoalescing.PartitionFor(envelope, _inner);
    }

    /// <summary>
    /// Each envelope's row lives in the store it came from, so the heartbeat goes to each store with its own
    /// envelopes. A store without the capability is skipped.
    /// </summary>
    public async Task RestartStaleClockAsync(int ownerId, IReadOnlyList<Envelope> envelopes)
    {
        foreach (var group in envelopes.GroupBy(x => x.Store?.Inbox ?? _inner))
        {
            if (group.Key is IMessageInboxHeartbeat heartbeat)
            {
                await heartbeat.RestartStaleClockAsync(ownerId, group.ToArray()).ConfigureAwait(false);
            }
        }
    }

    public Task RescheduleExistingEnvelopeForRetryAsync(Envelope envelope)
    {
        return (envelope.Store?.Inbox ?? _inner).RescheduleExistingEnvelopeForRetryAsync(envelope);
    }

    public Task ScheduleExecutionAsync(Envelope envelope)
    {
        return (envelope.Store?.Inbox ?? _inner).ScheduleExecutionAsync(envelope);
    }

    public Task MoveToDeadLetterStorageAsync(Envelope envelope, Exception? exception)
    {
        return (envelope.Store?.Inbox ?? _inner).MoveToDeadLetterStorageAsync(envelope, exception);
    }

    // GH-5554
    public Task MoveToDeadLetterStorageAsync(Envelope envelope, Exception? exception, DeadLetterFaults faults)
    {
        var inbox = envelope.Store?.Inbox ?? _inner;
        if (inbox is IDeadLetterFaultStorage storage)
        {
            return storage.MoveToDeadLetterStorageAsync(envelope, exception, faults);
        }

        faults.AssertCanCommit();
        return inbox.MoveToDeadLetterStorageAsync(envelope, exception);
    }

    public Task IncrementIncomingEnvelopeAttemptsAsync(Envelope envelope)
    {
        return (envelope.Store?.Inbox ?? _inner).IncrementIncomingEnvelopeAttemptsAsync(envelope);
    }

    public async Task StoreIncomingAsync(Envelope envelope)
    {
        // GH-6458. A multi-tenanted inbox runs its own databases' deferred releases
        if (writeTargetFor(envelope.Store) is { } database)
        {
            await _stores.DeferredReleases.BeforeWriteAsync(database, envelope).ConfigureAwait(false);
        }

        await (envelope.Store?.Inbox ?? _inner).StoreIncomingAsync(envelope).ConfigureAwait(false);
    }

    /// <summary>
    /// GH-6458. The single database a write routed to <paramref name="store" /> (or to the inner inbox) lands in, or null
    /// for a multi-tenanted store, which resolves the tenant's database and runs the deferred release itself
    /// </summary>
    private IMessageStore? writeTargetFor(IMessageStore? store)
    {
        if (!_stores.DeferredReleases.HasPending) return null;

        var target = store ?? _inner as IMessageStore ?? _stores.Main;
        return target is MultiTenantedMessageStore ? null : target;
    }

    /// <summary>
    /// GH-6458. Each database on its own, so one database that is down doesn't keep a rebuilt listener stopped
    /// </summary>
    public async Task<IReadOnlyList<IMessageStore>?> ReleaseIncomingPerDatabaseAsync(int ownerId, Uri receivedAt)
    {
        var databases = await _stores.FindAllAsync().ConfigureAwait(false);
        if (databases.Count < 2) return null;

        return await DeferredInboxReleases.ReleaseEachAsync(_stores.DeferredReleases, databases, ownerId, receivedAt,
            _logger).ConfigureAwait(false);
    }

    // Reached from a batch receipt and, since GH-4319, from the durable local queue's coalesced
    // publish as well -- which is why the grouping below is load-bearing rather than defensive.
    public async Task StoreIncomingAsync(IReadOnlyList<Envelope> envelopes)
    {
        // Route by ancillary store exactly like the single-envelope overload above —
        // this overload used to send the whole batch to the main store, which put
        // ancillary-owned envelopes in the wrong inbox (and mark-as-handled, which DOES
        // route by store, then updated the other database, leaving the misplaced row
        // stuck as Incoming). Surfaced by the GH-3492 durable delivery coalescing;
        // mirrors MarkIncomingEnvelopeAsHandledAsync below (GH-3492).
        var groups = envelopes.GroupBy(x => x.Store).ToList();
        if (groups.Count == 1)
        {
            if (writeTargetFor(groups[0].Key) is { } database)
            {
                await _stores.DeferredReleases.BeforeWriteAsync(database, envelopes).ConfigureAwait(false);
            }

            await (groups[0].Key?.Inbox ?? _inner).StoreIncomingAsync(envelopes);
            return;
        }

        foreach (var group in groups)
        {
            var batch = group.ToList();
            if (writeTargetFor(group.Key) is { } database)
            {
                await _stores.DeferredReleases.BeforeWriteAsync(database, batch).ConfigureAwait(false);
            }

            await (group.Key?.Inbox ?? _inner).StoreIncomingAsync(batch);
        }
    }

    public Task MarkIncomingEnvelopeAsHandledAsync(Envelope envelope)
    {
        return (envelope.Store?.Inbox ?? _inner).MarkIncomingEnvelopeAsHandledAsync(envelope);
    }

    public Task DeleteIncomingEnvelopeAsync(Envelope envelope)
    {
        return (envelope.Store?.Inbox ?? _inner).DeleteIncomingEnvelopeAsync(envelope);
    }

    public async Task MarkIncomingEnvelopeAsHandledAsync(IReadOnlyList<Envelope> envelopes)
    {
        // Going to purposely leave this naive and let the whole thing be retried
        var groups = envelopes.GroupBy(x => x.Store).ToList();
        if (groups.Count == 1)
        {
            await (groups[0].Key?.Inbox ?? _inner).MarkIncomingEnvelopeAsHandledAsync(envelopes);
            return;
        }
        
        foreach (var group in groups)
        {
            await (group.Key?.Inbox ?? _inner).MarkIncomingEnvelopeAsHandledAsync(group.ToList());
        }
    }

    public async Task ReleaseIncomingAsync(int ownerId, Uri receivedAt)
    {
        var databases = await _stores.FindAllAsync();
        foreach (var database in databases)
        {
            await database.Inbox.ReleaseIncomingAsync(ownerId, receivedAt);
        }
    }

    public Task<bool> ExistsAsync(Envelope envelope, CancellationToken cancellation)
    {
        return _inner.ExistsAsync(envelope, cancellation);
    }

    // GH-5049. Forwarded explicitly: the default implementation would answer from ExistsAsync instead
    public Task<bool> IsHandledAsync(Envelope envelope, CancellationToken cancellation)
    {
        var inbox = envelope.Store?.Inbox ?? _inner;
        return inbox.IsHandledAsync(envelope, cancellation);
    }
}