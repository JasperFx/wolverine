using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using ImTools;
using JasperFx;
using JasperFx.Blocks;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.MultiTenancy;
using Microsoft.Extensions.Logging;
using Wolverine.Logging;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;

namespace Wolverine.Persistence.Durability;

public partial class MultiTenantedMessageStore : IMessageStore, IMessageInbox, IMessageInboxPerDatabaseRelease, IMessageOutbox, IMessageStoreAdmin,
    IDeadLetters, ISagaSupport, INodeAgentPersistence, IMessageInboxHeartbeat, IDeadLetterFaultStorage
{
    private readonly ILogger _logger;
    private readonly RetryBlock<IEnvelopeCommand> _retryBlock;
    private readonly IWolverineRuntime _runtime;

    private ImHashMap<string, IMessageStore> _byTenant = ImHashMap<string, IMessageStore>.Empty;

    // GH-6526. Every write to _byTenant, _brakes and _resolutionBrakes happens under this lock, and so does
    // EvictTenant(), so an in-flight lookup or brake can never put an evicted tenant's store or brake back
    private readonly object _cacheLock = new();

    // GH-6526. Stores evicted because their tenant was deregistered, so a write still holding one can't cache a brake
    // for it again
    private ImHashMap<IMessageStore, bool> _evictedStores = ImHashMap<IMessageStore, bool>.Empty;

    // GH-6529. Called with the tenant id whenever a tenant is evicted, so caches outside this store (the EF Core
    // tenanted DbContext builders) can forget it too
    private ImmutableArray<Action<string>> _evictionListeners = ImmutableArray<Action<string>>.Empty;

    // The schema check of each tenant database that a lookup came by. It belongs to the database and not to the
    // tenant or the caller: it takes a lock and many queries, and the callers can be a queue full of messages.
    // Written under _cacheLock; EvictTenant() forgets an orphaned store's check, so a store handed out again is
    // checked again
    private ImHashMap<IMessageStore, Task> _schemaChecks = ImHashMap<IMessageStore, Task>.Empty;
    private bool _initialized;

    // GH-4902. Tenant databases come from the same provider as the main one
    public EnvelopeIdGeneration? PreferredEnvelopeIdGeneration => Main.PreferredEnvelopeIdGeneration;

    public MultiTenantedMessageStore(IMessageStore main, IWolverineRuntime runtime,
        ITenantedMessageSource source)
    {
        _logger = runtime.LoggerFactory.CreateLogger<MultiTenantedMessageStore>();
        _runtime = runtime;
        Source = source;

        _retryBlock = new RetryBlock<IEnvelopeCommand>((command, cancellation) => command.ExecuteAsync(cancellation),
            _logger, runtime.Cancellation);

        Main = main;
    }

    public List<string> TenantIds { get; } = new();

    public void DemoteToAncillary()
    {
        Main.DemoteToAncillary();
    }

    public MessageStoreRole Role => MessageStoreRole.Composite;

    public ITenantedMessageSource Source { get; }

    public Uri Uri => new($"{PersistenceConstants.AgentScheme}://multitenanted");

    public IMessageStore Main { get; }

    public Task<IReadOnlyList<DeadLetterQueueCount>> SummarizeAllAsync(string serviceName, TimeRange range, CancellationToken token)
    {
        throw new NotSupportedException();
    }

    // GH-5209. Dead letters are stored per database, so DeadLetterEnvelopeQuery.TenantId routes to the
    // tenant's database. Without a tenant the original operations stay unsupported here, and the newer
    // operations that report counts work against every database.

    public async Task<DeadLetterEnvelopeResults> QueryAsync(DeadLetterEnvelopeQuery query, CancellationToken token)
    {
        if (query.TenantId.IsEmpty()) throw new NotSupportedException();

        var database = await GetDatabaseAsync(query.TenantId);
        return await database.DeadLetters.QueryAsync(query, token);
    }

    public async Task DiscardAsync(DeadLetterEnvelopeQuery query, CancellationToken token)
    {
        if (query.TenantId.IsEmpty()) throw new NotSupportedException();

        var database = await GetDatabaseAsync(query.TenantId);
        await database.DeadLetters.DiscardAsync(query, token);
    }

    public async Task ReplayAsync(DeadLetterEnvelopeQuery query, CancellationToken token)
    {
        if (query.TenantId.IsEmpty()) throw new NotSupportedException();

        var database = await GetDatabaseAsync(query.TenantId);
        await database.DeadLetters.ReplayAsync(query, token);
    }

    public DeadLetterCapabilities Capabilities => Main.DeadLetters.Capabilities;

    private async Task<IReadOnlyList<IMessageStore>> deadLetterDatabasesFor(DeadLetterEnvelopeQuery query)
    {
        if (query.TenantId.IsNotEmpty())
        {
            return [await GetDatabaseAsync(query.TenantId)];
        }

        return databases().ToList();
    }

    public async Task<IReadOnlyList<DeadLetterGroupSummary>> SummarizeAllAsync(string serviceName,
        DeadLetterSummaryOptions options, CancellationToken token)
    {
        var list = new List<DeadLetterGroupSummary>();
        foreach (var database in await deadLetterDatabasesFor(options.Query))
        {
            list.AddRange(await database.DeadLetters.SummarizeAllAsync(serviceName, options, token));
        }

        return list;
    }

    private async Task<DeadLetterOperationResult> executeOnDeadLettersAsync(DeadLetterEnvelopeQuery query,
        Func<IDeadLetters, Task<DeadLetterOperationResult>> operation)
    {
        DeadLetterOperationResult? result = null;
        foreach (var database in await deadLetterDatabasesFor(query))
        {
            var one = await operation(database.DeadLetters);
            result = result == null ? one : result.Add(one);
        }

        return result ?? new DeadLetterOperationResult(0);
    }

    public Task<DeadLetterOperationResult> ReplayMatchingAsync(DeadLetterEnvelopeQuery query, CancellationToken token)
    {
        return executeOnDeadLettersAsync(query, x => x.ReplayMatchingAsync(query, token));
    }

    public Task<DeadLetterOperationResult> DiscardMatchingAsync(DeadLetterEnvelopeQuery query, CancellationToken token)
    {
        return executeOnDeadLettersAsync(query, x => x.DiscardMatchingAsync(query, token));
    }

    public Task<DeadLetterOperationResult> ArchiveMatchingAsync(DeadLetterEnvelopeQuery query, CancellationToken token)
    {
        return executeOnDeadLettersAsync(query, x => x.ArchiveMatchingAsync(query, token));
    }

    public Task<DeadLetterOperationResult> RestoreMatchingAsync(DeadLetterEnvelopeQuery query, CancellationToken token)
    {
        return executeOnDeadLettersAsync(query, x => x.RestoreMatchingAsync(query, token));
    }

    public Task EditAndReplayAsync(Guid envelopeId, byte[] newBody, CancellationToken token)
    {
        throw new NotSupportedException();
    }

    public async Task<DeadLetterEnvelope?> DeadLetterEnvelopeByIdAsync(Guid id, string? tenantId = null)
    {
        if (tenantId is not null)
        {
            var database = await GetDatabaseAsync(tenantId);
            return await database.DeadLetters.DeadLetterEnvelopeByIdAsync(id);
        }

        foreach (var database in databases())
        {
            var deadLetterEnvelope = await database.DeadLetters.DeadLetterEnvelopeByIdAsync(id);
            if (deadLetterEnvelope != null)
            {
                return deadLetterEnvelope;
            }
        }

        return null;
    }

    async Task IMessageInbox.ScheduleExecutionAsync(Envelope envelope)
    {
        var database = await GetDatabaseAsync(envelope.TenantId);
        await database.Inbox.ScheduleExecutionAsync(envelope);
    }

    async Task IMessageInbox.MoveToDeadLetterStorageAsync(Envelope envelope, Exception? exception)
    {
        var database = await GetDatabaseAsync(envelope.TenantId);
        await database.Inbox.MoveToDeadLetterStorageAsync(envelope, exception);
    }

    // GH-5554: the faults go in the tenant database the dead letter goes in
    async Task IDeadLetterFaultStorage.MoveToDeadLetterStorageAsync(Envelope envelope, Exception? exception,
        DeadLetterFaults faults)
    {
        var database = await GetDatabaseAsync(envelope.TenantId);
        if (database.Inbox is IDeadLetterFaultStorage storage)
        {
            await storage.MoveToDeadLetterStorageAsync(envelope, exception, faults);
            return;
        }

        faults.AssertCanCommit();
        await database.Inbox.MoveToDeadLetterStorageAsync(envelope, exception);
    }

    async Task IMessageInbox.IncrementIncomingEnvelopeAttemptsAsync(Envelope envelope)
    {
        var database = await GetDatabaseAsync(envelope.TenantId);
        await database.Inbox.IncrementIncomingEnvelopeAttemptsAsync(envelope);
    }

    async Task IMessageInbox.StoreIncomingAsync(Envelope envelope)
    {
        IMessageStore database;
        try
        {
            database = await resolveForInboxWriteAsync(envelope.TenantId);
        }
        catch (Exception e)
        {
            // GH-5218. The batch overload has treated an unresolvable tenant as tenant-scoped since GH-4435,
            // but this overload resolved OUTSIDE its tenant handling, so the raw resolution failure missed
            // DurableReceiver's IncludesMainStore check and paused the listener for every tenant. The batch
            // receive path falls back to this overload too, so it was reachable from both.
            //
            // The default tenant always resolves to Main without touching the tenant source, so anything
            // that throws here is scoped to this one tenant.
            throw new TenantedInboxWriteException([envelope], false, [e]);
        }

        // The main store's failures propagate untouched: the receiver pauses for inbox recovery on
        // those, which is the behavior this path has always had.
        if (ReferenceEquals(database, Main))
        {
            await DeferredReleases.BeforeWriteAsync(database, envelope);
            await database.Inbox.StoreIncomingAsync(envelope);
            return;
        }

        // GH-4659. A deferred envelope comes straight back from the broker, so while this tenant's
        // database is down its stranded messages spin as fast as the database can refuse a connection.
        // Refuse for free instead: no connection, no socket, no log line per turn.
        var brake = brakeFor(database);
        if (!brake.TryEnter())
        {
            throw new TenantedInboxWriteException([envelope], false,
                [new TenantDatabaseBrakedException(envelope.TenantId)]);
        }

        try
        {
            await DeferredReleases.BeforeWriteAsync(database, envelope);
            await database.Inbox.StoreIncomingAsync(envelope);
            brake.Release();
        }
        catch (DuplicateIncomingEnvelopeException)
        {
            // GH-4435. Never wrap this -- DurableReceiver's deduplication path keys off the exact type.
            // A duplicate still proves the database answered, so it releases the brake.
            brake.Release();
            throw;
        }
        catch (Exception e)
        {
            brake.Trip();

            // GH-4435. Mark the failure tenant-scoped so the receiver defers this one envelope back to
            // the broker instead of pausing a listener that serves every other tenant.
            throw new TenantedInboxWriteException([envelope], false, [e]);
        }
    }

    // GH-4659. Keyed on the store instance rather than the tenant id: many tenant ids can resolve to one
    // database, and a brake belongs to the database that is actually down. _byTenant is AddOrUpdate-only
    // with no eviction, so a store handle is stable for the life of the host.
    private ImHashMap<IMessageStore, TenantWriteBrake> _brakes = ImHashMap<IMessageStore, TenantWriteBrake>.Empty;

    private TenantWriteBrake brakeFor(IMessageStore store)
    {
        if (_brakes.TryFind(store, out var brake))
        {
            return brake;
        }

        lock (_cacheLock)
        {
            if (_brakes.TryFind(store, out brake)) return brake;

            brake = new TenantWriteBrake(_runtime.DurabilitySettings.TenantWriteBrakeCycle);

            // A write that resolved the store before its tenant was evicted still gets a brake, just not a cached one
            if (!_evictedStores.Contains(store))
            {
                _brakes = _brakes.AddOrUpdate(store, brake);
            }

            return brake;
        }
    }

    // GH-5218. The GH-4659 brake above is keyed on the RESOLVED store, so it can never engage for a tenant
    // that does not resolve at all -- and resolution can be the expensive part (Source.FindAsync may call a
    // secrets service or open a connection, and MigrateAsync certainly does). A deferred envelope for such
    // a tenant comes straight back from the broker, so hold resolution attempts for that tenant id for one
    // cycle after a failure, letting exactly one probe through per cycle, the same way the store brake does.
    private ImHashMap<string, TenantWriteBrake> _resolutionBrakes = ImHashMap<string, TenantWriteBrake>.Empty;

    private TenantWriteBrake resolutionBrakeFor(string tenantId)
    {
        if (_resolutionBrakes.TryFind(tenantId, out var brake))
        {
            return brake;
        }

        lock (_cacheLock)
        {
            if (_resolutionBrakes.TryFind(tenantId, out brake)) return brake;

            brake = new TenantWriteBrake(_runtime.DurabilitySettings.TenantWriteBrakeCycle);

            // GH-6526: never cache one again for a deregistered tenant
            if (!_runtime.Options.RemovedTenants.Contains(tenantId))
            {
                _resolutionBrakes = _resolutionBrakes.AddOrUpdate(tenantId, brake);
            }

            return brake;
        }
    }

    /// <summary>
    /// GH-5218. Resolve the store for an incoming write, refusing for free while this tenant id is in the
    /// cool-down that follows a failed resolution. A store that is already cached never touches the brake.
    /// </summary>
    private async ValueTask<IMessageStore> resolveForInboxWriteAsync(string? tenantId)
    {
        // The fast paths in GetDatabaseAsync never throw: the default tenant and the cached stores
        if (tenantId.IsDefaultTenant() || tenantId!.EqualsIgnoreCase(TransportConstants.Default) ||
            tenantId!.EqualsIgnoreCase(StorageConstants.Main) || _byTenant.TryFind(tenantId!, out _))
        {
            return await GetDatabaseAsync(tenantId);
        }

        var brake = resolutionBrakeFor(tenantId!);
        if (!brake.TryEnter())
        {
            throw new TenantDatabaseBrakedException(tenantId);
        }

        try
        {
            var store = await GetDatabaseAsync(tenantId);
            brake.Release();
            return store;
        }
        catch (Exception)
        {
            brake.Trip();
            throw;
        }
    }

    async Task IMessageInbox.StoreIncomingAsync(IReadOnlyList<Envelope> envelopes)
    {
        // GH-4435. Group by the RESOLVED store rather than by tenant id. Many tenant ids map to one
        // database -- null/"*default*"/"main" all resolve to Main -- and grouping by tenant id pushed
        // those batches down the multi-group path even when a single database owned every envelope.
        var groups = new Dictionary<IMessageStore, List<Envelope>>();
        var failures = new List<Exception>();
        var unpersisted = new List<Envelope>();

        foreach (var byTenant in envelopes.GroupBy(x => x.TenantId))
        {
            IMessageStore store;

            try
            {
                store = await resolveForInboxWriteAsync(byTenant.Key);
            }
            catch (TenantDatabaseBrakedException e)
            {
                // GH-5218. Held back without calling the tenant source. The failure that tripped the brake
                // was already logged below, so don't log one more Error per redelivery.
                failures.Add(e);
                unpersisted.AddRange(byTenant);
                continue;
            }
            catch (Exception e)
            {
                // GH-4435. This used to log-and-skip UnknownTenantIdException, which meant envelopes for an
                // unresolvable tenant were never stored AND never reported -- the caller took the clean
                // return as success and acked them, so they were simply gone. An unresolvable tenant is now
                // a tenant-scoped failure like any other: the envelopes are deferred back to the broker and
                // the misconfiguration stays visible instead of eating messages.
                //
                // Catching the typed exception never covered the common case anyway: a StaticTenantSource
                // throws ArgumentOutOfRangeException for an unregistered tenant, not UnknownTenantIdException.
                //
                // Resolution also reaches the network on its own (Source.FindAsync, and the MigrateAsync
                // behind it), so a genuine outage can surface here rather than on the write below.
                _logger.LogError(e,
                    "Unable to resolve the message store for tenant {TenantId}; {Count} incoming envelope(s) were not stored",
                    byTenant.Key, byTenant.Count());

                failures.Add(e);
                unpersisted.AddRange(byTenant);
                continue;
            }

            if (groups.TryGetValue(store, out var list))
            {
                list.AddRange(byTenant);
            }
            else
            {
                groups[store] = byTenant.ToList();
            }
        }

        if (failures.Count == 0 && groups.Count == 1)
        {
            // One database owns the whole batch, so skip the per-group bookkeeping below and await it
            // directly.
            var (store, batch) = groups.First();

            // The main store's failures propagate untouched: the receiver pauses for inbox recovery on
            // those, which is the behavior this path has always had.
            if (ReferenceEquals(store, Main))
            {
                await DeferredReleases.BeforeWriteAsync(store, batch);
                await store.Inbox.StoreIncomingAsync(batch);
                return;
            }

            // GH-4659. This path needs the brake more than any other one does. As the comment below says,
            // a stranded tenant's message -- and every redelivery of a deferred one -- usually arrives on
            // its own, so the whole batch resolves to that single tenant store and lands right here. A
            // brake that covered only the per-group loop would have missed the spin it was written for.
            var singleBrake = brakeFor(store);
            if (!singleBrake.TryEnter())
            {
                throw new TenantedInboxWriteException(batch, false,
                    [new TenantDatabaseBrakedException(batch[0].TenantId)]);
            }

            try
            {
                await DeferredReleases.BeforeWriteAsync(store, batch);
                await store.Inbox.StoreIncomingAsync(batch);
                singleBrake.Release();
            }
            catch (DuplicateIncomingEnvelopeException)
            {
                // GH-4435. Never wrap this -- DurableReceiver's deduplication path keys off the exact type.
                // A duplicate still proves the database answered, so it releases the brake.
                singleBrake.Release();
                throw;
            }
            catch (Exception e)
            {
                singleBrake.Trip();

                // GH-4658. This used to escape RAW, and a raw exception misses the IncludesMainStore check
                // in DurableReceiver: one tenant's database being down paused the listener for every other
                // tenant, which is the exact thing the rest of GH-4435 exists to prevent.
                //
                // With a broker in front this is the COMMON case rather than an edge. A stranded tenant's
                // message usually arrives on its own, and so does every redelivery of a deferred one, so
                // the whole batch resolves to that one tenant's store. Which meant whether a tenant outage
                // paused the listener came down to nothing but batch composition.
                //
                // Nothing committed, so nothing is stamped WasPersistedInInbox -- the receiver's
                // per-envelope fallback has to re-attempt every one of these.
                throw new TenantedInboxWriteException(batch, false, [e]);
            }

            return;
        }

        var duplicates = new List<Envelope>();
        var includesMainStore = false;

        foreach (var pair in groups)
        {
            // GH-4659. Main is never braked: a failure there pauses the listener for inbox recovery, which
            // is its own back-off, and holding it back would delay the recovery probe itself.
            var isMain = ReferenceEquals(pair.Key, Main);
            var brake = isMain ? null : brakeFor(pair.Key);

            if (brake is { } held && !held.TryEnter())
            {
                failures.Add(new TenantDatabaseBrakedException(pair.Value[0].TenantId));
                unpersisted.AddRange(pair.Value);
                continue;
            }

            try
            {
                await DeferredReleases.BeforeWriteAsync(pair.Key, pair.Value);
                await pair.Key.Inbox.StoreIncomingAsync(pair.Value);
                brake?.Release();

                // GH-4435. The caller decides what to ack from the exception below, and it re-runs the
                // whole batch through the per-envelope path. An envelope whose group DID commit must not
                // be stored a second time there -- that reads as a duplicate, and a duplicate is settled
                // at the listener WITHOUT ever being handled. See DurableReceiver.receiveOneAsync.
                foreach (var envelope in pair.Value) envelope.WasPersistedInInbox = true;
            }
            catch (DuplicateIncomingEnvelopeException e)
            {
                // A store's batched insert is all-or-nothing, so nothing in this group landed.
                // A duplicate still proves the database answered, so it releases the brake.
                brake?.Release();
                duplicates.AddRange(e.Duplicates);
                unpersisted.AddRange(pair.Value);
            }
            catch (Exception e)
            {
                brake?.Trip();
                failures.Add(e);
                unpersisted.AddRange(pair.Value);

                if (isMain)
                {
                    includesMainStore = true;
                }
            }
        }

        // GH-4435. These used to be posted to a RetryBlock, which never rethrows: the caller saw a clean
        // return, acked the whole batch, and handed envelopes that had never been stored to the handler
        // pipeline. A failure has to reach DurableReceiver for it to settle anything correctly.
        if (failures.Count > 0)
        {
            throw new TenantedInboxWriteException(unpersisted, includesMainStore, failures);
        }

        if (duplicates.Count > 0)
        {
            throw new DuplicateIncomingEnvelopeException(duplicates);
        }
    }

    public async Task<bool> ExistsAsync(Envelope envelope, CancellationToken cancellation)
    {
        var database = await GetDatabaseAsync(envelope.TenantId);
        return await database.Inbox.ExistsAsync(envelope, cancellation);
    }

    // GH-5049. Forwarded to the tenant's database explicitly: the default implementation would answer from
    // ExistsAsync instead
    public async Task<bool> IsHandledAsync(Envelope envelope, CancellationToken cancellation)
    {
        var database = await GetDatabaseAsync(envelope.TenantId);
        return await database.Inbox.IsHandledAsync(envelope, cancellation);
    }

    async Task IMessageInbox.RescheduleExistingEnvelopeForRetryAsync(Envelope envelope)
    {
        var database = await GetDatabaseAsync(envelope.TenantId);
        await database.Inbox.RescheduleExistingEnvelopeForRetryAsync(envelope);
    }

    async Task IMessageInbox.MarkIncomingEnvelopeAsHandledAsync(Envelope envelope)
    {
        var database = await GetDatabaseAsync(envelope.TenantId);
        await database.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);
    }

    async Task IMessageInbox.DeleteIncomingEnvelopeAsync(Envelope envelope)
    {
        var database = await GetDatabaseAsync(envelope.TenantId);
        await database.Inbox.DeleteIncomingEnvelopeAsync(envelope);
    }

    // GH-4435. Group by the RESOLVED store, and stop swallowing a tenant that cannot be resolved. A
    // skipped group left its rows Incoming, owned by a node that had already handled them, so the
    // recovery sweep re-offered the messages and they were handled twice -- duplicate work reported to
    // the caller as success. (The log message here even said "store incoming envelopes", copy-pasted
    // from StoreIncomingAsync, so the one clue it did leave pointed at the wrong method.)
    //
    // Safe to propagate, because both callers already expect it: InboxCompletionCoalescer documents this
    // as "May throw; a failure falls back to markOne per envelope", and DurableReceiver's _markAsHandled
    // RetryBlock retries. Per-envelope is the correct fallback here -- it resolves each tenant on its own.
    public async Task MarkIncomingEnvelopeAsHandledAsync(IReadOnlyList<Envelope> envelopes)
    {
        var groups = new Dictionary<IMessageStore, List<Envelope>>();
        var failures = new List<Exception>();

        foreach (var byTenant in envelopes.GroupBy(x => x.TenantId))
        {
            IMessageStore store;

            try
            {
                store = await GetDatabaseAsync(byTenant.Key);
            }
            catch (Exception e)
            {
                _logger.LogError(e,
                    "Unable to resolve the message store for tenant {TenantId}; {Count} envelope(s) were not marked as handled",
                    byTenant.Key, byTenant.Count());
                failures.Add(e);
                continue;
            }

            if (groups.TryGetValue(store, out var list))
            {
                list.AddRange(byTenant);
            }
            else
            {
                groups[store] = byTenant.ToList();
            }
        }

        if (failures.Count == 0 && groups.Count == 1)
        {
            var single = groups.First();
            await single.Key.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelopes);
            return;
        }

        foreach (var pair in groups)
        {
            try
            {
                await pair.Key.Inbox.MarkIncomingEnvelopeAsHandledAsync(pair.Value);
            }
            catch (Exception e)
            {
                failures.Add(e);
            }
        }

        if (failures.Count > 0)
        {
            throw failures.Count == 1 ? failures[0] : new AggregateException(failures);
        }
    }

    /// <summary>
    /// F19. Every tenant database runs its own stale sweep, so every tenant database needs the heartbeat too.
    /// Without this, a <see cref="DurableReceiver" /> behind a composite store built no heartbeat at all, and with
    /// <see cref="DurabilitySettings.InboxStaleTime" /> set a handler that outlived it -- tenanted or not -- had its
    /// row released underneath it and ran a second time on another node. Each envelope's clock is restarted in the
    /// database that holds its row. A database that refuses does not stop the others; the receiver retries all of
    /// them on its next tick.
    /// </summary>
    async Task IMessageInboxHeartbeat.RestartStaleClockAsync(int ownerId, IReadOnlyList<Envelope> envelopes)
    {
        if (envelopes.Count == 0) return;

        var groups = new Dictionary<IMessageStore, List<Envelope>>();
        List<Exception>? failures = null;

        foreach (var byTenant in envelopes.GroupBy(x => x.TenantId))
        {
            try
            {
                var store = await GetDatabaseAsync(byTenant.Key);
                if (groups.TryGetValue(store, out var list))
                {
                    list.AddRange(byTenant);
                }
                else
                {
                    groups[store] = byTenant.ToList();
                }
            }
            catch (Exception e)
            {
                (failures ??= new List<Exception>()).Add(e);
            }
        }

        foreach (var (store, batch) in groups)
        {
            if (store.Inbox is not IMessageInboxHeartbeat heartbeat) continue;

            try
            {
                await heartbeat.RestartStaleClockAsync(ownerId, batch);
            }
            catch (Exception e)
            {
                (failures ??= new List<Exception>()).Add(e);
            }
        }

        if (failures != null)
        {
            throw failures.Count == 1 ? failures[0] : new AggregateException(failures);
        }
    }

    Task IMessageInbox.ReleaseIncomingAsync(int ownerId, Uri receivedAt)
    {
        return executeOnAllAsync(d => d.Inbox.ReleaseIncomingAsync(ownerId, receivedAt));
    }

    /// <summary>
    /// GH-6458. The rebuilt receivers' releases that could not be made in one of these databases, run before the next
    /// inbox write there. Shared with every other inbox of the runtime by <see cref="MessageStoreCollection" />.
    /// </summary>
    internal DeferredInboxReleases DeferredReleases { get; set; } = new();

    async Task<IReadOnlyList<IMessageStore>?> IMessageInboxPerDatabaseRelease.ReleaseIncomingPerDatabaseAsync(
        int ownerId, Uri receivedAt)
    {
        var all = databases().ToArray();
        if (all.Length < 2) return null;

        return await DeferredInboxReleases.ReleaseEachAsync(DeferredReleases, all, ownerId, receivedAt, _logger);
    }

    Task<IReadOnlyList<Envelope>> IMessageOutbox.LoadOutgoingAsync(Uri destination)
    {
        throw new NotSupportedException();
    }

    async Task IMessageOutbox.StoreOutgoingAsync(Envelope envelope, int ownerId)
    {
        var database = await GetDatabaseAsync(envelope.TenantId);
        await database.Outbox.StoreOutgoingAsync(envelope, ownerId);
    }

    // GH-4319 split a coalesced outbox batch by tenant so it never reached the wrong database. GH-4435
    // finishes the job: group by the RESOLVED store (many tenants share one database), and stop
    // swallowing a tenant that cannot be resolved. That skip was the worst of this family -- the
    // outgoing envelopes were never persisted, so the messages were simply never sent, and the caller
    // was told the write succeeded.
    //
    // Safe to propagate: the caller is DurableSendingAgent's EnvelopeStoreCoalescer, which catches a
    // failed batch and falls back to storing one envelope at a time (see coalesced_envelope_storage_4319),
    // and that per-envelope path resolves each tenant on its own.
    async Task IMessageOutbox.StoreOutgoingAsync(IReadOnlyList<Envelope> envelopes, int ownerId)
    {
        var groups = new Dictionary<IMessageStore, List<Envelope>>();
        var failures = new List<Exception>();

        foreach (var byTenant in envelopes.GroupBy(x => x.TenantId))
        {
            IMessageStore store;

            try
            {
                store = await GetDatabaseAsync(byTenant.Key);
            }
            catch (Exception e)
            {
                _logger.LogError(e,
                    "Unable to resolve the message store for tenant {TenantId}; {Count} outgoing envelope(s) were not stored",
                    byTenant.Key, byTenant.Count());
                failures.Add(e);
                continue;
            }

            if (groups.TryGetValue(store, out var list))
            {
                list.AddRange(byTenant);
            }
            else
            {
                groups[store] = byTenant.ToList();
            }
        }

        if (failures.Count == 0 && groups.Count == 1)
        {
            var single = groups.First();
            await single.Key.Outbox.StoreOutgoingAsync(envelopes, ownerId);
            return;
        }

        foreach (var pair in groups)
        {
            try
            {
                await pair.Key.Outbox.StoreOutgoingAsync(pair.Value, ownerId);
            }
            catch (Exception e)
            {
                failures.Add(e);
            }
        }

        if (failures.Count > 0)
        {
            throw failures.Count == 1 ? failures[0] : new AggregateException(failures);
        }
    }

    // GH-4435. The outbox twin of StoreIncomingAsync, and it had the same defect: each group went to the
    // _retryBlock, which never rethrows, so a delete that never happened was reported as success. An
    // undeleted outgoing row is re-sent by recovery, so the symptom here is duplicate delivery rather
    // than loss -- quieter, but the same swallow.
    //
    // Propagating is safe precisely BECAUSE every caller already retries: DurableSendingAgent wraps this
    // in its own RetryBlock<Envelope[]> and in executeWithRetriesAsync. The inner block was not a second
    // line of defense, it was defeating the caller's.
    async Task IMessageOutbox.DeleteOutgoingAsync(Envelope[] envelopes)
    {
        var groups = new Dictionary<IMessageStore, List<Envelope>>();
        var failures = new List<Exception>();

        foreach (var byTenant in envelopes.GroupBy(x => x.TenantId))
        {
            IMessageStore store;

            try
            {
                store = await GetDatabaseAsync(byTenant.Key);
            }
            catch (Exception e)
            {
                _logger.LogError(e,
                    "Unable to resolve the message store for tenant {TenantId} while deleting outgoing envelopes",
                    byTenant.Key);
                failures.Add(e);
                continue;
            }

            if (groups.TryGetValue(store, out var list))
            {
                list.AddRange(byTenant);
            }
            else
            {
                groups[store] = byTenant.ToList();
            }
        }

        if (failures.Count == 0 && groups.Count == 1)
        {
            var single = groups.First();
            await single.Key.Outbox.DeleteOutgoingAsync(envelopes);
            return;
        }

        foreach (var pair in groups)
        {
            try
            {
                await pair.Key.Outbox.DeleteOutgoingAsync(pair.Value.ToArray());
            }
            catch (Exception e)
            {
                failures.Add(e);
            }
        }

        if (failures.Count > 0)
        {
            throw failures.Count == 1 ? failures[0] : new AggregateException(failures);
        }
    }

    async Task IMessageOutbox.DeleteOutgoingAsync(Envelope envelope)
    {
        var database = await GetDatabaseAsync(envelope.TenantId);
        await database.Outbox.DeleteOutgoingAsync(envelope);
    }

    async Task IMessageOutbox.DiscardAndReassignOutgoingAsync(Envelope[] discards, Envelope[] reassigned, int nodeId)
    {
        var discardGroups = discards.GroupBy(x => x.TenantId ?? TransportConstants.Default).ToArray();
        var reassignedGroups = reassigned.GroupBy(x => x.TenantId ?? TransportConstants.Default).ToArray();

        var dict = new Dictionary<string, DiscardAndReassignOutgoingAsyncGroup>();

        foreach (var group in discardGroups)
        {
            try
            {
                var database = await GetDatabaseAsync(group.Key);
                var command = new DiscardAndReassignOutgoingAsyncGroup(database, nodeId);
                dict[group.Key] = command;

                command.AddDiscards(group);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error trying to resolve a tenant database for {TenantId}", group.Key);
            }
        }

        foreach (var group in reassignedGroups)
        {
            if (dict.TryGetValue(group.Key, out var command))
            {
                command.AddReassigns(group);
            }
            else
            {
                try
                {
                    var database = await GetDatabaseAsync(group.Key);
                    command = new DiscardAndReassignOutgoingAsyncGroup(database, nodeId);
                    dict[group.Key] = command;

                    command.AddReassigns(group);
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Error trying to resolve a tenant database for {TenantId}", group.Key);
                }
            }
        }

        foreach (var value in dict.Values) await _retryBlock.PostAsync(value);
    }

    public async Task ReassignIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        string tenantId = null!;
        try
        {
            tenantId = incoming.Select(x => x.TenantId).Distinct().Single()!;
        }
        catch (Exception)
        {
            throw new ArgumentOutOfRangeException(nameof(incoming),
                "Invalid in this case to use a mixed bag of tenanted envelopes");
        }

        var database = await GetDatabaseAsync(tenantId);
        await database.ReassignIncomingAsync(ownerId, incoming);
    }

    public async Task ReleaseClaimedIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        foreach (var tenant in incoming.GroupBy(x => x.TenantId))
        {
            var database = await GetDatabaseAsync(tenant.Key!);
            await database.ReleaseClaimedIncomingAsync(ownerId, tenant.ToArray());
        }
    }

    // GH-7151
    public async Task ReassignClaimedIncomingAsync(int fromOwnerId, int toOwnerId, IReadOnlyList<Envelope> incoming)
    {
        foreach (var tenant in incoming.GroupBy(x => x.TenantId))
        {
            var database = await GetDatabaseAsync(tenant.Key!);
            await database.ReassignClaimedIncomingAsync(fromOwnerId, toOwnerId, tenant.ToArray());
        }
    }

    public async Task<IReadOnlyList<Envelope>> TryClaimIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        if (incoming.Count == 0) return Array.Empty<Envelope>();

        string tenantId = null!;
        try
        {
            tenantId = incoming.Select(x => x.TenantId).Distinct().Single()!;
        }
        catch (Exception)
        {
            throw new ArgumentOutOfRangeException(nameof(incoming),
                "Invalid in this case to use a mixed bag of tenanted envelopes");
        }

        var database = await GetDatabaseAsync(tenantId);
        return await database.TryClaimIncomingAsync(ownerId, incoming);
    }

    public string Name { get; } = null!;
    public void PromoteToMain(IWolverineRuntime runtime)
    {
        // Nothing here. 
    }

    public async Task<IReadOnlyList<Envelope>> LoadPageOfGloballyOwnedIncomingAsync(Uri listenerAddress, int limit)
    {
        // Really just here for diagnostics
        var list = new List<Envelope>();
        foreach (var database in databases())
            list.AddRange(await database.LoadPageOfGloballyOwnedIncomingAsync(listenerAddress, limit));

        return list;
    }

    // GH-7132. The owners in any of the databases
    public async Task<IReadOnlyList<int>> FindOwnersOfIncomingAsync(Uri receivedAt, CancellationToken token)
    {
        var owners = new HashSet<int>();
        foreach (var database in databases())
        {
            owners.UnionWith(await database.FindOwnersOfIncomingAsync(receivedAt, token));
        }

        return owners.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        if (HasDisposed)
        {
            return;
        }

        foreach (var database in databases())
        {
            try
            {
                await database.DisposeAsync();
            }
            // ReSharper disable once EmptyGeneralCatchClause
            catch (Exception)
            {
            }
        }

        HasDisposed = true;
    }

    public void Initialize(IWolverineRuntime runtime)
    {
#pragma warning disable VSTHRD002 // Avoid problematic synchronous waits
        InitializeAsync(runtime).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002 // Avoid problematic synchronous waits
    }

    public bool HasDisposed { get; private set; }
    public IMessageInbox Inbox => this;
    public IMessageOutbox Outbox => this;
    public IDeadLetters DeadLetters => this;
    // GH-5167. ScheduledMessageQuery.TenantId routes to the tenant's database; without one, scheduled message
    // management works against the main database as it always has
    public IScheduledMessages ScheduledMessages => new TenantRoutedScheduledMessages(this);
    public INodeAgentPersistence Nodes => this;

    // Multi-tenant store delegates dynamic-listener registration to the main
    // store. Listener URIs aren't tenant-scoped - registering the same URI
    // across tenants would create duplicate listeners - so the master is
    // authoritative for the registry.
    public IListenerStore Listeners => Main.Listeners;

    // Recurring-message tracking is cluster-level bookkeeping owned by the single recurring
    // agent, which publishes through the main store — same reasoning as the listener registry
    // above: the master is authoritative, per-tenant rows would be duplicates.
    public IRecurringMessageStore RecurringMessages => Main.RecurringMessages;

    // GH-6256. The actor registry lives in the main database, with a tenant_id column, even with a database per tenant
    public Wolverine.Actors.IActorStore Actors => Main.Actors;

    // GH-3475. A broker's handle on a natively scheduled message is bookkeeping about the broker, not tenant data, so
    // it lives in the main store with the tenant id as a column
    public INativeScheduledMessageStore NativeScheduledMessages => Main.NativeScheduledMessages;

    // Logical deduplication claims live in the main store, as [DeduplicatedWithResponse] claims already do.
    // Left at the interface default, every [Deduplicated] chain threw on its first keyed message.
    public IDeduplicationStore Deduplication => Main.Deduplication;

    public IMessageStoreAdmin Admin => this;

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "DatabaseDescriptor(subject) reads subject's runtime-type properties for diagnostic reporting. Trimmed-away properties on MultiTenantedMessageStore are silently omitted, which is acceptable for this diagnostic surface.")]
    public DatabaseDescriptor Describe()
    {
        return new DatabaseDescriptor(this)
        {
            DatabaseName = "nullo", Engine = "nullo"
        };
    }

    public Task DrainAsync()
    {
        return executeOnAllAsync(d => d.DrainAsync());
    }

    public IAgent StartScheduledJobs(IWolverineRuntime runtime)
    {
        // TODO -- need to start ancillary stores too.
        // and probably refresh all
        return new CompositeAgent(new Uri("internal://scheduledjobs"),
            Source.AllActive().Select(x => x.StartScheduledJobs(runtime)));
    }

    Task IMessageStoreAdmin.DeleteAllHandledAsync()
    {
        return executeOnAllAsync(d => d.Admin.DeleteAllHandledAsync());
    }

    Task IMessageStoreAdmin.ClearAllAsync()
    {
        return executeOnAllAsync(d => d.Admin.ClearAllAsync());
    }

    Task IMessageStoreAdmin.RebuildAsync()
    {
        return executeOnAllAsync(d => d.Admin.RebuildAsync());
    }

    async Task<PersistedCounts> IMessageStoreAdmin.FetchCountsAsync()
    {
        var counts = new PersistedCounts();

        foreach (var database in databases())
        {
            var db = await database.Admin.FetchCountsAsync();
            counts.Tenants[database.Name] = db;
            counts.Add(db);
        }

        return counts;
    }

    async Task<IReadOnlyList<Envelope>> IMessageStoreAdmin.AllIncomingAsync()
    {
        var list = new List<Envelope>();

        foreach (var database in databases())
        {
            var envelopes = await database.Admin.AllIncomingAsync();
            list.AddRange(envelopes);
        }

        return list;
    }

    async Task<IReadOnlyList<Envelope>> IMessageStoreAdmin.AllOutgoingAsync()
    {
        var list = new List<Envelope>();

        foreach (var database in databases())
        {
            var envelopes = await database.Admin.AllOutgoingAsync();
            list.AddRange(envelopes);
        }

        return list;
    }

    Task IMessageStoreAdmin.ReleaseAllOwnershipAsync()
    {
        return executeOnAllAsync(d => d.Admin.ReleaseAllOwnershipAsync());
    }

    Task IMessageStoreAdmin.ReleaseAllOwnershipAsync(int ownerId)
    {
        return executeOnAllAsync(async d =>
        {
            try
            {
                await d.Admin.ReleaseAllOwnershipAsync(ownerId);
            }
            catch (ObjectDisposedException)
            {
                // Can happen when the host is disposed without going through a clean
                // StopAsync()
            }
        });
    }

    Task IMessageStoreAdmin.CheckConnectivityAsync(CancellationToken token)
    {
        return executeOnAllAsync(d => d.Admin.CheckConnectivityAsync(token));
    }

    Task IMessageStoreAdmin.AssertStorageExistsAsync(CancellationToken token)
    {
        return executeOnAllAsync(d => d.Admin.AssertStorageExistsAsync(token));
    }

    Task IMessageStoreAdmin.AssertStorageProvisionedAsync(CancellationToken token)
    {
        return executeOnAllAsync(d => d.Admin.AssertStorageProvisionedAsync(token));
    }

    Task IMessageStoreAdmin.MigrateAsync()
    {
        return migrateAsync(null);
    }

    Task IMessageStoreAdmin.MigrateAsync(AutoCreate? overrideAutoCreate)
    {
        return migrateAsync(overrideAutoCreate);
    }

    private async Task migrateAsync(AutoCreate? overrideAutoCreate)
    {
        if (!_initialized)
        {
            await InitializeAsync(_runtime);
        }

        await Main.Admin.MigrateAsync(overrideAutoCreate);

        var exceptions = new List<Exception>();

        // Tenants can share a database, and that needs one visit
        foreach (var database in Source.AllActiveByTenant().GroupBy(x => x.Value).ToArray())
        {
            try
            {
                await database.Key.Admin.MigrateAsync(overrideAutoCreate);

                lock (_cacheLock)
                {
                    foreach (var assignment in database)
                    {
                        // GH-6526: not for a tenant deregistered while its database migrated
                        if (!_runtime.Options.RemovedTenants.Contains(assignment.TenantId))
                        {
                            _byTenant = _byTenant.AddOrUpdate(assignment.TenantId, assignment.Value);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                exceptions.Add(e);
            }
        }

        if (exceptions.Count != 0)
        {
            throw new AggregateException(exceptions);
        }
    }

    // GH-4593: forwarded like every other node member. Answering the interface default here instead
    // would report a multi-tenanted PostgreSQL cluster -- where the node rows live in Main and do carry
    // the column -- as unable to advertise load, and warn about a feature that works.
    bool INodeAgentPersistence.AdvertisesNodeLoad => Main.Nodes.AdvertisesNodeLoad;

    Task INodeAgentPersistence.ClearAllAsync(CancellationToken cancellationToken)
    {
        return Main.Nodes.ClearAllAsync(cancellationToken);
    }

    Task<int> INodeAgentPersistence.PersistAsync(WolverineNode node, CancellationToken cancellationToken)
    {
        return Main.Nodes.PersistAsync(node, cancellationToken);
    }

    async Task INodeAgentPersistence.DeleteAsync(Guid nodeId, int assignedNodeNumber)
    {
        // The main database releases the node's rows in the same command that deletes its row
        await Main.Nodes.DeleteAsync(nodeId, assignedNodeNumber);

        // GH-1616, GH-6864: and every tenant database, best-effort and in parallel. One that cannot be reached is
        // logged and left to its orphan sweep rather than failing the ejection of the node
        await EjectedNodeRelease.ReleaseAsync(Source.AllActive().Where(x => !ReferenceEquals(x, Main)),
            assignedNodeNumber, _logger);
    }

    Task<IReadOnlyList<WolverineNode>> INodeAgentPersistence.LoadAllNodesAsync(CancellationToken cancellationToken)
    {
        return Main.Nodes.LoadAllNodesAsync(cancellationToken);
    }

    Task INodeAgentPersistence.PersistAgentRestrictionsAsync(IReadOnlyList<AgentRestriction> restrictions, CancellationToken cancellationToken)
    {
        return Main.Nodes.PersistAgentRestrictionsAsync(restrictions, cancellationToken);
    }

    Task<NodeAgentState> INodeAgentPersistence.LoadNodeAgentStateAsync(CancellationToken cancellationToken)
    {
        return Main.Nodes.LoadNodeAgentStateAsync(cancellationToken);
    }

    Task INodeAgentPersistence.AssignAgentsAsync(Guid nodeId, IReadOnlyList<Uri> agents,
        CancellationToken cancellationToken)
    {
        return Main.Nodes.AssignAgentsAsync(nodeId, agents, cancellationToken);
    }

    Task INodeAgentPersistence.RemoveAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
    {
        return Main.Nodes.RemoveAssignmentAsync(nodeId, agentUri, cancellationToken);
    }

    Task INodeAgentPersistence.AddAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
    {
        return Main.Nodes.AddAssignmentAsync(nodeId, agentUri, cancellationToken);
    }

    Task<bool> INodeAgentPersistence.TryClaimAssignmentAsync(Guid nodeId, Uri agentUri,
        CancellationToken cancellationToken)
    {
        return Main.Nodes.TryClaimAssignmentAsync(nodeId, agentUri, cancellationToken);
    }

    Task<WolverineNode?> INodeAgentPersistence.LoadNodeAsync(Guid nodeId, CancellationToken cancellationToken)
    {
        return Main.Nodes.LoadNodeAsync(nodeId, cancellationToken);
    }

    Task<bool> INodeAgentPersistence.MarkHealthCheckAsync(WolverineNode node, CancellationToken cancellationToken)
    {
        return Main.Nodes.MarkHealthCheckAsync(node, cancellationToken);
    }

    Task INodeAgentPersistence.ReregisterNodeAsync(WolverineNode node, CancellationToken cancellationToken)
    {
        return Main.Nodes.ReregisterNodeAsync(node, cancellationToken);
    }

    Task INodeAgentPersistence.OverwriteHealthCheckTimeAsync(Guid nodeId, DateTimeOffset lastHeartbeatTime)
    {
        return Main.Nodes.OverwriteHealthCheckTimeAsync(nodeId, lastHeartbeatTime);
    }

    Task INodeAgentPersistence.LogRecordsAsync(params NodeRecord[] records)
    {
        return Main.Nodes.LogRecordsAsync(records);
    }

    Task<IReadOnlyList<NodeRecord>> INodeAgentPersistence.FetchRecentRecordsAsync(int count)
    {
        return Main.Nodes.FetchRecentRecordsAsync(count);
    }

    // GH-3701: node records are written to, and read back from, the Main store only -- see LogRecordsAsync
    // and FetchRecentRecordsAsync above -- so the retention cap has to follow them there. Without this
    // override a multi-tenanted store inherited the interface's no-op default and never trimmed at all,
    // which is exactly the shape (one main store, hundreds of tenant databases) the 36M-row report came from.
    Task INodeAgentPersistence.DeleteOldNodeRecordsAsync(int retainCount)
    {
        return Main.Nodes.DeleteOldNodeRecordsAsync(retainCount);
    }

    Task<bool> INodeAgentPersistence.HasLeadershipLockAsync(CancellationToken token)
    {
        return Main.Nodes.HasLeadershipLockAsync(token);
    }

    Task<bool> INodeAgentPersistence.TryAttainLeadershipLockAsync(CancellationToken token)
    {
        return Main.Nodes.TryAttainLeadershipLockAsync(token);
    }

    Task INodeAgentPersistence.ReleaseLeadershipLockAsync()
    {
        return Main.Nodes.ReleaseLeadershipLockAsync();
    }

    public async ValueTask<ISagaStorage<TId, TSaga>> EnrollAndFetchSagaStorage<TId, TSaga>(MessageContext context)
        where TSaga : Saga
    {
        if (context.IsDefaultTenant())
        {
            if (Main is ISagaSupport s1)
            {
                return await s1.EnrollAndFetchSagaStorage<TId, TSaga>(context);
            }
        }

        var store = await Source.FindAsync(context.TenantId!) as ISagaSupport;
        if (store != null)
        {
            return await store.EnrollAndFetchSagaStorage<TId, TSaga>(context);
        }

        // GH-4531: the remedy here is different from the single-store case -- the saga either moves off
        // the tenant store, or the tenant store has to be one that supports sagas.
        throw new InvalidOperationException(
            $"The tenant store for tenant '{context.TenantId}' does not implement {typeof(ISagaSupport).FullNameInCode()} and cannot be used for saga persistence. " +
            "Saga state is stored by the message store: PersistMessagesWithPostgresql/SqlServer/MySql/Sqlite/Oracle (lightweight saga tables), " +
            "IntegrateWithWolverine() on a Marten/Polecat/Fisher store, an EF Core DbContext under UseEntityFrameworkCoreTransactions(), " +
            "or RavenDb/CosmosDb/Redis persistence. Register a tenant store that supports sagas, or move this saga off the tenant store.");
    }

    public async Task InitializeAsync(IWolverineRuntime runtime)
    {
        if (_initialized)
        {
            return;
        }

        await Source.RefreshAsync();

        foreach (var database in databases()) database.Initialize(runtime);

        _initialized = true;
    }

    public IReadOnlyList<IMessageStore> ActiveDatabases()
    {
        return databases().ToArray();
    }

    /// <summary>
    ///     GH-5171. The key of the database an envelope for this tenant is written to, without any I/O:
    ///     the resolved store once the tenant has been seen, otherwise the tenant id itself. Used to give
    ///     each tenant database its own durability write coalescer, so one slow database cannot hold back
    ///     another tenant's writes.
    /// </summary>
    internal object CoalescingPartitionFor(string? tenantId)
    {
        if (tenantId.IsDefaultTenant() || tenantId!.EqualsIgnoreCase(TransportConstants.Default) ||
            tenantId!.EqualsIgnoreCase(StorageConstants.Main))
        {
            return Main;
        }

        return _byTenant.TryFind(tenantId!, out var store) ? store : tenantId!;
    }

    /// <summary>
    ///     GH-5731. Is <paramref name="store" /> the main database or one of the tenant databases of this store? Used
    ///     to decide whether a handler's transaction can mark an inbox row this store holds. Two ancillary
    ///     multi-tenanted stores report the same <see cref="Uri" />, so that alone cannot tell them apart.
    /// </summary>
    internal bool Holds(IMessageStore store)
    {
        if (ReferenceEquals(Main, store) || Main.Uri == store.Uri) return true;

        foreach (var entry in _byTenant.Enumerate())
        {
            if (ReferenceEquals(entry.Value, store) || entry.Value.Uri == store.Uri) return true;
        }

        foreach (var database in Source.AllActive())
        {
            if (ReferenceEquals(database, store) || database.Uri == store.Uri) return true;
        }

        return false;
    }

    /// <summary>
    ///     GH-5840. Forget a deregistered tenant: its cached store, and every cache entry and write brake that holds
    ///     one of the stores no live tenant uses any more. The next lookup for the tenant goes to the source, which
    ///     refuses it with <see cref="RemovedTenantException" />.
    /// </summary>
    internal void EvictTenant(string tenantId, IReadOnlyList<IMessageStore> orphaned)
    {
        lock (_cacheLock)
        {
            _byTenant = _byTenant.Without(tenantId);
            _resolutionBrakes = _resolutionBrakes.Without(tenantId);

            foreach (var store in orphaned)
            {
                foreach (var entry in _byTenant.Enumerate().Where(x => ReferenceEquals(x.Value, store)).ToArray())
                {
                    _byTenant = _byTenant.Without(entry.Key);
                }

                _brakes = _brakes.Without(store);
                _schemaChecks = _schemaChecks.Without(store);
                _evictedStores = _evictedStores.AddOrUpdate(store, true);
            }
        }

        foreach (var listener in _evictionListeners)
        {
            try
            {
                listener(tenantId);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error while forgetting deregistered tenant {TenantId}", tenantId);
            }
        }
    }

    /// <summary>
    ///     GH-6529. Be told of every tenant <see cref="EvictTenant" /> forgets, to forget it in a cache of your own
    /// </summary>
    internal void OnTenantEvicted(Action<string> listener)
    {
        ImmutableInterlocked.Update(ref _evictionListeners, x => x.Add(listener));
    }

    /// <summary>
    ///     GH-6529. The tenants deregistered from this process
    /// </summary>
    internal RemovedTenants RemovedTenants => _runtime.Options.RemovedTenants;

    public async ValueTask<IMessageStore> GetDatabaseAsync(string? tenantId)
    {
        if (tenantId.IsDefaultTenant())
        {
            return Main;
        }

        if (tenantId!.EqualsIgnoreCase(TransportConstants.Default))
        {
            return Main;
        }

        if (tenantId!.EqualsIgnoreCase(StorageConstants.Main))
        {
            return Main;
        }

        // GH-5840: checked before the cache, so a lookup racing a deregistration cannot hand back a store
        // that is about to be disposed, or put it back into the cache afterward
        _runtime.Options.RemovedTenants.AssertNotRemoved(tenantId!);

        if (_byTenant.TryFind(tenantId!, out var store))
        {
            return store;
        }

        store = await Source.FindAsync(tenantId!);
        if (store != null && _runtime.Options.AutoBuildMessageStorageOnStartup != AutoCreate.None)
        {
            await checkSchemaOnceAsync(store);
        }

        lock (_cacheLock)
        {
            // GH-6526: under the lock EvictTenant takes, so a lookup racing a deregistration either loses its store
            // to the eviction or is refused here, and never puts the store back afterward
            _runtime.Options.RemovedTenants.AssertNotRemoved(tenantId!);
            _byTenant = _byTenant.AddOrUpdate(tenantId!, store!);
        }

        return store!;
    }

    private async Task checkSchemaOnceAsync(IMessageStore store)
    {
        Task? check;
        lock (_cacheLock)
        {
            if (!_schemaChecks.TryFind(store, out check))
            {
                // Not started under the lock
                check = Task.Run(() => store.Admin.MigrateAsync());
                _schemaChecks = _schemaChecks.AddOrUpdate(store, check);
            }
        }

        try
        {
            await check;
        }
        catch
        {
            // The next lookup tries again, and everyone who waited for this one hears why it failed
            lock (_cacheLock)
            {
                if (_schemaChecks.TryFind(store, out var current) && ReferenceEquals(current, check))
                {
                    _schemaChecks = _schemaChecks.Without(store);
                }
            }

            throw;
        }
    }

    private IEnumerable<IMessageStore> databases()
    {
        yield return Main;

        foreach (var database in Source.AllActive()) yield return database;
    }

    private async Task executeOnAllAsync(Func<IMessageStore, Task> action)
    {
        var exceptions = new List<Exception>();

        foreach (var database in databases())
        {
            try
            {
                await action(database);
            }
            catch (Exception e)
            {
                exceptions.Add(e);
            }
        }

        if (exceptions.Count != 0)
        {
            throw new AggregateException(exceptions);
        }
    }

    internal interface IEnvelopeCommand
    {
        Task ExecuteAsync(CancellationToken cancellationToken);
    }

    // GH-4435: the StoreIncomingAsyncGroup command that used to live here is gone. Posting the inbox
    // insert to the retry block is what swallowed the failure -- the block never rethrows, so the
    // receiver acked envelopes that had never been stored. StoreIncomingAsync now awaits each store
    // directly and reports what did not land.

    // GH-4435: DeleteOutgoingAsyncGroup is gone with the retry-block hop it existed for. _retryBlock and
    // IEnvelopeCommand remain in use by DiscardAndReassignOutgoingAsync below.

    internal class DiscardAndReassignOutgoingAsyncGroup : IEnvelopeCommand
    {
        private readonly List<Envelope> _discards = new();
        private readonly int _nodeId;
        private readonly List<Envelope> _reassigned = new();
        private readonly IMessageStore _store;

        public DiscardAndReassignOutgoingAsyncGroup(IMessageStore store, int nodeId)
        {
            _store = store;
            _nodeId = nodeId;
        }

        public Task ExecuteAsync(CancellationToken cancellationToken)
        {
            return _store.Outbox.DiscardAndReassignOutgoingAsync(_discards.ToArray(), _reassigned.ToArray(), _nodeId);
        }

        public void AddDiscards(IEnumerable<Envelope> discards)
        {
            _discards.AddRange(discards);
        }

        public void AddReassigns(IEnumerable<Envelope> reassigns)
        {
            _reassigned.AddRange(reassigns);
        }
    }
}

/// <summary>
/// GH-5167. Scheduled message management for a multi-tenanted message store: a query that names a tenant goes
/// to that tenant's database, anything else to the main database
/// </summary>
internal class TenantRoutedScheduledMessages : IScheduledMessages
{
    private readonly MultiTenantedMessageStore _parent;

    public TenantRoutedScheduledMessages(MultiTenantedMessageStore parent)
    {
        _parent = parent;
    }

    private async ValueTask<(IScheduledMessages, ScheduledMessageQuery)> routeAsync(ScheduledMessageQuery query)
    {
        if (query.TenantId.IsEmpty()) return (_parent.Main.ScheduledMessages, query);

        var database = await _parent.GetDatabaseAsync(query.TenantId);

        // The tenant's database is the tenant scope, so the tenant store need not filter by it again
        return (database.ScheduledMessages, new ScheduledMessageQuery
        {
            PageNumber = query.PageNumber,
            PageSize = query.PageSize,
            MessageType = query.MessageType,
            ExecutionTimeFrom = query.ExecutionTimeFrom,
            ExecutionTimeTo = query.ExecutionTimeTo,
            MessageIds = query.MessageIds,
            SagaId = query.SagaId,
            GroupId = query.GroupId,
            QueryId = query.QueryId
        });
    }

    public async Task<ScheduledMessageResults> QueryAsync(ScheduledMessageQuery query, CancellationToken token)
    {
        var (store, routed) = await routeAsync(query);
        return await store.QueryAsync(routed, token);
    }

    public async Task CancelAsync(ScheduledMessageQuery query, CancellationToken token)
    {
        var (store, routed) = await routeAsync(query);
        await store.CancelAsync(routed, token);
    }

    public Task RescheduleAsync(Guid envelopeId, DateTimeOffset newExecutionTime, CancellationToken token)
    {
        return _parent.Main.ScheduledMessages.RescheduleAsync(envelopeId, newExecutionTime, token);
    }

    public async Task RescheduleAsync(ScheduledMessageQuery query, DateTimeOffset newExecutionTime,
        CancellationToken token)
    {
        ScheduledMessageSagaFilter.AssertHasCriteria(query);
        var (store, routed) = await routeAsync(query);

        // Naming only the tenant leaves the routed query with no criteria, which means every scheduled message
        // in the tenant's database: name them by id for the tenant store
        if (!routed.HasCriteria)
        {
            var all = await store.QueryAsync(new ScheduledMessageQuery { PageSize = 0 }, token);
            if (all.Messages.Count == 0) return;

            routed = new ScheduledMessageQuery { MessageIds = all.Messages.Select(x => x.Id).ToArray() };
        }

        await store.RescheduleAsync(routed, newExecutionTime, token);
    }

    public Task<IReadOnlyList<ScheduledMessageCount>> SummarizeAsync(string serviceName, CancellationToken token)
    {
        return _parent.Main.ScheduledMessages.SummarizeAsync(serviceName, token);
    }

    // GH-6187. Routed like the rest: a query naming a tenant goes to that tenant's database
    public async Task<ScheduledMessageChangeResult> TryCancelAsync(ScheduledMessageQuery query, DateTimeOffset now,
        CancellationToken token)
    {
        ScheduledMessageSagaFilter.AssertHasCriteria(query);
        var (store, routed) = await routeTenantOnlyByIdsAsync(query, token);
        if (routed == null) return ScheduledMessageChangeResult.None;

        return await store.TryCancelAsync(routed, now, token);
    }

    public async Task<ScheduledMessageChangeResult> TryRescheduleAsync(ScheduledMessageQuery query,
        DateTimeOffset newExecutionTime, DateTimeOffset now, CancellationToken token)
    {
        ScheduledMessageSagaFilter.AssertHasCriteria(query);
        var (store, routed) = await routeTenantOnlyByIdsAsync(query, token);
        if (routed == null) return ScheduledMessageChangeResult.None;

        return await store.TryRescheduleAsync(routed, newExecutionTime, now, token);
    }

    // Naming only the tenant leaves the routed query with no criteria, which means every scheduled message in the
    // tenant's database: name them by id for the tenant store. Null when the tenant has nothing scheduled
    private async Task<(IScheduledMessages, ScheduledMessageQuery?)> routeTenantOnlyByIdsAsync(
        ScheduledMessageQuery query, CancellationToken token)
    {
        var (store, routed) = await routeAsync(query);
        if (routed.HasCriteria) return (store, routed);

        var all = await store.QueryAsync(new ScheduledMessageQuery { PageSize = 0 }, token);
        if (all.Messages.Count == 0) return (store, null);

        return (store, new ScheduledMessageQuery { MessageIds = all.Messages.Select(x => x.Id).ToArray() });
    }
}
