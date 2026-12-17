// ReSharper disable once CheckNamespace
namespace Wolverine;

// GH-6731: the links of an event-sourced parent or child saga are Wolverine's own events in the saga's stream, applied
// to Saga.SagaLinks by EventSourcedSaga, so a rebuilt or point-in-time read of the saga shows them as they were

/// <summary>
/// GH-6731. Wolverine's own event: an <see cref="EventSourcedSaga" /> started a child saga with
/// <see cref="Saga.StartChild{TChild}" /> and waits for it. Registered with the event store as
/// <c>wolverine_saga_child_started</c>.
/// </summary>
/// <param name="ChildId">The child saga's id, as text</param>
/// <param name="SagaType">The full name of the child saga's type</param>
public sealed record SagaChildStarted(string ChildId, string SagaType);

/// <summary>
/// GH-6731. Wolverine's own event: an <see cref="EventSourcedSaga" /> no longer waits for one of its child sagas, which
/// reported back or was cancelled. Registered with the event store as <c>wolverine_saga_child_finished</c>.
/// </summary>
/// <param name="ChildId">The child saga's id, as text</param>
/// <param name="Outcome">How the child finished, as far as the parent knows</param>
public sealed record SagaChildFinished(string ChildId, ChildSagaOutcome Outcome)
{
    /// <summary>Why the child failed, or why the parent cancelled it, when it said</summary>
    public string? Reason { get; init; }
}

/// <summary>GH-6731. How a child saga finished, as its parent recorded it in <see cref="SagaChildFinished" /></summary>
public enum ChildSagaOutcome
{
    /// <summary>The child reported <see cref="ChildSagaCompleted{TChild}" /></summary>
    Completed,

    /// <summary>The child reported <see cref="ChildSagaFailed{TChild}" /></summary>
    Failed,

    /// <summary>The parent cancelled the child, which does not report back</summary>
    Cancelled
}

/// <summary>
/// GH-6731. Wolverine's own event: an <see cref="EventSourcedSaga" /> was started as the child of another saga, which it
/// reports to when it completes. Registered with the event store as <c>wolverine_saga_parent_linked</c>.
/// </summary>
/// <param name="ParentId">The parent saga's id, as text</param>
/// <param name="SagaType">The full name of the parent saga's type</param>
public sealed record SagaParentLinked(string ParentId, string SagaType);

internal static class SagaLinkEvents
{
    /// <summary>
    /// Apply one of the link events to a saga's links. Idempotent: the store's Inline snapshot may apply an event to an
    /// instance Wolverine already changed in memory while the handler ran
    /// </summary>
    public static void Apply(Saga saga, object linkEvent)
    {
        switch (linkEvent)
        {
            case SagaChildStarted started:
                var links = saga.SagaLinks ??= new SagaLinks();
                if (links.Children.All(x => x.Id != started.ChildId))
                {
                    links.Children.Add(new ChildSagaLink(started.ChildId, started.SagaType));
                }

                break;

            case SagaChildFinished finished:
                saga.SagaLinks?.Children.RemoveAll(x => x.Id == finished.ChildId);
                break;

            case SagaParentLinked linked:
                (saga.SagaLinks ??= new SagaLinks()).Parent ??= new SagaParentLink(linked.ParentId, linked.SagaType);
                break;
        }
    }

    /// <summary>
    /// The children of an event-sourced parent still running once the events appended to its stream so far apply: those
    /// it had, those it started, less those it heard back from or cancelled
    /// </summary>
    public static List<ChildSagaLink> RunningChildren(Saga? saga, IEnumerable<object> appended)
    {
        var running = new List<ChildSagaLink>(saga?.SagaLinks?.Children ?? []);
        foreach (var e in appended)
        {
            switch (e)
            {
                case SagaChildStarted started when running.All(x => x.Id != started.ChildId):
                    running.Add(new ChildSagaLink(started.ChildId, started.SagaType));
                    break;
                case SagaChildFinished finished:
                    running.RemoveAll(x => x.Id == finished.ChildId);
                    break;
            }
        }

        return running;
    }

    /// <summary>The parent of an event-sourced child, from its state or the events appended to its stream so far</summary>
    public static SagaParentLink? ParentOf(Saga? saga, IEnumerable<object> appended)
        => saga?.SagaLinks?.Parent ?? appended.OfType<SagaParentLinked>()
            .Select(x => new SagaParentLink(x.ParentId, x.SagaType)).FirstOrDefault();
}
