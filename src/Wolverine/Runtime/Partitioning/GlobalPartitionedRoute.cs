using Wolverine.Configuration;
using Wolverine.Runtime.Routing;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.Runtime.Partitioning;

internal class GlobalPartitionedRoute : IMessageRoute
{
    private readonly Uri _uri;
    private readonly MessagePartitioningRules _partitioning;
    private readonly IMessageRoute[] _externalSlots;
    private readonly IMessageRoute[] _localSlots;
    private readonly Endpoint[] _externalEndpoints;
    private readonly bool _nativeAcks;

    /// <summary>
    /// The set of local queue URIs that sticky handler fanout will deliver to.
    /// Used by MessageRouter to deduplicate explicit routes to these same queues.
    /// See https://github.com/JasperFx/wolverine/issues/2303
    /// </summary>
    internal HashSet<Uri> StickyHandlerFanoutUris { get; } = new();

    public GlobalPartitionedRoute(Uri uri, MessagePartitioningRules partitioning,
        IMessageRoute[] externalSlots, IMessageRoute[] localSlots, Endpoint[] externalEndpoints,
        bool nativeAcks = false)
    {
        _uri = uri;
        _partitioning = partitioning;
        _externalSlots = externalSlots;
        _localSlots = localSlots;
        _externalEndpoints = externalEndpoints;
        _nativeAcks = nativeAcks;
    }

    private static TimeProvider clockOf(WolverineRuntime? runtime) => runtime?.DurabilitySettings.Clock ?? TimeProvider.System;

    public Envelope CreateForSending(object message, DeliveryOptions? options, ISendingAgent localDurableQueue,
        WolverineRuntime runtime, string? topicName)
    {
        var envelope = new Envelope(message);

        // GH-6174: judged by the application's clock. The runtime is only dereferenced by the local shortcut below,
        // which GH-3709's and GH-4673's tests rely on
        var utcNow = clockOf(runtime).GetUtcNow();
        options?.Override(envelope, utcNow);
        var slot = envelope.SlotForSending(_externalSlots.Length, _partitioning);

        // GH-3709. The local shortcut hands the message straight to the companion local queue when this
        // node already owns the slot, skipping the broker. A native-ack topology has no companion queue
        // to hand it to -- and more to the point, the broker delivery IS the durability story in that
        // mode, so short-circuiting it would drop the message on a crash between send and handling.
        // Always go through the broker.
        // GH-4673. The shortcut is only safe when the message is handled NOW. A scheduled message is
        // handled later -- seconds or hours -- and slot ownership at send time says nothing about who owns
        // the slot when it comes due. Taking the shortcut parks it in the inbox at the companion local
        // queue's address, and that address exists on EVERY node (LocalQueue.IsSingleNodeListener is
        // deliberately false, GH-3856), so whichever node's scheduled poller wins the advisory lock when it
        // comes due executes it -- concurrently with the real slot owner, under the same group id, which
        // is the one thing global partitioning is there to prevent.
        //
        // Parking it at the external slot instead makes ownership a question asked when it is due rather
        // than when it is sent. The owning node's listener picks it up; a non-owner forwards it to the
        // slot through the GH-4645 path. Both answers are correct whoever polls.
        if (!_nativeAcks && !envelope.IsScheduledForLater(utcNow))
        {
            // Check if this slot's exclusive listener is active on the current node
            var externalEndpoint = _externalEndpoints[slot];
            var listeningAgent = runtime.Endpoints.FindListeningAgent(externalEndpoint.Uri);

            // GH-6331: a slot listener that is waiting for its database lock does not own the slot yet. The node
            // that holds the lock still polls the shard queue, so the message has to go there too.
            if (listeningAgent != null && listeningAgent.Status == ListeningStatus.Accepting &&
                listeningAgent.FenceStatus.AllowsExclusiveWork())
            {
                // GH-7020. A node that has just taken the slot sends through the slot's queue until it has read
                // everything that waited there and recovered what the old owner handed back. A message sent straight to
                // the companion queue before then would run ahead of the earlier messages of its group. An ordered broker
                // slot catches up by a round trip through its queue (GH-7122); any other slot's catch-up is null
                var catchUp = externalEndpoint.GlobalPartitionCatchUp;
                if (catchUp != null && !catchUp.IsCaughtUp)
                {
                    return routeWhileCatchingUp(catchUp, slot, message, options, localDurableQueue, runtime, topicName);
                }

                // Local shortcut: route directly to the companion local queue
                return _localSlots[slot].CreateForSending(message, options, localDurableQueue, runtime, topicName);
            }
        }

        // Remote: route through the external transport
        return _externalSlots[slot].CreateForSending(message, options, localDurableQueue, runtime, topicName);
    }

    // GH-7020. A method of its own so the closure is only allocated while a slot catches up, never per message after
    private Envelope routeWhileCatchingUp(GlobalPartitionCatchUp catchUp, int slot, object message,
        DeliveryOptions? options, ISendingAgent localDurableQueue, WolverineRuntime runtime, string? topicName)
    {
        if (catchUp.TryRouteThroughQueue(
                () => _externalSlots[slot].CreateForSending(message, options, localDurableQueue, runtime, topicName),
                out var throughQueue))
        {
            return throughQueue;
        }

        // It caught up meanwhile
        return _localSlots[slot].CreateForSending(message, options, localDurableQueue, runtime, topicName);
    }

    public MessageSubscriptionDescriptor Describe()
    {
        return new MessageSubscriptionDescriptor
        {
            Description = "Global Partitioned",
            Endpoint = _uri,
            Partitions = _externalSlots.Select(x => x.Describe()).ToArray()
        };
    }
}
