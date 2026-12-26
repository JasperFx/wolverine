using JasperFx.Core;
using JasperFx.Core.Reflection;
using Wolverine.Actors;

namespace Wolverine;

/// <summary>
///     GH-6255. A stateful saga that Wolverine keeps in memory on exactly one node of the cluster. An actor uses the
///     same handler methods and conventions as any <see cref="Saga" /> (<c>Start</c>, <c>Handle</c>,
///     <c>NotFound</c>, <c>MarkCompleted()</c>), but its messages are routed to the one slot of the actor topology
///     that owns it, processed strictly in order from the actor's own mailbox, and handled against the copy kept in
///     memory instead of a copy loaded from storage for every message. Its state is still saved on every message, and
///     the saga's optimistic concurrency check is the fence against a stale copy.
/// </summary>
/// <remarks>
///     Actors are opt-in: an application with actor types must call <c>opts.UseActors(...)</c>. Name the actor with
///     <see cref="Actors.ActorAttribute" /> so renaming the class does not orphan the actors already stored.
/// </remarks>
public abstract class Actor : Saga, IActorReminderSource, IActorSaga
{
    // Deliberately a private field: never serialized with the actor's state
    private readonly ActorReminderRequests _reminders = new();

    /// <summary>
    ///     GH-6257. Remind this actor once, at <paramref name="dueAt" />, by delivering <paramref name="message" /> to
    ///     its own mailbox. Replaces any reminder already scheduled under <paramref name="name" />. Durable: written with
    ///     this actor's state when the current message succeeds
    /// </summary>
    public void ScheduleReminder(string name, object message, DateTimeOffset dueAt) =>
        _reminders.Schedule(name, message, dueAt);

    /// <summary>
    ///     GH-6257. Remind this actor every <paramref name="interval" />, first at <paramref name="firstDue" /> or one
    ///     interval from now. Replaces any reminder already scheduled under <paramref name="name" />
    /// </summary>
    public void ScheduleReminder(string name, object message, TimeSpan interval, DateTimeOffset? firstDue = null) =>
        _reminders.Schedule(name, message, interval, firstDue);

    /// <summary>
    ///     GH-6257. Remind this actor on a cron schedule. Replaces any reminder already scheduled under
    ///     <paramref name="name" />
    /// </summary>
    public void ScheduleReminder(string name, object message, string cronExpression) =>
        _reminders.Schedule(name, message, cronExpression);

    /// <summary>
    ///     GH-6948. <see cref="ScheduleReminder(string, object, DateTimeOffset)" />, with a policy: how late the reminder may
    ///     still be delivered (<see cref="ActorReminderPolicy.DeliverWithin" />)
    /// </summary>
    public void ScheduleReminder(string name, object message, DateTimeOffset dueAt, ActorReminderPolicy policy) =>
        _reminders.Schedule(name, message, dueAt, policy);

    /// <summary>
    ///     GH-6948. <see cref="ScheduleReminder(string, object, TimeSpan, DateTimeOffset?)" />, with a policy: what to do
    ///     about missed occurrences, when the reminder ends, its jitter and how late an occurrence may still be delivered.
    ///     Pass null for <paramref name="firstDue" /> to first remind one interval from now
    /// </summary>
    public void ScheduleReminder(string name, object message, TimeSpan interval, DateTimeOffset? firstDue,
        ActorReminderPolicy policy) =>
        _reminders.Schedule(name, message, interval, firstDue, policy);

    /// <summary>
    ///     GH-6948. <see cref="ScheduleReminder(string, object, string)" />, with a policy
    /// </summary>
    public void ScheduleReminder(string name, object message, string cronExpression, ActorReminderPolicy policy) =>
        _reminders.Schedule(name, message, cronExpression, policy);

    /// <summary>
    ///     GH-6257. Cancel this actor's reminder of that name, if there is one
    /// </summary>
    public void CancelReminder(string name) => _reminders.Cancel(name);

    List<ActorReminderRequest>? IActorReminderSource.TakeReminderRequests() => _reminders.Take();

    // GH-6949. For ActorTesting.RequestedReminders()
    internal IReadOnlyList<ActorReminderRequest> PeekReminderRequests() => _reminders.Peek();
}

/// <summary>
///     GH-6258. An actor whose state is its own event stream: an <see cref="EventSourcedSaga" /> kept by Marten, Polecat
///     or Fisher, with the same conventions (handlers return events, <c>Apply</c> methods build the state, the inline
///     snapshot is written with the events) and everything an <see cref="Actor" /> gets: one slot, its own mailbox, the
///     registry and reminders. The stream version is the fence: an append from a stale state fails.
/// </summary>
public abstract class EventSourcedActor : EventSourcedSaga, IActorReminderSource, IActorSaga
{
    // Deliberately a private field: never serialized with the snapshot
    private readonly ActorReminderRequests _reminders = new();

    /// <inheritdoc cref="Actor.ScheduleReminder(string, object, DateTimeOffset)" />
    public void ScheduleReminder(string name, object message, DateTimeOffset dueAt) =>
        _reminders.Schedule(name, message, dueAt);

    /// <inheritdoc cref="Actor.ScheduleReminder(string, object, TimeSpan, DateTimeOffset?)" />
    public void ScheduleReminder(string name, object message, TimeSpan interval, DateTimeOffset? firstDue = null) =>
        _reminders.Schedule(name, message, interval, firstDue);

    /// <inheritdoc cref="Actor.ScheduleReminder(string, object, string)" />
    public void ScheduleReminder(string name, object message, string cronExpression) =>
        _reminders.Schedule(name, message, cronExpression);

    /// <inheritdoc cref="Actor.ScheduleReminder(string, object, DateTimeOffset, ActorReminderPolicy)" />
    public void ScheduleReminder(string name, object message, DateTimeOffset dueAt, ActorReminderPolicy policy) =>
        _reminders.Schedule(name, message, dueAt, policy);

    /// <inheritdoc cref="Actor.ScheduleReminder(string, object, TimeSpan, DateTimeOffset?, ActorReminderPolicy)" />
    public void ScheduleReminder(string name, object message, TimeSpan interval, DateTimeOffset? firstDue,
        ActorReminderPolicy policy) =>
        _reminders.Schedule(name, message, interval, firstDue, policy);

    /// <inheritdoc cref="Actor.ScheduleReminder(string, object, string, ActorReminderPolicy)" />
    public void ScheduleReminder(string name, object message, string cronExpression, ActorReminderPolicy policy) =>
        _reminders.Schedule(name, message, cronExpression, policy);

    /// <inheritdoc cref="Actor.CancelReminder(string)" />
    public void CancelReminder(string name) => _reminders.Cancel(name);

    List<ActorReminderRequest>? IActorReminderSource.TakeReminderRequests() => _reminders.Take();

    // GH-6949. For ActorTesting.RequestedReminders()
    internal IReadOnlyList<ActorReminderRequest> PeekReminderRequests() => _reminders.Peek();
}
