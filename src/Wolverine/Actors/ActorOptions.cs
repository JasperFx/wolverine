using Wolverine.Configuration;
using Wolverine.Runtime.Partitioning;

namespace Wolverine.Actors;

/// <summary>
///     GH-6255. Configures actors: the global partitioned topology the actors are placed on, and how many actors one
///     slot runs at the same time. Passed to <c>opts.UseActors(...)</c>.
/// </summary>
public sealed class ActorOptions
{
    private readonly WolverineOptions _parent;
    private ActorTopology? _topology;

    internal ActorOptions(WolverineOptions parent)
    {
        _parent = parent;
    }

    internal WolverineOptions Parent => _parent;

    /// <summary>
    ///     How many actors one slot may run at the same time. Each actor still processes its own messages strictly one
    ///     at a time; this caps how many different actors in a slot are busy at once, so thousands of busy actors in
    ///     one slot do not mean thousands of handlers hitting the database together. Default 50.
    /// </summary>
    public int MaxConcurrentActorsPerSlot { get; set; } = 50;

    /// <summary>
    ///     Place actors on a global partitioned topology of their own. Configure it like any other global partitioned
    ///     topology, with any transport's sharded endpoints, for example <c>t.UseShardedPostgresqlQueues("actors", 8)</c>
    ///     or <c>t.UseShardedRabbitQueues("actors", 8)</c>. Wolverine adds every message type an actor handles to it.
    ///     Each slot is owned by one node of the cluster at a time, and that node keeps the slot's actors in memory. A
    ///     message an actor sends to an actor in a slot this node owns, itself included, never leaves the node.
    /// </summary>
    public ActorOptions GlobalPartitioned(Action<GlobalPartitionedMessageTopology> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (_topology != null)
        {
            throw new InvalidOperationException("The actor topology has already been configured");
        }

        var global = new GlobalPartitionedMessageTopology(_parent);
        configure(global);

        _topology = new ActorTopology(this, global);

        // Registered as an ordinary global partitioned topology, so its slots get exclusive listeners, the companion
        // local queues, the local shortcut and the handoff drain. Its message types are added once the actor types are
        // known, at startup
        _parent.MessagePartitioning.GlobalPartitionedTopologies.Add(global);

        return this;
    }

    internal ActorTopology? Topology => _topology;

    internal IEnumerable<ActorTopology> AllTopologies()
    {
        if (_topology != null) yield return _topology;
    }
}

/// <summary>
///     The global partitioned topology one set of actors is placed on, and one <see cref="ActorSlot" /> per slot
/// </summary>
internal sealed class ActorTopology
{
    private readonly ActorOptions _options;

    public ActorTopology(ActorOptions options, GlobalPartitionedMessageTopology global)
    {
        _options = options;
        Global = global;

        if (global.UsesNativeAcks)
        {
            throw new InvalidActorException(
                $"Actors cannot use a global partitioned topology with {nameof(GlobalPartitionedMessageTopology.ProcessInParallelWithNativeAcks)}(): an actor's messages run in its mailbox on the companion local queue of its slot, which that mode removes");
        }

        var external = global.ExternalTopology ?? throw new InvalidActorException(
            "The actor topology needs sharded endpoints for its slots, such as t.UseShardedPostgresqlQueues(\"actors\", 8) or t.UseShardedRabbitQueues(\"actors\", 8)");

        var local = global.LocalTopology ?? throw new InvalidActorException(
            "The actor topology has no companion local queues");

        if (global.SlotMode != EndpointMode.Durable)
        {
            throw new InvalidActorException(
                $"The actor topology must be durable, but it is {global.SlotMode}. An actor's messages are kept in the inbox until its state is saved");
        }

        // The topology Uri is {scheme}://{base name}
        Name = external.Uri.Segments.Last().Trim('/').ToLowerInvariant();

        Slots = external.Slots
            .Select((endpoint, index) => new ActorSlot(this, endpoint, local.Slots[index], index))
            .ToArray();

        foreach (var slot in Slots)
        {
            // The companion local queue runs the slot's mailboxes
            slot.Companion.ActorSlot = slot;
        }
    }

    public string Name { get; }

    public GlobalPartitionedMessageTopology Global { get; }

    public ActorSlot[] Slots { get; }

    public int MaxConcurrentActorsPerSlot => _options.MaxConcurrentActorsPerSlot;

    public ActorSlot SlotFor(string placementKey)
    {
        return Slots[ActorIdentity.SlotFor(ActorIdentity.PlacementHash(placementKey), Slots.Length)];
    }
}
