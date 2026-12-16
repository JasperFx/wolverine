using JasperFx.Descriptors;

namespace Wolverine.Configuration.Capabilities;

/// <summary>
/// Capability shape for a Wolverine <see cref="Saga"/>. Surfaced through
/// <see cref="ServiceCapabilities.Sagas"/> so external monitoring tools
/// (CritterWatch in particular) can render the saga as a workflow without
/// having to introspect runtime types. One descriptor per concrete saga
/// state class, regardless of how many handler chains feed it.
/// </summary>
/// <remarks>
/// Populated from <see cref="Persistence.Sagas.SagaChain"/> instances on
/// <see cref="WolverineOptions.HandlerGraph"/>. The role classification
/// mirrors the same method-name lookup that <c>SagaChain.DetermineFrames</c>
/// uses internally for code generation, so the static descriptor and the
/// generated runtime behaviour stay in lock-step.
/// </remarks>
public class SagaDescriptor
{
    public SagaDescriptor()
    {
    }

    public SagaDescriptor(TypeDescriptor stateType)
    {
        StateType = stateType;
    }

    /// <summary>The concrete <c>: Saga</c> class.</summary>
    public TypeDescriptor StateType { get; set; } = null!;

    /// <summary>
    /// CLR type of the saga identity (Guid / int / long / string / a
    /// strong-typed identifier), reported as a fully-qualified type name
    /// so the descriptor stays JSON-serialisable. Inferred from the
    /// first message in <see cref="Messages"/> that exposes a saga-id
    /// member; when none does, from the saga's own identity, as its
    /// persistence provider or Wolverine's saga identity conventions
    /// determine it (GH-6425). Null only when neither can determine it.
    /// </summary>
    public string? SagaIdType { get; set; }

    /// <summary>
    /// Every message that touches this saga, with the role each message
    /// plays. Use to render the saga sequence diagram in CritterWatch.
    /// </summary>
    public List<SagaMessageRole> Messages { get; set; } = new();

    /// <summary>
    /// Tag identifying which persistence provider owns this saga at
    /// runtime (e.g. <c>"Marten"</c>, <c>"EntityFrameworkCore"</c>,
    /// <c>"RavenDb"</c>, <c>"InMemory"</c>). Resolved by walking the
    /// registered <see cref="Wolverine.Persistence.IPersistenceFrameProvider"/>
    /// chain — same precedence the saga handler pipeline uses at
    /// code-gen time, so monitoring tools can group sagas by backing
    /// store. Null when the merged-from-storage path (per-storage
    /// <c>ISagaStoreDiagnostics</c>) leaves it unset; callers should
    /// treat null as "unknown" rather than failing.
    /// </summary>
    public string? StorageProvider { get; set; }

    /// <summary>
    /// GH-5415. Whether this saga's storage keeps its history, so a monitoring tool can read its events and its state
    /// at any step through <see cref="Persistence.Sagas.ISagaHistoryDiagnostics" />. True for an event-sourced saga on
    /// Marten, Polecat or Fisher, and (GH-5665) for a saga kept as a document or a row that records its message history;
    /// see <see cref="HistoryKind" /> for which.
    /// </summary>
    public bool SupportsHistory { get; set; }

    /// <summary>
    /// GH-5665. What this saga's history is, when it keeps one: the events of an event-sourced saga's stream, which
    /// can also be read as the saga's state at any step, or the message log of a document saga that records one
    /// (<see cref="RecordSagaHistoryAttribute" />), which holds no state. <see cref="SagaHistoryKind.None" /> when
    /// <see cref="SupportsHistory" /> is false.
    /// </summary>
    public SagaHistoryKind HistoryKind { get; set; }

    /// <summary>
    /// GH-5670. Whether this is an <see cref="EventSourcedSaga" />, whose methods append events to the
    /// saga's own stream (<see cref="SagaMethodDescriptor.Events" />) besides sending messages.
    /// </summary>
    public bool IsEventSourced { get; set; }

    /// <summary>
    /// GH-5670. The saga's <c>Compensate</c> methods: which failed message and exception each one compensates, and the
    /// undo messages (and, for an event-sourced saga, the events) it returns. GH-5672: and the concrete message types it
    /// covers (<see cref="SagaCompensationDescriptor.Covers" />).
    /// </summary>
    public List<SagaCompensationDescriptor> Compensations { get; set; } = new();

    /// <summary>
    /// GH-6299. How this saga type is configured as an actor: its alias, its slots, its reminders and its long-running
    /// steps. Null for a saga that is not an <c>Actor</c> or an <c>EventSourcedActor</c>, and for any
    /// saga read before the host started.
    /// </summary>
    public ActorDescriptor? Actor { get; set; }

    /// <summary>
    /// GH-5669. The child saga types this saga starts with <c>StartChild&lt;TChild&gt;()</c> and hears back from: one
    /// per <c>ChildSagaCompleted&lt;TChild&gt;</c> / <c>ChildSagaFailed&lt;TChild&gt;</c> pair it handles. Empty for a
    /// saga that is not a parent.
    /// </summary>
    public List<TypeDescriptor> ChildSagaTypes { get; set; } = new();

    /// <summary>
    /// GH-5669. The parent saga types that start this saga as a child, and that it reports back to when it completes.
    /// Empty for a saga that is not a child. Each instance's own parent and running children are in its state, under
    /// <c>SagaLinks</c>.
    /// </summary>
    public List<TypeDescriptor> ParentSagaTypes { get; set; } = new();
}

/// <summary>GH-5665. What a saga's history is made of, as <see cref="SagaDescriptor.HistoryKind" /> reports it</summary>
public enum SagaHistoryKind
{
    /// <summary>The saga keeps no history</summary>
    None,

    /// <summary>
    /// An event-sourced saga's stream: each entry is an event, and the saga's state at any version or point in time can
    /// be read with <c>ISagaHistoryDiagnostics.ReadSagaAtAsync</c>
    /// </summary>
    EventStream,

    /// <summary>
    /// A document saga's message log (<see cref="RecordSagaHistoryAttribute" />): each entry is a handled message, its
    /// outcome and the messages it sent, with no saga state, so <c>ReadSagaAtAsync</c> is refused
    /// </summary>
    MessageLog
}

/// <summary>
/// GH-5670. One saga method that handles a message, and what it returns as far as its signature says. A message the
/// method sends through <c>IMessageBus</c> instead of returning it cannot be seen here, and a return type such as
/// <c>OutgoingMessages</c> or <c>IEnumerable&lt;object&gt;</c> only says that more is decided at run time
/// (<see cref="ReturnsMoreAtRunTime" />).
/// </summary>
/// <param name="Name">The method's name: <c>Start</c>, <c>StartOrHandle</c>, <c>Handle</c>, <c>NotFound</c>, ...</param>
/// <param name="Role">
/// What the method does with the saga. <see cref="SagaRole.NotFound" /> runs when no saga matches the message, or the
/// saga has already completed.
/// </param>
/// <param name="Messages">
/// Messages it sends right away. GH-6409: and the ones it declares with <c>[Sends]</c>, which it sends through
/// <c>IMessageBus</c>.
/// </param>
/// <param name="Scheduled">
/// Messages it schedules for later: a <see cref="TimeoutMessage" /> or a <c>ScheduledMessage&lt;T&gt;</c>. GH-6409: and
/// the ones it declares with <c>[Schedules]</c>, including an actor's reminders (<see cref="SagaMethodDescriptor.Reminders" />).
/// </param>
/// <param name="Events">For an event-sourced saga, the events it appends to the saga's stream.</param>
public record SagaMethodDescriptor(
    string Name,
    SagaRole Role,
    TypeDescriptor[] Messages,
    TypeDescriptor[] Scheduled,
    TypeDescriptor[] Events)
{
    /// <summary>
    /// The method returns something whose contents are only known at run time, such as <c>OutgoingMessages</c>,
    /// <c>IEnumerable&lt;object&gt;</c> or <c>object</c>: messages, or for an event-sourced saga events, that the
    /// signature doesn't name.
    /// </summary>
    public bool ReturnsMoreAtRunTime { get; init; }

    /// <summary>
    /// GH-6409. The actor reminders the method declares it schedules with <c>[Schedules(..., Reminder = "...")]</c>: the
    /// reminder's name and its message. Each message is in <see cref="Scheduled" /> too. Empty for a method that declares
    /// none, and for a descriptor from a service older than 7.0
    /// </summary>
    public SagaMethodReminderDescriptor[] Reminders { get; init; } = [];
}

/// <summary>
/// GH-6409. One actor reminder a saga method declares it schedules with <c>[Schedules(..., Reminder = "...")]</c>
/// </summary>
/// <param name="Name">The reminder's name, as the method passes it to <c>ScheduleReminder()</c>.</param>
/// <param name="MessageType">The message the reminder delivers to the actor.</param>
public record SagaMethodReminderDescriptor(string Name, TypeDescriptor MessageType);

/// <summary>
/// GH-5670. One <c>Compensate</c> method of a saga: it runs when <paramref name="FailedMessageType" /> fails with
/// <paramref name="ExceptionType" /> (or a subclass) after its retries.
/// </summary>
/// <param name="FailedMessageType">The message whose failure it compensates.</param>
/// <param name="ExceptionType">The exception it matches; <see cref="Exception" /> when it takes any failure.</param>
/// <param name="Method">What the method returns: the undo messages, and for an event-sourced saga, events.</param>
public record SagaCompensationDescriptor(
    TypeDescriptor FailedMessageType,
    TypeDescriptor ExceptionType,
    SagaMethodDescriptor Method)
{
    /// <summary>
    /// GH-5672. The concrete message types this method compensates. For a method whose failed message is an interface
    /// or a base type, every concrete message type assignable to it that the application knows, plus those named with
    /// <c>[Compensates]</c>; for any other, the failed message type itself.
    /// </summary>
    public TypeDescriptor[] Covers { get; init; } = [];
}

/// <summary>
/// One incoming message's role inside a saga, plus the messages that
/// handler cascades when it runs.
/// </summary>
/// <param name="MessageType">The message that triggers this handler.</param>
/// <param name="Role">What the handler does with the saga (Start / Orchestrate / etc).</param>
/// <param name="SagaIdMember">
/// Name of the property/field on <paramref name="MessageType"/> that
/// carries the saga identity. Null when Wolverine couldn't infer one —
/// in that case the runtime falls back to pulling the id from the
/// envelope. Per-message because Wolverine's id-resolution rules
/// (<c>[SagaIdentity]</c>, <c>{SagaName}Id</c>, <c>Id</c>, …) frequently
/// produce different property names across the messages that touch the
/// same saga.
/// </param>
/// <param name="PublishedTypes">
/// Cascading message types this handler emits, derived from
/// <c>HandlerChain.PublishedTypes()</c>. Empty when the handler
/// returns no messages.
/// </param>
public record SagaMessageRole(
    TypeDescriptor MessageType,
    SagaRole Role,
    string? SagaIdMember,
    TypeDescriptor[] PublishedTypes)
{
    /// <summary>GH-5670. The message is a <see cref="TimeoutMessage" />, which the saga schedules for itself.</summary>
    public bool IsTimeout { get; init; }

    /// <summary>
    /// GH-5670. Every saga method that handles this message, in the order Wolverine runs them, with what each returns.
    /// A <c>NotFound</c> method beside a <c>Handle</c> is how the saga handles a message that arrives after it completed.
    /// </summary>
    public SagaMethodDescriptor[] Methods { get; init; } = [];

    /// <summary>
    /// GH-5674. When the saga is gone and it has no <c>NotFound</c> for this message, the message is logged and dropped
    /// (<c>[DiscardIfSagaMissing]</c>, <c>[SagaMissing(Discard)]</c> or <c>opts.Policies.WhenSagaIsMissing()</c>)
    /// rather than failing with <c>UnknownSagaException</c>.
    /// </summary>
    public bool DiscardedIfSagaMissing { get; init; }

    /// <summary>
    /// GH-5674. The message is a timeout that replaces the earlier ones the saga scheduled under the same key
    /// (<c>[ReplacesEarlierTimeouts]</c> or <c>TimeoutMessage.TimeoutKey</c>): a superseded one is dropped.
    /// </summary>
    public bool ReplacesEarlierTimeouts { get; init; }
}

/// <summary>
/// What a particular handler does to / for the saga.
///   <list type="bullet">
///     <item><description><b>Start</b> — <c>Start(...)</c> / <c>Starts(...)</c>. Creates a brand-new saga instance.</description></item>
///     <item><description><b>StartOrHandle</b> — <c>StartOrHandle(...)</c> / <c>StartsOrHandles(...)</c>. Creates a saga if none exists for the id, otherwise advances the existing one.</description></item>
///     <item><description><b>Orchestrate</b> — <c>Orchestrate(...)</c> / <c>Handle(...)</c> / <c>Consume(...)</c>. Advances an existing saga; errors if no saga matches the id.</description></item>
///     <item><description><b>NotFound</b> — <c>NotFound(...)</c>. Compensating handler invoked when no saga matches the inbound message's id.</description></item>
///   </list>
/// </summary>
public enum SagaRole
{
    Start,
    StartOrHandle,
    Orchestrate,
    NotFound
}
