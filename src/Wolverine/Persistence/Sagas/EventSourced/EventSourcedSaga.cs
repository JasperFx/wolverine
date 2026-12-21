using JasperFx.Events;
using Wolverine.Persistence.Sagas;
using Wolverine.Util;

// ReSharper disable once CheckNamespace
namespace Wolverine;

/// <summary>
/// GH-5415. A saga whose state is an event stream in Marten, Polecat or Fisher instead of a stored document. Its
/// handlers return events (and messages) as an aggregate handler does, and its state is rebuilt from the stream with the
/// stores' own aggregation conventions: <c>Apply</c> / <c>Create</c> / <c>ShouldDelete</c> methods, or one public
/// <c>Evolve(IEvent)</c> / <c>Evolve(object)</c> method.
/// </summary>
/// <remarks>
/// <para>
/// <c>Start</c> returns events and messages, never the saga: the starting state comes only from the events. Wolverine
/// registers every event-sourced saga type as an Inline snapshot of its own stream, in the event store the saga type
/// belongs to.
/// </para>
/// <para>
/// A saga completes when <see cref="SagaCompleted" /> is in its stream: return one among a handler's events, or call
/// <see cref="Saga.MarkCompleted" /> and Wolverine appends it after the handler. Nothing is deleted on completion.
/// <see cref="CompensatingSaga.Status" /> and <see cref="CompensatingSaga.CompensationLog" /> are rebuilt from events
/// Wolverine appends when it compensates a failed step (<see cref="SagaCompensating" />, <see cref="SagaCompensated" />,
/// <see cref="SagaCompensationFailed" />). The <c>Apply</c> methods below handle Wolverine's own events; a saga never
/// handles them itself.
/// </para>
/// <para>
/// GH-6731. An event-sourced saga can be a parent or a child saga (<see cref="Saga.StartChild{TChild}" />). Its links
/// are Wolverine's own events in its stream too (<see cref="SagaChildStarted" />, <see cref="SagaChildFinished" />,
/// <see cref="SagaParentLinked" />), applied to <see cref="Saga.SagaLinks" />.
/// </para>
/// </remarks>
public abstract class EventSourcedSaga : CompensatingSaga
{
    /// <summary>Wolverine's own event: the saga completed when this event was recorded.</summary>
    public void Apply(IEvent<SagaCompleted> e)
    {
        CompletedAt ??= e.Timestamp;
    }

    /// <summary>
    /// A stream archived by hand (JasperFx.Events' <see cref="Archived" />) counts as completed at that point too.
    /// </summary>
    public void Apply(IEvent<Archived> e)
    {
        CompletedAt ??= e.Timestamp;
    }

    /// <summary>Wolverine's own event: a compensation began.</summary>
    public void Apply(IEvent<SagaCompensating> e) => ApplyCompensationEvent(UndoStack, e.Data, e.Timestamp, this);

    /// <summary>Wolverine's own event: a compensation succeeded.</summary>
    public void Apply(IEvent<SagaCompensated> e) => ApplyCompensationEvent(UndoStack, e.Data, e.Timestamp, this);

    /// <summary>
    /// GH-5674. Wolverine's own event: the saga scheduled a timeout that replaces the earlier ones with the same key.
    /// </summary>
    public void Apply(SagaTimeoutScheduled e)
    {
        LatestTimeoutIds ??= new Dictionary<string, Guid>();
        LatestTimeoutIds[e.Key] = e.TimeoutId;
    }

    /// <summary>Wolverine's own event: a compensation failed after its retries.</summary>
    public void Apply(IEvent<SagaCompensationFailed> e) => ApplyCompensationEvent(UndoStack, e.Data, e.Timestamp, this);

    /// <summary>GH-5673. Wolverine's own event: an undo message was pushed onto the undo stack.</summary>
    public void Apply(IEvent<SagaUndoPushed> e) => ApplyCompensationEvent(UndoStack, e.Data, e.Timestamp, this);

    /// <summary>GH-5673. Wolverine's own event: the step behind a pending undo entry was confirmed.</summary>
    public void Apply(IEvent<SagaUndoConfirmed> e) => ApplyCompensationEvent(UndoStack, e.Data, e.Timestamp, this);

    /// <summary>GH-5673. Wolverine's own event: an undo message was sent.</summary>
    public void Apply(IEvent<SagaUndoSent> e) => ApplyCompensationEvent(UndoStack, e.Data, e.Timestamp, this);

    /// <summary>GH-5673. Wolverine's own event: an undo message of a sequential unwind was confirmed.</summary>
    public void Apply(IEvent<SagaUndoCompleted> e) => ApplyCompensationEvent(UndoStack, e.Data, e.Timestamp, this);

    /// <summary>GH-5673. Wolverine's own event: an undo message of a sequential unwind failed for good.</summary>
    public void Apply(IEvent<SagaUndoFailed> e) => ApplyCompensationEvent(UndoStack, e.Data, e.Timestamp, this);

    /// <summary>GH-6731. Wolverine's own event: the saga started a child saga, and waits for it.</summary>
    public void Apply(SagaChildStarted e) => SagaLinkEvents.Apply(this, e);

    /// <summary>GH-6731. Wolverine's own event: a child saga reported back, or the saga cancelled it.</summary>
    public void Apply(SagaChildFinished e) => SagaLinkEvents.Apply(this, e);

    /// <summary>GH-6731. Wolverine's own event: the saga was started as the child of another saga.</summary>
    public void Apply(SagaParentLinked e) => SagaLinkEvents.Apply(this, e);

    /// <summary>
    /// GH-6842. Apply <paramref name="e" /> to this saga if it is one of Wolverine's own events (<see cref="SagaCompleted" />,
    /// JasperFx.Events' <see cref="Archived" />, the compensation, undo stack, timeout and child saga events), and say
    /// whether it was.
    /// </summary>
    /// <remarks>
    /// You only need this when a projection that overrides <c>Evolve</c> folds the saga, which is how an F# application
    /// writes one: without the C# source generator, the inherited <c>Apply</c> methods above are not dispatched for you,
    /// so the override hands every event to this method first. A C# saga with <c>Apply</c> methods or its own
    /// <c>Evolve</c> never calls it.
    /// </remarks>
    /// <returns>True if the event was one of Wolverine's own and has been applied</returns>
    public bool ApplyWolverineEvent(IEvent e)
    {
        switch (e)
        {
            case IEvent<SagaCompleted> completed:
                Apply(completed);
                return true;
            case IEvent<Archived> archived:
                Apply(archived);
                return true;
            case IEvent<SagaCompensating> compensating:
                Apply(compensating);
                return true;
            case IEvent<SagaCompensated> compensated:
                Apply(compensated);
                return true;
            case IEvent<SagaCompensationFailed> failed:
                Apply(failed);
                return true;
            case IEvent<SagaUndoPushed> pushed:
                Apply(pushed);
                return true;
            case IEvent<SagaUndoConfirmed> confirmed:
                Apply(confirmed);
                return true;
            case IEvent<SagaUndoSent> sent:
                Apply(sent);
                return true;
            case IEvent<SagaUndoCompleted> undone:
                Apply(undone);
                return true;
            case IEvent<SagaUndoFailed> undoFailed:
                Apply(undoFailed);
                return true;
        }

        switch (e.Data)
        {
            case SagaTimeoutScheduled scheduled:
                Apply(scheduled);
                return true;
            case SagaChildStarted childStarted:
                Apply(childStarted);
                return true;
            case SagaChildFinished childFinished:
                Apply(childFinished);
                return true;
            case SagaParentLinked parentLinked:
                Apply(parentLinked);
                return true;
            default:
                return false;
        }
    }
}

/// <summary>
/// GH-5415. Wolverine's own event: an <see cref="EventSourcedSaga" /> completed at this point in its stream. Return one
/// among a handler's events to complete the saga, or call <c>MarkCompleted()</c> and Wolverine appends it after the
/// handler. Registered with the event store as <c>wolverine_saga_completed</c>.
/// </summary>
public sealed record SagaCompleted
{
    /// <summary>
    /// GH-5839. Why the saga was completed, when an operator completed it from outside its handlers
    /// (<see cref="ISagaStoreDiagnostics.CompleteSagaAsync(string, object, string, CancellationToken)" />). Null when a handler completed it.
    /// </summary>
    public string? Reason { get; init; }
}

/// <summary>
/// GH-5415. Archive an <see cref="EventSourcedSaga" />'s stream as soon as it completes: Wolverine appends JasperFx.Events'
/// <see cref="Archived" /> event together with <see cref="SagaCompleted" />.
/// </summary>
/// <remarks>
/// Only for sagas nothing reads asynchronously. The async daemon skips archived events unless a projection or
/// subscription sets <c>IncludeArchivedEvents</c>, so an async projection, a subscription or event forwarding that had
/// not caught up when the saga completed would never see its events. Without this attribute, a completed saga's stream
/// is archived by the retention sweep (<c>RetainCompletedSagas()</c>), long after the daemon has processed it.
/// </remarks>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ArchiveWhenCompletedAttribute : Attribute
{
    /// <summary>The reason recorded on the <see cref="Archived" /> event</summary>
    public const string Reason = "saga completed";
}

internal static class EventSourcedSagaEventNames
{
    // Q1 of the GH-5415 spec review: Wolverine's own event types carry a wolverine_ prefix, so they cannot collide
    // with an application's own SagaCompleted or SagaCompensated event
    public static readonly (Type EventType, string Alias)[] All =
    [
        (typeof(SagaCompleted), "wolverine_saga_completed"),
        (typeof(SagaCompensating), "wolverine_saga_compensating"),
        (typeof(SagaCompensated), "wolverine_saga_compensated"),
        (typeof(SagaCompensationFailed), "wolverine_saga_compensation_failed"),
        (typeof(SagaTimeoutScheduled), "wolverine_saga_timeout_scheduled"),
        (typeof(SagaUndoPushed), "wolverine_saga_undo_pushed"),
        (typeof(SagaUndoConfirmed), "wolverine_saga_undo_confirmed"),
        (typeof(SagaUndoSent), "wolverine_saga_undo_sent"),
        (typeof(SagaUndoCompleted), "wolverine_saga_undo_completed"),
        (typeof(SagaUndoFailed), "wolverine_saga_undo_failed"),

        // GH-6731: parent and child saga links
        (typeof(SagaChildStarted), "wolverine_saga_child_started"),
        (typeof(SagaChildFinished), "wolverine_saga_child_finished"),
        (typeof(SagaParentLinked), "wolverine_saga_parent_linked")
    ];

    public static string StepName(Type messageType) => messageType.ToMessageTypeName();
}
