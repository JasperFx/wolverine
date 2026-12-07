using JasperFx.Core;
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

    private readonly Dictionary<Type, ActorTypeOptions> _types = new();
    private readonly List<object> _declared = new();

    /// <summary>
    ///     GH-6256. Configure one actor type, such as the idle timeout after which its actors are passivated
    /// </summary>
    public ActorOptions ForActor<TActor>(Action<ActorTypeOptions> configure) where TActor : Actor
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(OptionsFor(typeof(TActor)));
        return this;
    }

    internal ActorTypeOptions OptionsFor(Type actorType)
    {
        if (!_types.TryGetValue(actorType, out var options))
        {
            options = new ActorTypeOptions();
            _types[actorType] = options;
        }

        return options;
    }

    /// <summary>
    ///     GH-6256. Declare a well-known actor by the message that starts it. At startup Wolverine inserts the actor's
    ///     registry row only if it is absent, and only the node that inserted it sends the message, so several nodes
    ///     starting together start the actor once. A declared actor keeps its row as Completed when it finishes, so it
    ///     never runs again.
    /// </summary>
    /// <param name="startMessage">A message that starts an actor and carries its id</param>
    public ActorOptions Declare(object startMessage)
    {
        ArgumentNullException.ThrowIfNull(startMessage);
        _declared.Add(startMessage);
        return this;
    }

    internal IReadOnlyList<object> Declared => _declared;

    /// <summary>
    ///     GH-6256. How often a slot looks for actors that have been idle longer than their type's idle timeout.
    ///     Default 30 seconds
    /// </summary>
    public TimeSpan PassivationPollingTime { get; set; } = 30.Seconds();

    /// <summary>
    ///     GH-6256. How many registered actors a slot loads into memory at a time when it starts. Default 100
    /// </summary>
    public int LoadBatchSize { get; set; } = 100;

    /// <summary>
    ///     GH-6257. How often a slot looks for reminders that have come due. Default 1 second, which is also the
    ///     resolution of a reminder
    /// </summary>
    public TimeSpan ReminderPollingTime { get; set; } = 1.Seconds();

    /// <summary>
    ///     GH-6257. How long after a failed reminder message the reminder is delivered again. Default 30 seconds
    /// </summary>
    public TimeSpan ReminderRetryDelay { get; set; } = 30.Seconds();
}

/// <summary>
///     GH-6256. Configuration for one actor type
/// </summary>
public sealed class ActorTypeOptions
{
    /// <summary>
    ///     Passivate an actor of this type after it has been idle this long: drop it from memory while it stays
    ///     registered, its reminders still fire, and a message or a reminder loads it again. Off (null) by default, which
    ///     keeps every registered actor in memory.
    /// </summary>
    public TimeSpan? IdleTimeout { get; set; }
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

    public TimeSpan ReminderRetryDelay => _options.ReminderRetryDelay;

    public ActorSlot SlotFor(string placementKey)
    {
        return Slots[ActorIdentity.SlotFor(ActorIdentity.PlacementHash(placementKey), Slots.Length)];
    }
}
