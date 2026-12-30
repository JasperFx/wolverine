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
public abstract class Actor : Saga, IActorReminderSource, IActorRequestSource, IActorSaga, IActorCopy
{
    // Deliberately a private field: never serialized with the actor's state
    private readonly ActorReminderRequests _reminders = new();

    // GH-6957. Also a private field, so a copy that comes out of storage has never been activated
    private bool _activated;

    bool IActorCopy.IsActivated() => _activated;

    void IActorCopy.MarkActivated(bool activated) => _activated = activated;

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

    // GH-6940. Also a private field, never serialized with the actor's state
    private readonly ActorOutgoingRequests _requests = new();

    /// <summary>
    ///     GH-6940. Request-then-continue: send <paramref name="request" /> once the current message succeeds, and carry
    ///     on without waiting. The reply, which is any message the receiving handler sends back that this actor type
    ///     handles, is delivered to this actor's own mailbox as a new message, even when it carries no id for this
    ///     actor. If no reply comes within <paramref name="timeout" />, this actor gets a
    ///     <see cref="RequestTimedOut{TRequest}" /> in its mailbox instead. The request and its timeout are written with
    ///     this actor's state, or not at all if the message fails, and nothing about them is held in memory
    /// </summary>
    /// <returns>
    ///     The request's id, which the reply (<see cref="ActorRequests.RequestIdOf" />) and the
    ///     <see cref="RequestTimedOut{TRequest}" /> carry
    /// </returns>
    public Guid Request<TRequest>(TRequest request, TimeSpan timeout) where TRequest : notnull =>
        _requests.Add(request, timeout);

    /// <summary>
    ///     GH-7088. <see cref="Request{TRequest}(TRequest, TimeSpan)" /> for a request that is answered from outside a
    ///     Wolverine handler: by a person following a link, or another system calling a webhook.
    ///     <paramref name="request" /> gets the request's reply token and builds the request with it. Whoever holds the
    ///     token can answer the request once, until <paramref name="timeout" />, through
    ///     <see cref="IActorRegistry.ReplyToRequestAsync" />. The <typeparamref name="TReply" /> is then handled like any
    ///     reply to a request, and its timeout is cancelled. Only a hash of the token is kept with the actor
    /// </summary>
    /// <typeparam name="TRequest">The message to send</typeparam>
    /// <typeparam name="TReply">The one type of reply the token is good for. This actor type has to handle it</typeparam>
    /// <param name="request">
    ///     Builds the request around its reply token. Called once, when the handler has finished and right before this
    ///     actor is saved. In the <see cref="RequestTimedOut{TRequest}" /> the token is taken out of the request's text
    /// </param>
    /// <param name="timeout">How long the token is good for</param>
    /// <returns>The request's id. It is not the token, and the token cannot be worked out from it</returns>
    public Guid Request<TRequest, TReply>(Func<string, TRequest> request, TimeSpan timeout) where TRequest : notnull =>
        _requests.Add<TRequest, TReply>(request, timeout);

    List<ActorReminderRequest>? IActorReminderSource.TakeReminderRequests() => _reminders.Take();

    List<ActorOutgoingRequest>? IActorRequestSource.TakeOutgoingRequests() => _requests.Take();

    // GH-6949. For ActorTesting.RequestedReminders()
    internal IReadOnlyList<ActorReminderRequest> PeekReminderRequests() => _reminders.Peek();

    internal IReadOnlyList<ActorOutgoingRequest> PeekOutgoingRequests() => _requests.Peek();
}

/// <summary>
///     GH-6258. An actor whose state is its own event stream: an <see cref="EventSourcedSaga" /> kept by Marten, Polecat
///     or Fisher, with the same conventions (handlers return events, <c>Apply</c> methods build the state, the inline
///     snapshot is written with the events) and everything an <see cref="Actor" /> gets: one slot, its own mailbox, the
///     registry and reminders. The stream version is the fence: an append from a stale state fails.
/// </summary>
public abstract class EventSourcedActor : EventSourcedSaga, IActorReminderSource, IActorRequestSource, IActorSaga,
    IActorCopy
{
    // Deliberately a private field: never serialized with the snapshot
    private readonly ActorReminderRequests _reminders = new();

    // GH-6957. Never serialized with the snapshot, so a copy that comes out of the store has never been activated
    private bool _activated;

    bool IActorCopy.IsActivated() => _activated;

    void IActorCopy.MarkActivated(bool activated) => _activated = activated;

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

    // GH-6940. Never serialized with the snapshot
    private readonly ActorOutgoingRequests _requests = new();

    /// <inheritdoc cref="Actor.Request{TRequest}(TRequest, TimeSpan)" />
    public Guid Request<TRequest>(TRequest request, TimeSpan timeout) where TRequest : notnull =>
        _requests.Add(request, timeout);

    /// <inheritdoc cref="Actor.Request{TRequest, TReply}(Func{string, TRequest}, TimeSpan)" />
    public Guid Request<TRequest, TReply>(Func<string, TRequest> request, TimeSpan timeout) where TRequest : notnull =>
        _requests.Add<TRequest, TReply>(request, timeout);

    List<ActorReminderRequest>? IActorReminderSource.TakeReminderRequests() => _reminders.Take();

    List<ActorOutgoingRequest>? IActorRequestSource.TakeOutgoingRequests() => _requests.Take();

    // GH-6949. For ActorTesting.RequestedReminders()
    internal IReadOnlyList<ActorReminderRequest> PeekReminderRequests() => _reminders.Peek();

    internal IReadOnlyList<ActorOutgoingRequest> PeekOutgoingRequests() => _requests.Peek();
}
