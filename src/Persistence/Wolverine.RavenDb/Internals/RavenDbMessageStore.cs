using System.Diagnostics.CodeAnalysis;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Raven.Client.Documents;
using Raven.Client.Exceptions;
using Raven.Client.Documents.Session;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.RavenDb.Internals.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Transports;

namespace Wolverine.RavenDb.Internals;

public partial class RavenDbMessageStore : IMessageStoreWithAgentSupport
{
    private readonly IDocumentStore _store;
    private readonly WolverineOptions _options;
    private readonly ILogger<RavenDbMessageStore> _logger;
    private readonly Func<Envelope, string> _identity = e => $"{e.Id}/{e.Destination!.ToString().Replace(":/", "")}";

    public RavenDbMessageStore(IDocumentStore store, WolverineOptions options)
        : this(store, options, NullLogger<RavenDbMessageStore>.Instance)
    {
    }

    public RavenDbMessageStore(IDocumentStore store, WolverineOptions options, ILogger<RavenDbMessageStore> logger)
    {
        _identity = options.Durability.MessageIdentity == MessageIdentity.IdOnly
            ? e => e.Id.ToString()
            // GH-5139. Under IdAndDestination an envelope can still be dead-lettered without a
            // destination (GH-3166); its incoming identity then has no destination part to delete by
            : e => $"{e.Id}/{e.Destination?.ToString().Replace(":/", "").TrimEnd('/')}";

        _logger = logger;
        _store = store;
        _options = options;

        _leaderLockId = "wolverine/leader";
        _scheduledLockId = "wolverine/scheduled";
    }

    public MessageStoreRole Role { get; set; } = MessageStoreRole.Main;
    
    public List<string> TenantIds { get; } = new();
    
    public void PromoteToMain(IWolverineRuntime runtime)
    {
        Role = MessageStoreRole.Main;
    }

    public void DemoteToAncillary()
    {
        Role = MessageStoreRole.Ancillary;
    }

    public string Name => _store.Identifier;

    public Uri Uri => new($"{PersistenceConstants.AgentScheme}://ravendb/durability");

    public string IdentityFor(Envelope envelope) => _identity(envelope);

    public ValueTask DisposeAsync()
    {
        // Assume that the RavenDb store is owned by the IoC container
        HasDisposed = true;
        return new ValueTask();
    }

    public bool HasDisposed { get; set; }
    public IMessageInbox Inbox => this;
    public IMessageOutbox Outbox => this;
    public INodeAgentPersistence Nodes => this;

    // Default no-op listener store; real RavenDb-backed listener registry is
    // a follow-up implementation. Stays a no-op while EnableDynamicListeners
    // is false (default).
    public IListenerStore Listeners { get; protected set; } = NullListenerStore.Instance;

    public IMessageStoreAdmin Admin => this;

    private RavenDbActorStore? _actors;

    /// <summary>GH-6952. Whether <paramref name="session" /> writes to this store's own database</summary>
    internal bool SharesDatabaseWith(IAsyncDocumentSession session)
    {
        if (!ReferenceEquals(session.Advanced.DocumentStore, _store)) return false;

        var database = (session as Raven.Client.Documents.Session.InMemoryDocumentSessionOperations)?.DatabaseName;
        return database == null || string.Equals(database, _store.Database, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     GH-6952. The actor registry and reminders, in this store's database, once actors are turned on
    /// </summary>
    public Wolverine.Actors.IActorStore Actors => Role == MessageStoreRole.Main && _options.Durability.EnableActors
        ? _actors ??= new RavenDbActorStore(_store)
        : Wolverine.Actors.NullActorStore.Instance;
    public IDeadLetters DeadLetters => this;
    public void Initialize(IWolverineRuntime runtime)
    {
        // In Balanced mode Wolverine requires a node control endpoint so nodes can
        // exchange agent-coordination commands. Without this the runtime throws
        // "ControlEndpoint cannot be null for this usage" from WolverineNode.For.
        // Register a native RavenDB-backed control queue unless the user already
        // supplied one (e.g. an external broker or UseTcpForControlEndpoint()).
        if (Role == MessageStoreRole.Main
            && runtime.Options.Transports.NodeControlEndpoint == null
            && runtime.Options.Durability.Mode == DurabilityMode.Balanced)
        {
            // The transport itself is registered eagerly in UseRavenDbPersistence so
            // its "ravendb://" scheme resolves for publishing rules. Here we promote
            // its control endpoint to the NodeControlEndpoint, which marks it as a
            // live listener — only under Balanced, so Solo hosts never poll.
            var transport = runtime.Options.Transports.OfType<Transport.RavenDbControlTransport>().FirstOrDefault()
                            ?? new Transport.RavenDbControlTransport(_store, runtime.Options);
            runtime.Options.Transports.Add(transport);
            runtime.Options.Transports.NodeControlEndpoint = transport.ControlEndpoint;
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "DatabaseDescriptor(subject) reads subject's runtime-type properties for diagnostic reporting. RavenDbMessageStore properties trimmed away are silently omitted, which is acceptable for this diagnostic surface.")]
    public DatabaseDescriptor Describe()
    {
        return new DatabaseDescriptor(this)
        {
            Engine = "ravendb",
            DatabaseName = _store.Identifier
        };
    }

    public Task DrainAsync()
    {
        return Task.CompletedTask;
    }

    public IAgent StartScheduledJobs(IWolverineRuntime runtime)
    {
        _leaderLockId = "wolverine/leader/" + runtime.Options.ServiceName.ToLowerInvariant();
        _scheduledLockId = _scheduledLockId + "/" + runtime.Options.ServiceName.ToLowerInvariant();
        _runtime = runtime;

        // NodeAgentController owns the durability agent lifecycle via the
        // wolverinedb://ravendb/durability URI; do not start a second instance here.
        // The agent built here is held by WolverineRuntime.DurableScheduledJobs purely
        // for its disposal-time StopAsync (which is null-safe on the unstarted task fields).
        return BuildAgent(runtime);
    }

    public IAgent BuildAgent(IWolverineRuntime runtime)
    {
        return new RavenDbDurabilityAgent(_store, runtime, this);
    }

    public IAgentFamily? BuildAgentFamily(IWolverineRuntime runtime)
    {
        return null;
    }

    public async Task<IReadOnlyList<Envelope>> LoadPageOfGloballyOwnedIncomingAsync(Uri listenerAddress, int limit)
    {
        using var session = _store.OpenAsyncSession();
        var incoming = await session
            .Query<IncomingMessage>()
            .Customize(x => x.WaitForNonStaleResults())
            .Where(x => x.OwnerId == TransportConstants.AnyNode && x.ReceivedAt == listenerAddress && x.Status == EnvelopeStatus.Incoming)
            .OrderBy(x => x.EnvelopeId)
            .Take(limit)
            .ToListAsync();

        return incoming.Select(x => x.Read()).ToList();
    }

    // GH-7132. The rows in flight at an address, so few: the owners are picked out here
    public async Task<IReadOnlyList<int>> FindOwnersOfIncomingAsync(Uri receivedAt, CancellationToken token)
    {
        using var session = _store.OpenAsyncSession();
        var owners = await session
            .Query<IncomingMessage>()
            .Customize(x => x.WaitForNonStaleResults())
            .Where(x => x.OwnerId != TransportConstants.AnyNode && x.ReceivedAt == receivedAt && x.Status == EnvelopeStatus.Incoming)
            .Select(x => x.OwnerId)
            .ToListAsync(token);

        return owners.Distinct().ToList();
    }

    public async Task ReassignIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        using var session = _store.OpenAsyncSession();
        foreach (var envelope in incoming.DistinctBy(_identity))
        {
            session.Advanced.Defer(ownershipPatch(envelope, ownerId));
        }

        await session.SaveChangesAsync();
    }

    public async Task ReleaseClaimedIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        if (incoming.Count == 0) return;

        using var session = _store.OpenAsyncSession();
        foreach (var envelope in incoming.DistinctBy(_identity))
        {
            session.Advanced.Defer(ownershipPatch(envelope, TransportConstants.AnyNode, onlyFrom: ownerId));
        }

        await session.SaveChangesAsync();
    }

    // GH-7151
    public async Task ReassignClaimedIncomingAsync(int fromOwnerId, int toOwnerId, IReadOnlyList<Envelope> incoming)
    {
        if (incoming.Count == 0) return;

        using var session = _store.OpenAsyncSession();
        foreach (var envelope in incoming.DistinctBy(_identity))
        {
            session.Advanced.Defer(ownershipPatch(envelope, toOwnerId, onlyFrom: fromOwnerId));
        }

        await session.SaveChangesAsync();
    }

    public async Task<IReadOnlyList<Envelope>> TryClaimIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        if (incoming.Count == 0) return Array.Empty<Envelope>();

        // SaveChanges submits the document updates as one RavenDB transaction. If another recovery pass
        // wins any document first, optimistic concurrency aborts the whole batch, so no earlier claim can
        // be stranded when a later one conflicts. Retry to claim any candidates that remain globally owned.
        //
        // The whole page is loaded in ONE request. Loading document by document cost a request per envelope,
        // and RavenDB refuses a session's 31st request -- so any page of 30 or more (RecoveryBatchSize defaults
        // to 100) threw instead of claiming anything, and the rows were never recovered.
        var identities = incoming.Select(envelope => (envelope, id: _identity(envelope))).ToArray();
        var ids = identities.Select(x => x.id).Distinct().ToArray();

        const int maxAttempts = 3;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            using var session = _store.OpenAsyncSession(new SessionOptions { NoCaching = true });

            var messages = await session.LoadAsync<IncomingMessage>(ids);
            var claimable = new List<IncomingMessage>(incoming.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (envelope, id) in identities)
            {
                messages.TryGetValue(id, out var message);
                if (message == null || message.OwnerId != TransportConstants.AnyNode ||
                    message.Status != EnvelopeStatus.Incoming || !matches(session, message, envelope) ||
                    !seen.Add(message.Id))
                {
                    continue;
                }

                claimable.Add(message);
            }

            if (claimable.Count == 0) return Array.Empty<Envelope>();

            // Each claim is fenced by the change vector its document was loaded with, and starts its clock on the
            // server's clock
            var claimed = TakeOwnership(session, claimable, ownerId);

            try
            {
                await session.SaveChangesAsync();
            }
            catch (ConcurrencyException) when (attempt + 1 < maxAttempts)
            {
                // The transaction committed none of this page. Reload to skip documents claimed by another pass.
                continue;
            }

            return claimed;
        }

        return Array.Empty<Envelope>();
    }
}
