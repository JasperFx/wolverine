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
    ///     GH-7106. Testing hook: keep reminders as a process with reflection-based System.Text.Json off does. That switch
    ///     is for the whole process, so a JIT test host cannot turn it off for one application
    /// </summary>
    internal bool ReflectionBasedJsonIsOffForTesting { get; set; }

    /// <summary>
    ///     How many actors one slot may run at the same time. Each actor still processes its own messages strictly one
    ///     at a time; this caps how many different actors in a slot are busy at once, so thousands of busy actors in
    ///     one slot do not mean thousands of handlers hitting the database together. Default 50.
    /// </summary>
    public int MaxConcurrentActorsPerSlot { get; set; } = 50;

    /// <summary>
    ///     GH-7061 (7.5). The most actor messages (and reminders) one node runs at the same time across every slot of
    ///     every actor topology. Each running actor message holds a database connection for its transaction, so past the
    ///     message store's connection pool the handlers would wait for a connection and, past the pool's timeout, fail and
    ///     be dead-lettered. A message over the limit waits in its actor's mailbox for a place instead: it is never
    ///     refused or dead-lettered for it. Left unset (the default), the limit is sized from the main message store's
    ///     connection pool (Max Pool Size, 100 unless the connection string says otherwise), less a fifth of it (at least
    ///     four connections) for Wolverine's own work, and there is no limit when the pool size cannot be read. Set a
    ///     number to choose the limit yourself, or 0 to turn it off
    /// </summary>
    public int? MaxConcurrentActorMessagesPerNode { get; set; }

    /// <summary>
    ///     GH-6944. How many actors one slot keeps in memory. Over the limit, the slot drops the actors that have gone
    ///     longest without a message, as idle passivation does: they stay registered as passivated, their reminders still
    ///     fire, and a message or a reminder loads them again. An actor that is running, has messages waiting or is paused
    ///     is never dropped. A starting slot loads no more than this many, the most recently active first. Off (null) by
    ///     default, which keeps every registered actor in memory
    /// </summary>
    public int? MaxLoadedActorsPerSlot { get; set; }

    /// <summary>
    ///     GH-6944. Whether a slot loads its registered actors into memory as it starts on a node. On by default. Turned
    ///     off, every actor is loaded by its first message instead, which spreads the reads out over time
    /// </summary>
    public bool EagerLoad { get; set; } = true;

    /// <summary>
    ///     GH-6946. Whether a node whose actor topology layout (slot count, hashing, placement of its actor types)
    ///     disagrees with the recorded one, while another node is alive, refuses to start. Off by default: the node starts
    ///     and logs an error that names the topology and what differs
    /// </summary>
    public bool RefuseLayoutMismatch { get; set; }

    /// <summary>
    ///     GH-7105. Whether a node that was out of touch holds its actors until it knows it still owns them. Another node takes
    ///     over the slots of a node that has written no health check for <see cref="DurabilitySettings.StaleNodeTimeout" />,
    ///     and a node that was frozen that long (a paused VM, a laptop's sleep) does not know it when it wakes up. With this on,
    ///     such a node runs no actor message and fires no reminder until it has written a health check and read from the message
    ///     store that the slot is still its own. The same happens after an outage of the message store that lasted that long.
    ///     It applies to a <see cref="DurabilityMode.Balanced" /> cluster with slots on a transport that does nothing about it
    ///     by itself, such as RabbitMQ or Azure Service Bus. Slots on database queues have their own fence, see
    ///     <see cref="DurabilitySettings.FenceExclusiveDatabaseQueueListeners" />. On by default
    /// </summary>
    public bool HoldSlotsWhenOutOfTouch { get; set; } = true;

    /// <summary>
    ///     GH-6949. A testing switch: keep no actor in memory between messages, so every message runs against the actor
    ///     freshly loaded from storage, document and event-sourced actors alike. GH-7097: an event-sourced actor is rebuilt
    ///     from its stream's events alone, never read from the store's inline snapshot. A member that is not saved with the
    ///     actor's state is then lost by the very next message, in a test, instead of on the day a slot moves in
    ///     production. Slower, since every message loads its actor; Wolverine logs a warning when it is on outside the
    ///     Development environment. Off by default
    /// </summary>
    public bool ReloadOnEveryMessage { get; set; }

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

        _topology = ActorTopology.Build(this, configure, () => MaxConcurrentActorsPerSlot, () => MaxLoadedActorsPerSlot);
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
    ///     GH-6957 (7.5). How long an actor's <c>OnPassivating</c> method gets. After that its
    ///     <see cref="CancellationToken" /> is cancelled, Wolverine stops waiting for it, and the actor leaves memory all
    ///     the same. Default 5 seconds
    /// </summary>
    public TimeSpan OnPassivatingTimeout { get; set; } = 5.Seconds();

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
    ///     GH-7109 (7.5). How often the node that owns a slot reads the slot's reminders from the message store again, to
    ///     find the ones another writer added, moved or deleted: a second node that thinks it owns the slot too, or an actor
    ///     message run with <c>InvokeAsync()</c> on a node that does not own the actor. The slots take turns, so they do not
    ///     all read at once. Default 1 minute. <see cref="TimeSpan.Zero" /> turns it off, and a slot then reads them only
    ///     when it starts. GH-7121 (7.6): a slot reads all of its reminders only when it starts. Each read after that asks
    ///     only for the ones due within two of these intervals (or one and a <see cref="ReminderPollingTime" />, if that is
    ///     longer), and the slot keeps the later ones it holds until they are due that soon
    /// </summary>
    public TimeSpan ReminderReloadTime { get; set; } = 1.Minutes();

    /// <summary>
    ///     GH-6257. How long after a failed reminder message the reminder is delivered again. Default 30 seconds
    /// </summary>
    public TimeSpan ReminderRetryDelay { get; set; } = 30.Seconds();

    /// <summary>
    ///     GH-6948. How many due reminders one slot delivers per poll, the earliest first. A slot that starts with a backlog
    ///     of overdue reminders then spreads them over several polls instead of handling them all at once. Off (null) by
    ///     default
    /// </summary>
    public int? MaxRemindersPerPoll { get; set; }

    /// <summary>
    ///     GH-6338. How long a long-running step (<see cref="ActorStep" />) of any actor type may go without reporting
    ///     progress before a reader should suspect it is stuck, unless the actor type or the step itself says otherwise.
    ///     Carried as <see cref="ActorProgress.ExpectedProgressWithin" />. Null (the default) declares nothing
    /// </summary>
    public TimeSpan? ExpectProgressWithin { get; set; }

    /// <summary>
    ///     GH-6939. How long <c>AskActorAsync()</c> waits for an answer when the caller names no timeout. Default 5
    ///     seconds, like <c>DefaultRemoteInvocationTimeout</c>. An ask of an actor on another node waits 10 seconds more when
    ///     the nodes talk to each other through the database control queue, which a quiet node only reads every 5 seconds.
    ///     There is no ask without a timeout
    /// </summary>
    public TimeSpan DefaultAskTimeout { get; set; } = 5.Seconds();

    /// <summary>
    ///     GH-6939. The most actors one chain of asks through actors' mailboxes may span, the actor asked included: with
    ///     the default of 8, an ask that would make a ninth actor wait is refused before it is sent
    /// </summary>
    public int MaxAskChainLength { get; set; } = 8;

    /// <summary>
    ///     GH-6942. Log a warning, and count it, when an actor's mailbox reaches this many waiting messages. Off (null) by
    ///     default
    /// </summary>
    public int? DeepMailboxWarning { get; set; }

    /// <summary>
    ///     GH-6942. Give every actor a control lane: Wolverine's own controls (<c>StopAsync()</c>, <c>PassivateAsync()</c>
    ///     and the reminder controls) wait only for the message that is running, not for the messages waiting in the
    ///     mailbox, and a stop or a reminder control is handled even while the actor is paused. Passivating a paused actor
    ///     still waits for the resume, and a long-running step still holds a control up until it ends. Off by default, so a
    ///     control stays ordered with the actor's own messages, as before
    /// </summary>
    public bool ControlLane { get; set; }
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
    ///     GH-6259. Give this actor type a global partitioned topology of its own instead of the default one: heavy work,
    ///     such as imports, can then use a few slots running one actor each, spread over the cluster like any other
    ///     global partitioned slots. Configure it with any transport's sharded endpoints, for example
    ///     <c>t.UseShardedPostgresqlQueues("imports", 4)</c>
    /// </summary>
    public ActorTypeOptions GlobalPartitioned(Action<GlobalPartitionedMessageTopology> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (Topology != null)
        {
            throw new InvalidOperationException("This actor type's topology has already been configured");
        }

        Topology = ActorTopology.Build(_parent, configure,
            () => MaxConcurrentActorsPerSlot ?? _parent.MaxConcurrentActorsPerSlot,
            () => MaxLoadedActorsPerSlot ?? _parent.MaxLoadedActorsPerSlot);
        return this;
    }

    internal ActorTopology? Topology { get; private set; }

    /// <summary>
    ///     GH-7059. Keep this actor type's own slots (<see cref="GlobalPartitioned" />) to the nodes that carry every one of
    ///     <paramref name="labels" /> in <c>opts.Durability.NodeLabels</c>: imports on the nodes with the memory or the file
    ///     share for them. When no live node carries the labels, the slots stay unassigned, their actors run nowhere else,
    ///     and that is logged and reported on each slot's agent until a labelled node joins. The same as calling
    ///     <c>OnlyOnNodesWith()</c> on the topology inside <see cref="GlobalPartitioned" />
    /// </summary>
    public ActorTypeOptions OnlyOnNodesWith(params string[] labels)
    {
        if (Topology == null)
        {
            throw new InvalidOperationException(
                $"Give this actor type a topology of its own with {nameof(GlobalPartitioned)}() before {nameof(OnlyOnNodesWith)}(), or call OnlyOnNodesWith() on the default topology inside actors.GlobalPartitioned(...)");
        }

        Topology.Global.OnlyOnNodesWith(labels);
        return this;
    }

    /// <summary>
    ///     GH-6947. Place each actor of this type by a key worked out from its id, instead of by its whole identity, so
    ///     related actors share a slot: every actor of any type placed under the same <paramref name="name" /> with the
    ///     same key lands in the same slot. The key is worked out on every node from the id alone, so a message is still
    ///     routed without a lookup. The name is recorded in the topology's layout, so every node has to agree on it, and
    ///     changing it, like changing the key, is a change that needs every node stopped. For example
    ///     <c>x.PlaceBy("order", id => id.Split('/')[0])</c> puts the lines <c>order-123/line-4</c> and
    ///     <c>order-123/line-7</c> in one slot
    /// </summary>
    public ActorTypeOptions PlaceBy(string name, Func<string, string> keyFromId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(keyFromId);
        assertPlacementNotSet();
        Placement = new ActorPlacementRule($"key:{name}", null, keyFromId, name);
        return this;
    }

    /// <summary>
    ///     GH-6947. Place each actor of this type in the slot of an actor of type <typeparamref name="TActor" />, whose id
    ///     is worked out from this actor's id: an order line in its order's slot, with
    ///     <c>x.PlaceWith&lt;Order&gt;(id => id.Split('/')[0])</c>. Both types have to be on the same topology. A message
    ///     between the two never leaves the node
    /// </summary>
    public ActorTypeOptions PlaceWith<TActor>(Func<string, string> otherIdFromId) where TActor : Saga
    {
        ArgumentNullException.ThrowIfNull(otherIdFromId);
        assertPlacementNotSet();
        Placement = new ActorPlacementRule(null, typeof(TActor), otherIdFromId, null);
        return this;
    }

    private void assertPlacementNotSet()
    {
        if (Placement != null)
        {
            throw new InvalidOperationException("This actor type's placement has already been configured");
        }
    }

    internal ActorPlacementRule? Placement { get; private set; }

    /// <summary>
    ///     GH-5632. Keep the registry rows of completed actors of this type for this long, say for a history of runs, and
    ///     purge them afterwards. By default a completed actor's row is deleted right away, unless the actor type keeps
    ///     its completed saga state (<c>[RetainWhenCompleted]</c>, <c>RetainCompletedSagas()</c> or the retention its
    ///     Wolverine.Http status endpoint implies), in which case the row is kept as long as the state. A declared
    ///     actor's Completed row is never purged, whatever this says, so it never runs again
    /// </summary>
    public TimeSpan? KeepCompletedFor { get; set; }

    /// <summary>
    ///     GH-6259. How many actors of this type one of its own slots runs at the same time. Only used with
    ///     <see cref="GlobalPartitioned" />; falls back to <see cref="ActorOptions.MaxConcurrentActorsPerSlot" />
    /// </summary>
    public int? MaxConcurrentActorsPerSlot { get; set; }

    /// <summary>
    ///     GH-6944. How many actors one of this type's own slots keeps in memory. Only used with
    ///     <see cref="GlobalPartitioned" />; falls back to <see cref="ActorOptions.MaxLoadedActorsPerSlot" />
    /// </summary>
    public int? MaxLoadedActorsPerSlot { get; set; }

    /// <summary>
    ///     Passivate an actor of this type after it has been idle this long: drop it from memory while it stays
    ///     registered, its reminders still fire, and a message or a reminder loads it again. Off (null) by default, which
    ///     keeps every registered actor in memory.
    /// </summary>
    public TimeSpan? IdleTimeout { get; set; }

    /// <summary>
    ///     GH-6338. How long a long-running step of this actor type may go without reporting progress before a reader
    ///     should suspect it is stuck, unless the step declares its own with <see cref="ActorStep.ExpectProgressWithin" />.
    ///     Falls back to <see cref="ActorOptions.ExpectProgressWithin" />
    /// </summary>
    public TimeSpan? ExpectProgressWithin { get; set; }

    /// <summary>
    ///     GH-6942. Bound the mailbox of each actor of this type to <paramref name="limit" /> waiting messages, and say
    ///     what happens to a message that arrives when it is full. Off by default: a mailbox has no limit unless one is
    ///     set. A message over the limit does not count toward its slot's buffering limit, so one flooded actor does not
    ///     stop the other actors in its slot. Wolverine's own controls (stop, passivate and the reminder controls) are
    ///     never refused by the limit
    /// </summary>
    public ActorTypeOptions MailboxLimit(int limit, ActorMailboxOverflow overflow = ActorMailboxOverflow.DeadLetter)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit), "A mailbox limit must be positive");
        MailboxLimitValue = limit;
        Overflow = overflow;
        return this;
    }

    internal int? MailboxLimitValue { get; private set; }
    internal ActorMailboxOverflow Overflow { get; private set; }

    /// <summary>
    ///     GH-6943. Park an actor of this type once <paramref name="failures" /> of its messages have failed for good within
    ///     <paramref name="within" />: dead-lettered, or discarded by an error policy. Its reminders' failed messages count
    ///     too; a failed ask, an attempt that will be retried and the retry after a stale copy do not. A parked actor is
    ///     paused, with the budget and its last failure as the reason, and its registry row says it is parked. It holds its
    ///     messages in order until <c>IActorRegistry.ResumeAsync()</c> lets it go again. Off by default. A type declared
    ///     with <c>[Actor(Pausable = false)]</c> cannot have one
    /// </summary>
    public ActorTypeOptions ParkAfter(int failures, TimeSpan within)
    {
        if (failures <= 0) throw new ArgumentOutOfRangeException(nameof(failures), "A failure budget must be positive");
        if (within <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(within), "A failure budget needs a positive window");
        FailureBudget = new ActorFailureBudget(failures, within);
        return this;
    }

    internal ActorFailureBudget? FailureBudget { get; private set; }
}

/// <summary>
///     GH-6942. What happens to a message that arrives when its actor's mailbox is full. Whatever the policy, the messages
///     that were accepted keep their order
/// </summary>
public enum ActorMailboxOverflow
{
    /// <summary>The message goes to the dead letter queue, with an <see cref="ActorMailboxFullException" /></summary>
    DeadLetter,

    /// <summary>
    ///     The message that arrives is dropped, logged and counted, and the older ones in the mailbox stay. For messages
    ///     that can be lost without harm, because another one follows
    /// </summary>
    Discard,

    /// <summary>
    ///     The message is kept, and the actor is parked (GH-6943): the limit is a trip wire. The parked actor holds its
    ///     messages in order until it is resumed
    /// </summary>
    Park
}

/// <summary>GH-6943. How many final failures within how long park an actor</summary>
public sealed record ActorFailureBudget(int Failures, TimeSpan Within)
{
    public override string ToString() => $"{Failures} failure(s) within {Within}";
}

/// <summary>
///     GH-6942. A message arrived when its actor's mailbox already held as many messages as the actor type's mailbox
///     limit allows
/// </summary>
public class ActorMailboxFullException : Exception
{
    public ActorMailboxFullException(string actor, int limit)
        : base($"The mailbox of actor {actor} was full: it already held {limit} message(s), its actor type's mailbox limit")
    {
        Actor = actor;
        Limit = limit;
    }

    public string Actor { get; }
    public int Limit { get; }
}

/// <summary>
///     The global partitioned topology one set of actors is placed on, and one <see cref="ActorSlot" /> per slot
/// </summary>
internal sealed class ActorTopology
{
    private readonly ActorOptions _options;

    private readonly Func<int> _maxConcurrentActorsPerSlot;
    private readonly Func<int?> _maxLoadedActorsPerSlot;

    /// <summary>
    ///     Build a global partitioned topology for actors and register it with the other global partitioned topologies,
    ///     so its slots get exclusive listeners, the companion local queues, the local shortcut and the handoff drain.
    ///     Its message types are added at startup, once the actor types are known
    /// </summary>
    internal static ActorTopology Build(ActorOptions options, Action<GlobalPartitionedMessageTopology> configure,
        Func<int> maxConcurrentActorsPerSlot, Func<int?> maxLoadedActorsPerSlot)
    {
        var global = new GlobalPartitionedMessageTopology(options.Parent);
        configure(global);

        var topology = new ActorTopology(options, global, maxConcurrentActorsPerSlot, maxLoadedActorsPerSlot);
        options.Parent.MessagePartitioning.GlobalPartitionedTopologies.Add(global);
        return topology;
    }

    private ActorTopology(ActorOptions options, GlobalPartitionedMessageTopology global, Func<int> maxConcurrentActorsPerSlot,
        Func<int?> maxLoadedActorsPerSlot)
    {
        _options = options;
        _maxConcurrentActorsPerSlot = maxConcurrentActorsPerSlot;
        _maxLoadedActorsPerSlot = maxLoadedActorsPerSlot;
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

            // GH-7056. In Balanced mode, a slot on these database queues is fenced unless the application says otherwise.
            // Oracle too (7.5): its fence needs EXECUTE on SYS.DBMS_LOCK, and the Oracle transport fails the node at
            // startup without it rather than leave a slot standing still for want of a grant
            slot.External.FencedByDefaultInBalancedMode = FencedByDefaultSchemes.Contains(slot.External.Uri.Scheme);

            // GH-7057. And a transport can give its actor slots defaults of their own (RabbitMQ: a single active consumer)
            slot.External.IsActorSlot = true;
        }
    }

    /// <summary>GH-7056. The database queue transports whose actor slots are fenced by default in Balanced mode</summary>
    internal static readonly string[] FencedByDefaultSchemes = ["postgresql", "sqlserver", "mysql", "oracle"];

    /// <summary>
    ///     GH-7105. The slot transports that keep the last owner of a slot from going on by themselves, or have only one node:
    ///     the database queues with their fence, and SQLite. GH-7146: not Kafka and Pulsar. Their consumer group and exclusive
    ///     subscription keep a second node from reading a slot, but not a frozen node from running what it had already read
    /// </summary>
    internal static readonly string[] SchemesWithAFenceOfTheirOwn = [..FencedByDefaultSchemes, "sqlite"];

    public string Name { get; }

    public GlobalPartitionedMessageTopology Global { get; }

    public ActorSlot[] Slots { get; }

    public int MaxConcurrentActorsPerSlot => _maxConcurrentActorsPerSlot();

    /// <summary>GH-6944. How many actors one slot of this topology keeps in memory, or null for no limit</summary>
    public int? MaxLoadedActorsPerSlot => _maxLoadedActorsPerSlot() is { } limit and > 0 ? limit : null;

    public TimeSpan ReminderRetryDelay => _options.ReminderRetryDelay;

    /// <summary>GH-7105</summary>
    public bool HoldsSlotsWhenOutOfTouch => _options.HoldSlotsWhenOutOfTouch;

    /// <summary>GH-6949</summary>
    public bool ReloadOnEveryMessage => _options.ReloadOnEveryMessage;

    public ActorSlot SlotFor(string placementKey)
    {
        return Slots[ActorIdentity.SlotFor(ActorIdentity.PlacementHash(placementKey), Slots.Length)];
    }
}

/// <summary>
///     GH-6947. How one actor type is placed when it is not placed by its whole identity or its tenant: by a named key, or
///     with an actor of another type
/// </summary>
internal sealed record ActorPlacementRule(string? Description, Type? WithType, Func<string, string> FromId, string? Name);
