using JasperFx.Descriptors;
using JasperFx.MultiTenancy;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;

namespace Wolverine.Persistence.Durability;

public enum MessageStoreRole
{
    /// <summary>
    ///     Denotes that this message store is the main message store for the application and where
    ///     node information is stored
    /// </summary>
    Main,

    /// <summary>
    ///     Denotes that this message store is an additional message store for the application, but
    ///     does not store the node information
    /// </summary>
    Ancillary,

    /// <summary>
    ///     This message store is strictly for one or more tenants
    /// </summary>
    Tenant,

    /// <summary>
    ///     This message store is a multi-tenanted composite of other message stores
    /// </summary>
    Composite
}

public interface IMessageInbox
{
    Task RescheduleExistingEnvelopeForRetryAsync(Envelope envelope);
    Task ScheduleExecutionAsync(Envelope envelope);
    Task MoveToDeadLetterStorageAsync(Envelope envelope, Exception? exception);
    Task IncrementIncomingEnvelopeAttemptsAsync(Envelope envelope);
    Task StoreIncomingAsync(Envelope envelope);
    Task StoreIncomingAsync(IReadOnlyList<Envelope> envelopes);

    Task<bool> ExistsAsync(Envelope envelope, CancellationToken cancellation);

    /// <summary>
    ///     GH-5049. Whether the inbox holds this envelope's identity as <see cref="EnvelopeStatus.Handled" />, by the
    ///     same identity rule as <see cref="ExistsAsync" />. This tells a message the inbox has finished with apart from
    ///     one that is still waiting or running (an <see cref="EnvelopeStatus.Incoming" /> row), which the push
    ///     receiver's inbox deduplication needs: it claims a message id with an Incoming row before running the
    ///     handler. The default treats any existing row as handled, as <see cref="ExistsAsync" /> does, for a store
    ///     that cannot tell the two apart
    /// </summary>
    Task<bool> IsHandledAsync(Envelope envelope, CancellationToken cancellation)
    {
        return ExistsAsync(envelope, cancellation);
    }

    Task MarkIncomingEnvelopeAsHandledAsync(Envelope envelope);

    // Only called by DurableReceiver
    Task MarkIncomingEnvelopeAsHandledAsync(IReadOnlyList<Envelope> envelopes);

    /// <summary>
    ///     Remove an incoming envelope's row outright, rather than retiring it as
    ///     <see cref="EnvelopeStatus.Handled" />. GH-4645: this node parked a scheduled envelope in the inbox
    ///     under its eventual remote destination, then forwarded it to that destination's transport when it
    ///     came due -- so the message was never handled here and the parking row has to disappear completely.
    ///     Marking it handled is not enough: the database-backed queue transports probe the inbox by
    ///     <c>received_at</c> with no status filter to suppress duplicate queue rows, so a retained Handled row
    ///     deletes the very message this node just sent.
    /// </summary>
    /// <remarks>
    ///     The default implementation falls back to <see cref="MarkIncomingEnvelopeAsHandledAsync(Envelope)" />
    ///     so that message stores outside this repository keep compiling. Every store Wolverine ships overrides
    ///     it with a real delete, and any store used with a database-backed queue transport must.
    /// </remarks>
    Task DeleteIncomingEnvelopeAsync(Envelope envelope) => MarkIncomingEnvelopeAsHandledAsync(envelope);

    // Good as is
    Task ReleaseIncomingAsync(int ownerId, Uri receivedAt);
}

public interface IMessageOutbox
{
    Task<IReadOnlyList<Envelope>> LoadOutgoingAsync(Uri destination);

    Task StoreOutgoingAsync(Envelope envelope, int ownerId);

    /// <summary>
    ///     GH-4319. Store a batch of outgoing envelopes in one round trip. The default implementation
    ///     stores them one at a time, which is correct for every store and is exactly what the outbox
    ///     did before this overload existed -- so an implementation that does not override it loses the
    ///     batching and nothing else. Wrapping stores (ancillary, multi-tenanted) DO override it, because
    ///     a batch that spans two databases has to be split before it reaches either of them.
    /// </summary>
    async Task StoreOutgoingAsync(IReadOnlyList<Envelope> envelopes, int ownerId)
    {
        foreach (var envelope in envelopes)
        {
            await StoreOutgoingAsync(envelope, ownerId);
        }
    }

    Task DeleteOutgoingAsync(Envelope[] envelopes);
    Task DeleteOutgoingAsync(Envelope envelope);

    Task DiscardAndReassignOutgoingAsync(Envelope[] discards, Envelope[] reassigned, int nodeId);
}

public interface IMessageStoreWithAgentSupport : IMessageStore
{
    IAgent BuildAgent(IWolverineRuntime runtime);
}

public interface IMessageStore : IAsyncDisposable
{
    /// <summary>
    ///     What is the role of this message store within the application?
    /// </summary>
    MessageStoreRole Role { get; }

    /// <summary>
    /// GH-4902. The <see cref="Wolverine.EnvelopeIdGeneration"/> this store's database keeps in index order, if it
    /// has a preference. When the application has not set <see cref="WolverineOptions.EnvelopeIdGeneration"/>
    /// explicitly and EVERY message store in the application reports the same preference, Wolverine switches to it
    /// at startup. Null, the default, is "no preference", which also keeps every other store's preference from
    /// applying.
    /// </summary>
    EnvelopeIdGeneration? PreferredEnvelopeIdGeneration => null;
    
    /// <summary>
    /// In the case of multi-tenancy, this would hold one or more tenant ids
    /// </summary>
    List<string> TenantIds { get; }

    /// <summary>
    ///     Unique identifier for a message store in case of systems that use multiple message
    ///     store databases. This value doubles as the store's durability agent Uri, so it MUST
    ///     use the registered agent scheme (<see cref="Wolverine.Persistence.PersistenceConstants.AgentScheme"/>,
    ///     "wolverinedb") and reflect the database connection — otherwise the NodeAgentController
    ///     cannot resolve an agent family and the durability agent fails to start (see GH-3589).
    /// </summary>
    Uri Uri { get; }

    // /// <summary>
    // /// Let's consuming services in Wolverine know that this message store
    // /// has been disposed and cannot be used in a "DrainAsync". This mostly
    // /// happens when an IHost is disposed without being cleanly closed first
    // /// </summary>
    bool HasDisposed { get; }

    IMessageInbox Inbox { get; }

    IMessageOutbox Outbox { get; }

    INodeAgentPersistence Nodes { get; }

    /// <summary>
    /// Registry of dynamic, runtime-registered listener URIs. Backed by a
    /// transport-agnostic store (one URI per entry); each URI is turned into
    /// an actual listener at runtime by <c>DynamicListenerAgentFamily</c> via
    /// the appropriate transport. Opt-in via
    /// <see cref="DurabilitySettings.EnableDynamicListeners"/>; providers must
    /// return <see cref="NullListenerStore.Instance"/> (and skip schema
    /// migrations for the listener table) when the flag is <c>false</c>.
    /// </summary>
    IListenerStore Listeners { get; }

    /// <summary>
    /// GH-4180. Storage for logical message deduplication ids. Opt-in via
    /// <see cref="DurabilitySettings.MessageDeduplicationMode" />; providers must return
    /// <see cref="NullDeduplicationStore.Instance" /> (and skip provisioning the deduplication
    /// table) when the flag is <c>false</c>, so an upgrade is a no-op for anyone who has not asked
    /// for the feature.
    ///
    /// <para>
    /// Defaulted rather than abstract on purpose: a provider that has no answer for logical
    /// deduplication should inherit the no-op instead of being forced to write one, and
    /// <see cref="IDeduplicationStore.Enabled" /> is what code generation checks before it will emit
    /// a deduplication assertion against this store.
    /// </para>
    /// </summary>
    IDeduplicationStore Deduplication => NullDeduplicationStore.Instance;

    /// <summary>
    /// Tracking for recurring (cron) message schedules — schedule name to the envelope id(s) of
    /// its pre-scheduled next occurrence plus pause state. Opt-in via
    /// <see cref="DurabilitySettings.EnableRecurringMessages" /> (flipped by registering the first
    /// schedule through <c>opts.Schedules</c>); providers must return
    /// <see cref="NullRecurringMessageStore.Instance" /> (and skip provisioning the tracking
    /// table) when the flag is <c>false</c>, so an upgrade is a no-op for anyone who has not asked
    /// for the feature. Defaulted rather than abstract for the same reason as
    /// <see cref="Deduplication" /> — a provider with no answer inherits the graceful no-op.
    /// </summary>
    IRecurringMessageStore RecurringMessages => NullRecurringMessageStore.Instance;

    /// <summary>
    /// GH-6256. The <c>wolverine_actors</c> registry (and, GH-6257, the actor reminders), kept in the main message
    /// store only when actors are turned on with <c>opts.UseActors()</c>. Defaulted for the same reason as
    /// <see cref="RecurringMessages" />: a store without an answer keeps no registry.
    /// </summary>
    Wolverine.Actors.IActorStore Actors => Wolverine.Actors.NullActorStore.Instance;

    /// <summary>
    /// GH-3475. The broker's handles on natively scheduled messages, so that any node can cancel or reschedule them.
    /// Opt-in via <see cref="DurabilitySettings.TrackNativeScheduledMessages" /> (flipped by a transport option such as
    /// Azure Service Bus's <c>EnableNativeScheduledCancellation()</c>); providers must return
    /// <see cref="NullNativeScheduledMessageStore.Instance" /> (and skip provisioning the table) when it is off. Kept
    /// in the main store only. Defaulted rather than abstract for the same reason as <see cref="Deduplication" />
    /// </summary>
    INativeScheduledMessageStore NativeScheduledMessages => NullNativeScheduledMessageStore.Instance;

    IMessageStoreAdmin Admin { get; }

    IDeadLetters DeadLetters { get; }

    IScheduledMessages ScheduledMessages { get; }


    /// <summary>
    ///     Descriptive name for cases of multiple message stores
    /// </summary>
    string Name { get; }

    /// <summary>
    ///     Called to initialize the Wolverine storage on application bootstrapping
    /// </summary>
    /// <param name="runtime"></param>
    /// <returns></returns>
    void Initialize(IWolverineRuntime runtime);

    DatabaseDescriptor Describe();

    Task DrainAsync();
    IAgent StartScheduledJobs(IWolverineRuntime runtime);

    /// <summary>
    ///     GH-5962. Store the durable outgoing envelopes of one handler together, before any of them is sent:
    ///     <paramref name="incoming" /> into the inbox (durable local queues, and scheduled messages), and
    ///     <paramref name="outgoing" /> into the outbox. A store that can write both in one transaction should
    ///     override this so the batch is all or nothing. The default writes the inbox batch and then the outbox
    ///     batch, which is correct for every store but not atomic between the two.
    /// </summary>
    async Task StoreEnvelopesAsync(IReadOnlyList<Envelope> incoming, IReadOnlyList<Envelope> outgoing,
        int outgoingOwnerId)
    {
        if (incoming.Count > 0)
        {
            await Inbox.StoreIncomingAsync(incoming);
            foreach (var envelope in incoming) envelope.WasPersistedInInbox = true;
        }

        if (outgoing.Count > 0)
        {
            await Outbox.StoreOutgoingAsync(outgoing, outgoingOwnerId);
            foreach (var envelope in outgoing) envelope.WasPersistedInOutbox = true;
        }
    }

    Task<IReadOnlyList<Envelope>> LoadPageOfGloballyOwnedIncomingAsync(Uri listenerAddress, int limit);

    /// <summary>
    ///     GH-7132. The nodes that own an <see cref="EnvelopeStatus.Incoming" /> row received at
    ///     <paramref name="receivedAt" />, each once, leaving out <see cref="Transports.TransportConstants.AnyNode" />.
    ///     A node that takes a global partition slot asks this for the slot's addresses, and does not run the slot's
    ///     messages while another live node still owns some of them there: the old owner has not handed them back yet.
    /// </summary>
    /// <remarks>
    ///     The default finds no owner, so a store that does not implement it keeps the behaviour from before: the node
    ///     that takes a slot does not wait for the old owner's hand-back
    /// </remarks>
    Task<IReadOnlyList<int>> FindOwnersOfIncomingAsync(Uri receivedAt, CancellationToken token)
    {
        return Task.FromResult<IReadOnlyList<int>>([]);
    }

    Task ReassignIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming);

    /// <summary>
    ///     Attempts to claim globally owned incoming envelopes for one node and returns only those this call
    ///     successfully claimed. Implementations should make the owner check and reassignment atomic so concurrent
    ///     recovery commands cannot enqueue the same envelope.
    /// </summary>
    /// <remarks>
    ///     The default preserves compatibility with external message stores, but cannot distinguish rows another
    ///     recovery command claimed concurrently. Custom stores must override this method with an atomic owner check
    ///     and update to guarantee single delivery during concurrent recovery.
    /// </remarks>
    async Task<IReadOnlyList<Envelope>> TryClaimIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        if (incoming.Count == 0) return Array.Empty<Envelope>();

        await ReassignIncomingAsync(ownerId, incoming);
        foreach (var envelope in incoming) envelope.OwnerId = ownerId;

        return incoming;
    }

    /// <summary>
    ///     Hand incoming envelopes back to any node, but only those that <paramref name="ownerId" /> still owns.
    ///     Implementations should check the owner and release the envelope atomically, so an envelope another node has
    ///     claimed meanwhile stays that node's.
    /// </summary>
    /// <remarks>
    ///     The default preserves compatibility with external message stores, but releases every envelope whoever owns it.
    /// </remarks>
    Task ReleaseClaimedIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        return incoming.Count == 0
            ? Task.CompletedTask
            : ReassignIncomingAsync(Transports.TransportConstants.AnyNode, incoming);
    }

    /// <summary>
    ///     GH-7151. Give incoming envelopes to <paramref name="toOwnerId" />, but only those that <paramref name="fromOwnerId" />
    ///     still owns. Implementations should check the owner and move the envelope atomically, so an envelope another node
    ///     has claimed meanwhile stays that node's.
    /// </summary>
    /// <remarks>
    ///     The default preserves compatibility with external message stores, but moves every envelope whoever owns it.
    /// </remarks>
    Task ReassignClaimedIncomingAsync(int fromOwnerId, int toOwnerId, IReadOnlyList<Envelope> incoming)
    {
        return incoming.Count == 0 ? Task.CompletedTask : ReassignIncomingAsync(toOwnerId, incoming);
    }

    void PromoteToMain(IWolverineRuntime runtime);
    void DemoteToAncillary();
}

public record IncomingCount(Uri Destination, int Count);

public class AncillaryMessageStoreApplication<T> 
{
    private readonly IMessageStore? _store;

    public AncillaryMessageStoreApplication(IWolverineRuntime runtime)
    {
        _store = runtime.Stores.FindAncillaryStore(typeof(T));
    }

    public void Apply(MessageContext context)
    {
        context.Storage = _store!;
    }
}

public class AncillaryMessageStore
{
    public Type MarkerType { get; }
    public IMessageStore Inner { get; }

    public AncillaryMessageStore(Type markerType, IMessageStore inner)
    {
        MarkerType = markerType;
        Inner = inner;

        inner.DemoteToAncillary();
    }
}

public interface ITenantedMessageSource : ITenantedSource<IMessageStore>
{
    Task RefreshLiteAsync();
}
