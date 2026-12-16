using Wolverine.Persistence.Sagas.Children;

// ReSharper disable once CheckNamespace
namespace Wolverine;

// GH-5669: parent and child saga links
public abstract partial class Saga
{
    /// <summary>
    /// GH-5669. This saga's links to the parent saga that started it with <see cref="StartChild{TChild}" />, and to the
    /// child sagas it started itself and has not heard back from yet. Written by Wolverine and kept with the saga's
    /// state; null for a saga that has neither. Not mapped by EF Core unless the saga's entity mapping maps it with
    /// <c>MapSagaLinks()</c>.
    /// </summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public SagaLinks? SagaLinks { get; set; }

    /// <summary>
    /// GH-5669. Is any child saga this saga started with <see cref="StartChild{TChild}" /> still running, that is, not
    /// yet reported back with <see cref="ChildSagaCompleted{TChild}" /> or <see cref="ChildSagaFailed{TChild}" />?
    /// </summary>
    protected bool HasRunningChildren() => SagaLinks is { Children.Count: > 0 };

    /// <summary>
    /// GH-5669. Start a child saga of type <typeparamref name="TChild" /> with <paramref name="message" />, one of its
    /// starting messages, which must carry the child's saga id. Return the result from this saga's handler, or add it
    /// to an <see cref="OutgoingMessages" />. When the child completes, Wolverine sends this saga
    /// <see cref="ChildSagaCompleted{TChild}" /> or <see cref="ChildSagaFailed{TChild}" />, carrying the child's final
    /// state; this saga must handle both. This saga needs its own id before it starts a child.
    /// </summary>
    /// <param name="message">The child saga's starting message, carrying the child's saga id</param>
    protected ChildSagaStart StartChild<TChild>(object message) where TChild : Saga
    {
        ArgumentNullException.ThrowIfNull(message);

        var childId = ChildSagaLinks.ChildIdFor(typeof(TChild), message);
        var parentId = ChildSagaLinks.IdOf(this);

        var links = SagaLinks ??= new SagaLinks();
        if (links.Children.All(x => x.Id != childId))
        {
            links.Children.Add(new ChildSagaLink(childId, typeof(TChild).FullName!));
        }

        return new ChildSagaStart(GetType(), parentId, typeof(TChild), message, childId);
    }

    /// <summary>
    /// GH-5669. Cancel every child saga this saga started that is still running: each gets a
    /// <see cref="CancelChildSaga{TChild}" />. Return the result from this saga's handler. The children are no longer
    /// waited for, and do not report back. A parent that completes with children still running cancels them anyway.
    /// </summary>
    /// <param name="reason">Why, passed on to the children</param>
    protected OutgoingMessages CancelChildren(string? reason = null)
        => new(ChildSagaLinks.Cancellations(SagaLinks, reason));

    private bool _failed;
    private string? _failure;

    /// <summary>
    /// GH-5669. Complete this saga as a failure. A child saga then reports <see cref="ChildSagaFailed{TChild}" /> to its
    /// parent instead of <see cref="ChildSagaCompleted{TChild}" />. For any other saga this is the same as
    /// <see cref="MarkCompleted" />.
    /// </summary>
    /// <param name="reason">Why, passed on to the parent</param>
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

    /// <summary>
    /// Not called by application code: what a child saga does with its parent's <see cref="CancelChildSaga{TChild}" />
    /// when it declares no <c>Handle</c> for it. It completes.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public void CancelledByParent() => MarkCompleted();
}
