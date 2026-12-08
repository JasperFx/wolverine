using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime;

namespace Wolverine;

#region sample_statefulsagaof
/// <summary>
///     Base class for implementing handlers for a stateful saga
/// </summary>
public abstract class Saga
{
    private bool _isCompleted;

    /// <summary>
    ///     Is the current stateful saga complete? If so,
    ///     Wolverine will delete this document at the end
    ///     of the current message handling
    /// </summary>
    public bool IsCompleted()
    {
        return _isCompleted || CompletedAt.HasValue;
    }

    /// <summary>
    ///     Called to mark this saga as "complete"
    /// </summary>
    protected void MarkCompleted()
    {
        _isCompleted = true;
    }
    
    /// <summary>
    /// For saga providers that support this, this is a version of the saga to help enforce optimistic concurrency
    /// protections. This value is the current version that is stored by saga storage and will
    /// be incremented upon save.
    /// Typed as <see cref="int"/> to align with <c>JasperFx.IRevisioned.Version</c>
    /// (an <see cref="int"/>), so sagas can implement <c>IRevisioned</c> directly
    /// without a shadow override. (JasperFx 2.0 rc split versioning into
    /// <c>IRevisioned</c> = <see cref="int"/> and <c>ILongVersioned</c> = <see cref="long"/>;
    /// sagas use the <see cref="int"/> revision.)
    /// </summary>
    public int Version { get; set; }

    /// <summary>
    /// When this saga instance was last inserted or updated, in UTC. Wolverine's saga persistence sets this
    /// to <see cref="DateTimeOffset.UtcNow"/> every time it inserts or updates the saga, whatever the storage
    /// provider, so any value user code assigns is overwritten on the next save. A saga row written before
    /// Wolverine 7.0 reads back as <c>default(DateTimeOffset)</c> until its next update, unless its store can
    /// supply its own modification timestamp (Marten maps it from <c>mt_last_modified</c>).
    /// Useful for finding saga instances that have sat untouched for a long time.
    /// </summary>
    public DateTimeOffset LastModified { get; set; }

    /// <summary>
    /// GH-5572. When this saga completed, in UTC, for a saga type whose completed instances are kept for a while
    /// (<c>opts.Policies.RetainCompletedSagas()</c> or <see cref="RetainWhenCompletedAttribute"/>). Null for a saga
    /// that has not completed, and always null for a saga type that is not retained, because a completed saga of
    /// that type is deleted. Wolverine's saga persistence sets it. A retained saga with a value here is never handed
    /// to a <c>Handle</c> method again.
    /// </summary>
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>
    /// GH-5674. The id of the latest timeout this saga scheduled under each key, for timeouts that replace earlier ones
    /// (<see cref="ReplacesEarlierTimeoutsAttribute" /> or <see cref="TimeoutMessage.TimeoutKey" />). Wolverine sets it;
    /// an earlier timeout whose id is not the latest is discarded when it fires. Null for a saga that never scheduled
    /// one. Not mapped by EF Core unless the saga's entity mapping maps it.
    /// </summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public Dictionary<string, Guid>? LatestTimeoutIds { get; set; }

    // ---- SPIKE GH-5669: parent and child saga links ----

    /// <summary>
    /// SPIKE GH-5669. The parent saga that started this one with <see cref="StartChild{TChild}" />, if any. Written by
    /// Wolverine, kept with the saga's state
    /// </summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public SagaParentLink? ParentSaga { get; set; }

    /// <summary>
    /// SPIKE GH-5669. The child sagas this saga started and has not heard back from yet. Written by Wolverine, kept with
    /// the saga's state
    /// </summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public List<ChildSagaLink>? RunningChildren { get; set; }

    /// <summary>SPIKE GH-5669. Is any child this saga started still running?</summary>
    protected bool HasRunningChildren() => RunningChildren is { Count: > 0 };

    /// <summary>
    /// SPIKE GH-5669. Start a child saga of type <typeparamref name="TChild" /> with <paramref name="message" />, its
    /// starting message, which must carry the child's id. Return the result as a cascading message. When the child
    /// completes, Wolverine sends this saga <see cref="ChildSagaCompleted{TChild}" /> or
    /// <see cref="ChildSagaFailed{TChild}" />
    /// </summary>
    protected object StartChild<TChild>(object message) where TChild : Saga
    {
        var childId = Persistence.Sagas.Children.ChildSagas.ChildIdFor(typeof(TChild), message);
        (RunningChildren ??= []).Add(new ChildSagaLink(childId, typeof(TChild).FullName!));

        var parent = new SagaParentLink(Persistence.Sagas.Children.ChildSagas.IdOf(this), GetType().FullName!);
        return new Persistence.Sagas.Children.ChildSagaStart(message, childId, parent);
    }

    /// <summary>
    /// SPIKE GH-5669. Cancel every child this saga started that is still running. Return the result as cascading
    /// messages. The children are no longer waited for
    /// </summary>
    protected OutgoingMessages CancelChildren(string? reason = null)
    {
        var messages = new OutgoingMessages();
        foreach (var child in RunningChildren ?? [])
        {
            messages.Add(Persistence.Sagas.Children.ChildSagas.CancelMessageFor(child, reason), new DeliveryOptions { SagaId = child.Id });
        }

        RunningChildren?.Clear();
        return messages;
    }

    private bool _failed;
    private string? _failure;

    /// <summary>
    /// SPIKE GH-5669. Complete this saga as a failure. A child saga then reports
    /// <see cref="ChildSagaFailed{TChild}" /> to its parent instead of <see cref="ChildSagaCompleted{TChild}" />
    /// </summary>
    protected void MarkFailed(string? reason = null)
    {
        _failed = true;
        _failure = reason;
        MarkCompleted();
    }

    internal bool HasFailed(out string? reason)
    {
        reason = _failure;
        return _failed;
    }

    /// <summary>Not called by application code: what a child saga does with a cancellation it declares no Handle for</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public void CancelledByParent() => MarkCompleted();
}

#endregion

/// <summary>
/// Optimistic concurrency exception from Wolverine saga operations. Inherits
/// <see cref="JasperFx.ConcurrencyException"/> (GH-3444) so that a single
/// <c>OnException&lt;ConcurrencyException&gt;()</c> policy catches saga concurrency failures across every
/// storage provider — Marten already surfaces JasperFx's type, and the EF Core / lightweight / CosmosDb
/// saga paths throw this one.
/// </summary>
public class SagaConcurrencyException : JasperFx.ConcurrencyException
{
    public SagaConcurrencyException(string message) : base(message)
    {
        HelpLink = WolverineErrorReference.For("saga-concurrency-exception");
    }

    /// <summary>
    /// Keeps the underlying store's own concurrency failure (say, a CosmosDB 412 Precondition Failed)
    /// attached, so error handling policies and logs can still see what the database actually said
    /// </summary>
    public SagaConcurrencyException(string message, Exception innerException) : base(message, innerException)
    {
        HelpLink = WolverineErrorReference.For("saga-concurrency-exception");
    }
}

public interface SequencedMessage
{
    int? Order { get; }
}

// Use code gen to "know" how to get the sequence?
public abstract class ResequencerSaga<T> : Saga where T : SequencedMessage
{
    public List<T> Pending { get; set; } = new();
    public int LastSequence { get; set; }

    // We'll enhance the code gen to use this around the Saga handling. So this would wrap
    // around the call to the actual Handle method as a guard clause, but the saga still gets persisted
    public async ValueTask<bool> ShouldProceed(T message, IMessageBus bus)
    {
        // TODO -- probably want a Timeout around this?
        
        // If there is no order, do you just let it go? Or zero?
        if (!message.Order.HasValue || message.Order == 0)
        {
            return true;
        }

        // GH-4175. LastSequence only ever advances when a message is HANDLED (see the drain below), and
        // only ever by exactly one, so every order up to it has already been handled in sequence. Since
        // GH-4172 the drain also hands back LastSequence + 1 WITHOUT advancing the counter, so a
        // legitimate replay satisfies the `== LastSequence + 1` path below and never arrives here.
        //
        // What does arrive here is a redelivery of an order that was already handled -- an at-least-once
        // transport, a manual republish, or something genuinely out of sequence. The saga cannot tell
        // those apart, and it used to wave all of them through in silence: no exception, no log, nothing,
        // while LastSequence and Pending both still looked perfectly healthy. Handing it to the handler
        // remains the default so this is not a behavioral break, but it is now observable and overridable.
        if (message.Order.Value <= LastSequence)
        {
            return shouldHandleAlreadySequenced(message, bus);
        }

        if (message.Order.Value != LastSequence + 1)
        {
            Pending.Add(message);
            return false;
        }
        
        // It can go ahead
        LastSequence = message.Order.Value;

        // Hand the next contiguous pending message back to the queue -- deliberately ONE, and
        // deliberately WITHOUT advancing LastSequence. The counter has to mean "what has been handled",
        // not "what has been published": the republish is a cascading message that does not leave this
        // context until the current envelope completes, so anything already sitting in the queue is
        // processed BEFORE it. Advancing the counter here let that backlog walk straight through this
        // guard while the replayed message was still in flight. The replayed message's own ShouldProceed
        // advances the counter and hands back the one after it, so the chain continues itself.
        var next = Pending.FirstOrDefault(x => x.Order.HasValue && x.Order.Value == LastSequence + 1);
        if (next != null)
        {
            Pending.Remove(next);
            await bus.PublishAsync(next);
        }

        return true;
    }

    /// <summary>
    ///     Called when a message arrives whose <c>Order</c> this saga has already passed, i.e.
    ///     <c>Order &lt;= LastSequence</c>. That means the order was already handled, so this is a
    ///     redelivery -- from an at-least-once transport, a manual republish, or a genuine ordering
    ///     violation somewhere upstream. The saga has no way to distinguish those from each other.
    /// </summary>
    /// <returns>
    ///     <c>true</c> (the default) to hand the message to the handler anyway, preserving the behavior
    ///     this type has always had. Override and return <c>false</c> to discard it instead, which is
    ///     usually what you want if the handler is not idempotent.
    /// </returns>
    /// <remarks>
    ///     The default implementation logs a warning. Override it to raise a metric, throw, or stay quiet
    ///     if a duplicate is expected and uninteresting in your system (GH-4175).
    /// </remarks>
    protected virtual bool shouldHandleAlreadySequenced(T message, IMessageBus bus)
    {
        if (bus is MessageBus messageBus)
        {
            messageBus.Runtime.Logger.LogWarning(
                "Saga {SagaType} received message {MessageType} with sequence {Order}, which it has already passed (LastSequence {LastSequence}). This is a redelivery or an out-of-sequence arrival; the message is being handled anyway. Override {Method} to change that.",
                GetType().FullNameInCode(), typeof(T).FullNameInCode(), message.Order, LastSequence,
                nameof(shouldHandleAlreadySequenced));
        }

        return true;
    }
}