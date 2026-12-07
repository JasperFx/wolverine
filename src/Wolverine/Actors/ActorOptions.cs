using JasperFx.Core;
using Wolverine.Configuration;
using Wolverine.Runtime.Partitioning;

namespace Wolverine.Actors;

/// <summary>
///     GH-6255. Configures actors: the slot topology the actors are placed on, and how many actors one slot runs at
///     the same time. Passed to <c>opts.UseActors(...)</c>.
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
    ///     Place actors on this sharded topology: each of its endpoints is one slot, owned by one node of the cluster
    ///     at a time through an <c>actors://</c> agent. Transport packages add shorthands, such as
    ///     <c>UseShardedPostgresqlQueues()</c>. The slot endpoints are always durable.
    /// </summary>
    public ActorOptions UseShardedTopology(Func<WolverineOptions, PartitionedMessageTopology> topology)
    {
        ArgumentNullException.ThrowIfNull(topology);
        if (_topology != null)
        {
            throw new InvalidOperationException("The actor slot topology has already been configured");
        }

        var built = topology(_parent);
        _topology = new ActorTopology(this, built, () => MaxConcurrentActorsPerSlot);
        return this;
    }

    internal ActorTopology? Topology => _topology;

    internal IEnumerable<ActorTopology> AllTopologies()
    {
        if (_topology != null) yield return _topology;

        // GH-6259. Actor types with slots of their own
        foreach (var type in _types.Values)
        {
            if (type.Topology != null) yield return type.Topology;
        }
    }

    private readonly Dictionary<Type, ActorTypeOptions> _types = new();
    private readonly List<object> _declared = new();

    /// <summary>
    ///     GH-6256. Configure one actor type, such as the idle timeout after which its actors are passivated
    /// </summary>
    public ActorOptions ForActor<TActor>(Action<ActorTypeOptions> configure) where TActor : Saga
    {
        if (!ActorTypes.IsActorType(typeof(TActor)))
        {
            throw new ArgumentOutOfRangeException(nameof(TActor), $"{typeof(TActor).Name} is not an Actor or an EventSourcedActor");
        }

        ArgumentNullException.ThrowIfNull(configure);
        configure(OptionsFor(typeof(TActor)));
        return this;
    }

    internal ActorTypeOptions OptionsFor(Type actorType)
    {
        if (!_types.TryGetValue(actorType, out var options))
        {
            options = new ActorTypeOptions(this);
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
    private readonly ActorOptions _parent;

    internal ActorTypeOptions(ActorOptions parent)
    {
        _parent = parent;
    }

    /// <summary>
    ///     GH-6259. Give this actor type slots of its own instead of the default topology: heavy work, such as imports,
    ///     can then use a few slots running one actor each, spread over the cluster as ordinary agents. Transport
    ///     packages add shorthands, such as <c>UseShardedPostgresqlQueues()</c>
    /// </summary>
    public ActorTypeOptions UseShardedTopology(Func<WolverineOptions, PartitionedMessageTopology> topology)
    {
        ArgumentNullException.ThrowIfNull(topology);
        if (Topology != null)
        {
            throw new InvalidOperationException("This actor type's slot topology has already been configured");
        }

        Topology = new ActorTopology(_parent, topology(_parent.Parent),
            () => MaxConcurrentActorsPerSlot ?? _parent.MaxConcurrentActorsPerSlot);
        return this;
    }

    internal ActorTopology? Topology { get; private set; }

    /// <summary>
    ///     GH-5632. Keep the registry rows of completed actors of this type for this long, say for a history of runs, and
    ///     purge them afterwards. By default a completed actor's row is deleted right away, unless the actor type keeps
    ///     its completed saga state (<c>[RetainWhenCompleted]</c> or <c>RetainCompletedSagas()</c>), in which case the
    ///     row is kept as long as the state. A declared actor's Completed row is never purged, whatever this says, so it
    ///     never runs again
    /// </summary>
    public TimeSpan? KeepCompletedFor { get; set; }

    /// <summary>
    ///     GH-6259. How many actors of this type one of its own slots runs at the same time. Only used with
    ///     <see cref="UseShardedTopology" />; falls back to <see cref="ActorOptions.MaxConcurrentActorsPerSlot" />
    /// </summary>
    public int? MaxConcurrentActorsPerSlot { get; set; }

    /// <summary>
    ///     Passivate an actor of this type after it has been idle this long: drop it from memory while it stays
    ///     registered, its reminders still fire, and a message or a reminder loads it again. Off (null) by default, which
    ///     keeps every registered actor in memory.
    /// </summary>
    public TimeSpan? IdleTimeout { get; set; }
}

/// <summary>
///     The slots one set of actors is placed on: one endpoint, and one <c>actors://</c> agent, per slot
/// </summary>
internal sealed class ActorTopology
{
    private readonly ActorOptions _options;

    private readonly Func<int> _maxConcurrentActorsPerSlot;

    public ActorTopology(ActorOptions options, PartitionedMessageTopology inner, Func<int> maxConcurrentActorsPerSlot)
    {
        _options = options;
        _maxConcurrentActorsPerSlot = maxConcurrentActorsPerSlot;
        Inner = inner;

        // actors://{base name}/{slot} -- the topology Uri is shard://{scheme}/{base name}
        Name = inner.Uri.Segments.Last().Trim('/').ToLowerInvariant();

        Slots = inner.Slots.Select((endpoint, index) => new ActorSlot(this, endpoint, index)).ToArray();

        foreach (var slot in Slots)
        {
            var endpoint = slot.Endpoint;
            endpoint.ActorSlot = slot;
            endpoint.IsListener = true;
            endpoint.ListenerScope = ListenerScope.Exclusive;
            endpoint.Mode = EndpointMode.Durable;
        }
    }

    public string Name { get; }

    public PartitionedMessageTopology Inner { get; }

    public ActorSlot[] Slots { get; }

    public int MaxConcurrentActorsPerSlot => _maxConcurrentActorsPerSlot();

    public TimeSpan ReminderRetryDelay => _options.ReminderRetryDelay;

    public Uri AgentUriFor(int slot) => new($"{ActorSlotAgentFamily.SchemeName}://{Name}/{slot}");

    public ActorSlot SlotFor(string placementKey)
    {
        return Slots[ActorIdentity.SlotFor(ActorIdentity.PlacementHash(placementKey), Slots.Length)];
    }
}
