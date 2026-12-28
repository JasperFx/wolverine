using JasperFx.Descriptors;

namespace Wolverine.Configuration.Capabilities;

/// <summary>
/// GH-6299. How one <c>Actor</c> or <c>EventSourcedActor</c> type is configured, so a monitoring tool
/// such as CritterWatch can describe the actor instances it lists through <c>IActorRegistry.QueryAsync</c> without
/// re-deriving any of Wolverine's rules. Reported as <see cref="SagaDescriptor.Actor" /> on the saga descriptor of an
/// actor type, and null on every other saga. Read from the actor types Wolverine builds when the host starts, so it is
/// only filled in for a started host that turned actors on with <c>opts.UseActors()</c>.
/// </summary>
public class ActorDescriptor
{
    /// <summary>
    /// The stable name of the actor type, the <c>{name}</c> in <c>actor://{name}/{id}</c> and the <c>Alias</c> of its
    /// registry rows: <c>[Actor("...")]</c>, or the type name in lower case
    /// </summary>
    public string Alias { get; set; } = null!;

    /// <summary>Whether every actor of this type in one tenant is placed in the same slot</summary>
    public bool TenantPlacement { get; set; }

    /// <summary>
    ///     GH-6947. How actors of this type are placed: <c>identity</c>, <c>tenant</c>, <c>key:{name}</c> for
    ///     <c>PlaceBy()</c>, or <c>with:{alias}</c> for <c>PlaceWith&lt;T&gt;()</c>
    /// </summary>
    public string? Placement { get; set; }

    /// <summary>Whether this is an <c>EventSourcedActor</c>, whose state is its own event stream</summary>
    public bool IsEventSourced { get; set; }

    /// <summary>
    /// GH-6339. Whether actors of this type may be paused with <c>IActorRegistry.PauseAsync</c>:
    /// <c>[Actor(..., Pausable = false)]</c> opts a type out
    /// </summary>
    public bool Pausable { get; set; } = true;

    /// <summary>How long an actor of this type may sit idle before it is passivated, or null to keep it in memory</summary>
    public TimeSpan? IdleTimeout { get; set; }

    /// <summary>
    /// How long the registry row of a completed actor of this type is kept, or null when it is deleted right away
    /// </summary>
    public TimeSpan? KeepCompletedFor { get; set; }

    /// <summary>
    /// GH-6338. How long a long-running step of this actor type may go without reporting progress before a reader
    /// should suspect it is stuck (<c>ActorTypeOptions.ExpectProgressWithin</c>, or <c>ActorOptions.ExpectProgressWithin</c>
    /// for every actor type), or null when nothing is declared. A step can declare its own, which its progress carries
    /// </summary>
    public TimeSpan? ExpectProgressWithin { get; set; }

    /// <summary>GH-6942. The most messages an actor's mailbox holds, or null for no limit</summary>
    public int? MailboxLimit { get; set; }

    /// <summary>GH-6942. What happens to a message that arrives at a full mailbox: DeadLetter, Discard or Park</summary>
    public string? MailboxOverflow { get; set; }

    /// <summary>GH-6943. How many final failures park an actor, or null when the type has no failure budget</summary>
    public int? ParkAfterFailures { get; set; }

    /// <summary>GH-6943. Within how long those failures park an actor</summary>
    public TimeSpan? ParkWithin { get; set; }

    /// <summary>The global partitioned topology the actors of this type are placed on</summary>
    public ActorTopologyDescriptor Topology { get; set; } = new();

    /// <summary>The recurring reminders declared on the actor type with <c>[ActorReminder]</c></summary>
    public List<ActorReminderDescriptor> Reminders { get; set; } = [];

    /// <summary>
    /// The message types whose handler takes an <c>ActorStep</c>: they run a long-running step, which reports its
    /// progress and can be cancelled with <c>IActorRegistry.CancelStepAsync</c>
    /// </summary>
    public List<TypeDescriptor> StepMessages { get; set; } = [];

    /// <summary>The well-known actors of this type declared with <c>ActorOptions.Declare()</c></summary>
    public List<DeclaredActorDescriptor> Declared { get; set; } = [];
}

/// <summary>
/// GH-6299. The global partitioned topology an actor type is placed on
/// </summary>
public class ActorTopologyDescriptor
{
    /// <summary>The topology's name, the base name of its sharded endpoints</summary>
    public string Name { get; set; } = null!;

    /// <summary>How many slots the topology has</summary>
    public int SlotCount { get; set; }

    /// <summary>
    /// True when the actor type has slots of its own (<c>ForActor&lt;T&gt;(x =&gt; x.GlobalPartitioned(...))</c>),
    /// false when it shares the default actor topology of <c>opts.UseActors()</c>
    /// </summary>
    public bool HasOwnSlots { get; set; }

    /// <summary>How many actors one slot of this topology runs at the same time</summary>
    public int MaxConcurrentActorsPerSlot { get; set; }

    /// <summary>
    /// The Uri of each slot's sharded endpoint, by slot number. The node whose exclusive listener holds a slot's
    /// endpoint owns the slot, so a console can match a slot to its owning node through the listener assignments it
    /// already reads
    /// </summary>
    public List<string> SlotEndpoints { get; set; } = [];

    /// <summary>
    /// GH-6337. The agent Uri of each slot's exclusive listener, by slot number. A slot is an agent like any other, so
    /// it can be pinned to a node or paused with <c>IAgentRuntime.ApplyRestrictionsAsync()</c>, which moves or holds
    /// every actor in that slot
    /// </summary>
    public List<string> SlotAgents { get; set; } = [];
}

/// <summary>
/// GH-6299. One recurring reminder declared on an actor type with <c>[ActorReminder]</c>
/// </summary>
public class ActorReminderDescriptor
{
    /// <summary>The reminder's name, unique per actor</summary>
    public string Name { get; set; } = null!;

    /// <summary>The message the reminder delivers to the actor</summary>
    public TypeDescriptor MessageType { get; set; } = null!;

    /// <summary>Set for a reminder that repeats at a fixed interval</summary>
    public TimeSpan? Interval { get; set; }

    /// <summary>Set for a reminder that repeats on a cron schedule</summary>
    public string? Cron { get; set; }

    /// <summary>
    /// GH-6948. The reminder's policy, such as "skips missed occurrences, at most 3 times", or null for none
    /// </summary>
    public string? Policy { get; set; }
}

/// <summary>
/// GH-6299. One well-known actor declared with <c>ActorOptions.Declare()</c>: started once, by the message that
/// starts it
/// </summary>
public class DeclaredActorDescriptor
{
    /// <summary>The message that starts the actor</summary>
    public TypeDescriptor MessageType { get; set; } = null!;

    /// <summary>The identity of the actor it starts, <c>actor://{alias}/{id}</c>, or null when the message carries no id</summary>
    public string? Identity { get; set; }
}
