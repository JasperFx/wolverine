using Wolverine.Persistence.Sagas.Children;
using Wolverine.Runtime;

// ReSharper disable once CheckNamespace
namespace Wolverine;

/// <summary>
/// GH-5669. Sent by Wolverine to a parent saga when a child saga it started with <see cref="Saga.StartChild{TChild}" />
/// completes. Carries the child's final state. A saga that handles <c>ChildSagaCompleted&lt;TChild&gt;</c> (and
/// <see cref="ChildSagaFailed{TChild}" />, which it must handle as well) is a parent of <typeparamref name="TChild" />.
/// </summary>
/// <param name="ChildId">The child saga's id, as text</param>
/// <param name="Child">The child saga as it was when it completed</param>
public sealed record ChildSagaCompleted<TChild>(string ChildId, TChild Child) : ChildSagaReport(ChildId) where TChild : Saga;

/// <summary>
/// GH-5669. Sent by Wolverine to a parent saga when a child saga it started with <see cref="Saga.StartChild{TChild}" />
/// completes as a failure: the child called <see cref="Saga.MarkFailed" />, or it was a <see cref="CompensatingSaga" />
/// that completed after compensating. Carries the child's final state.
/// </summary>
/// <param name="ChildId">The child saga's id, as text</param>
/// <param name="Child">The child saga as it was when it completed</param>
/// <param name="Reason">Why the child failed</param>
public sealed record ChildSagaFailed<TChild>(string ChildId, TChild Child, string? Reason) : ChildSagaReport(ChildId)
    where TChild : Saga
{
    internal override ChildSagaOutcome Outcome => ChildSagaOutcome.Failed;
    internal override string? FailureReason => Reason;
}

/// <summary>GH-5669. Either report of a child saga to its parent: <see cref="ChildSagaCompleted{TChild}" /> or <see cref="ChildSagaFailed{TChild}" /></summary>
/// <param name="ChildId">The child saga's id, as text</param>
public abstract record ChildSagaReport(string ChildId)
{
    // GH-6731: what an event-sourced parent records in its stream when it hears back
    internal virtual ChildSagaOutcome Outcome => ChildSagaOutcome.Completed;
    internal virtual string? FailureReason => null;
}

/// <summary>
/// GH-5669. Sent by Wolverine to each child saga a parent still has running when the parent calls
/// <see cref="Saga.CancelChildren" />, or when the parent completes. A child saga that declares
/// <c>Handle(CancelChildSaga&lt;TChild&gt;)</c> decides what cancelling means for it; any other child simply completes.
/// A cancelled child does not report back to its parent. A child that is itself a parent cancels its own running
/// children when it completes, so the cancellation reaches every generation.
/// </summary>
/// <param name="Reason">Why the parent cancelled its children, if it said</param>
public sealed record CancelChildSaga<TChild>(string? Reason) : CancelChildSaga(Reason) where TChild : Saga;

/// <summary>GH-5669. The cancellation of a child saga by its parent. See <see cref="CancelChildSaga{TChild}" /></summary>
/// <param name="Reason">Why the parent cancelled its children, if it said</param>
public abstract record CancelChildSaga(string? Reason);

/// <summary>
/// GH-5669. A saga's links to the saga that started it and to the child sagas it started, kept with the saga's own
/// state (<see cref="Saga.SagaLinks" />). Written by Wolverine; application code reads it. GH-6731: an
/// <see cref="EventSourcedSaga" /> rebuilds it from Wolverine's own events in its stream (<see cref="SagaChildStarted" />,
/// <see cref="SagaChildFinished" />, <see cref="SagaParentLinked" />).
/// </summary>
public sealed class SagaLinks
{
    /// <summary>The parent saga that started this one with <see cref="Saga.StartChild{TChild}" />, if any</summary>
    public SagaParentLink? Parent { get; set; }

    /// <summary>The child sagas this saga started and has not heard back from yet</summary>
    public List<ChildSagaLink> Children { get; set; } = [];
}

/// <summary>GH-5669. The parent of a child saga</summary>
/// <param name="Id">The parent saga's id, as text</param>
/// <param name="SagaType">The full name of the parent saga's type</param>
public sealed record SagaParentLink(string Id, string SagaType);

/// <summary>GH-5669. A child saga its parent started and has not heard back from yet</summary>
/// <param name="Id">The child saga's id, as text</param>
/// <param name="SagaType">The full name of the child saga's type</param>
public sealed record ChildSagaLink(string Id, string SagaType);

/// <summary>
/// GH-5669. The starting message of a child saga, as <see cref="Saga.StartChild{TChild}" /> returns it. Return it from
/// the parent's handler, or add it to an <see cref="OutgoingMessages" />: Wolverine sends <see cref="Message" /> with
/// the parent's identity, so the child knows who to report to.
/// </summary>
public sealed class ChildSagaStart : ISendMyself
{
    private readonly Type _parentType;
    private readonly string _parentId;

    internal ChildSagaStart(Type parentType, string parentId, Type childType, object message, string childId)
    {
        _parentType = parentType;
        _parentId = parentId;
        ChildType = childType;
        Message = message;
        ChildId = childId;
    }

    /// <summary>The child saga's type</summary>
    public Type ChildType { get; }

    /// <summary>The child saga's starting message</summary>
    public object Message { get; }

    /// <summary>The child saga's id, as text, read from <see cref="Message" /></summary>
    public string ChildId { get; }

    ValueTask ISendMyself.ApplyAsync(IMessageContext context)
    {
        if (context is MessageContext { Runtime: WolverineRuntime runtime })
        {
            runtime.Handlers.ChildSagas.AssertCanStart(_parentType, ChildType, Message.GetType());
        }

        // The child's own id, not the parent's: the start message would otherwise inherit the parent's saga id
        var options = new DeliveryOptions { SagaId = ChildId };
        options.Headers[ChildSagaLinks.ParentIdHeader] = _parentId;
        options.Headers[ChildSagaLinks.ParentTypeHeader] = _parentType.FullName!;

        // GH-6731: an event-sourced parent records the child it started from this message's envelope
        options.Headers[ChildSagaLinks.ChildTypeHeader] = ChildType.FullName!;
        return context.PublishAsync(Message, options);
    }
}
