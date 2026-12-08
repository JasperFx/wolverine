// SPIKE GH-5669. Throwaway: parent and child saga links

namespace Wolverine;

/// <summary>
/// SPIKE GH-5669. Sent by Wolverine to the parent saga when a child saga it started with
/// <see cref="Saga.StartChild{TChild}" /> completes. Carries the child's final state.
/// </summary>
public sealed record ChildSagaCompleted<TChild>(string ChildId, TChild Child) : ChildSagaReport(ChildId) where TChild : Saga;

/// <summary>
/// SPIKE GH-5669. Sent by Wolverine to the parent saga when a child saga it started fails: the child called
/// <see cref="Saga.MarkFailed" />, or a compensating child finished its compensation
/// </summary>
public sealed record ChildSagaFailed<TChild>(string ChildId, TChild Child, string? Reason) : ChildSagaReport(ChildId) where TChild : Saga;

/// <summary>SPIKE GH-5669. Either report of a child to its parent</summary>
public abstract record ChildSagaReport(string ChildId);

/// <summary>
/// SPIKE GH-5669. Sent by <see cref="Saga.CancelChildren" /> to each child the parent still has running. A child that
/// declares <c>Handle(CancelChildSaga&lt;TChild&gt;)</c> decides what cancelling means; any other child simply
/// completes. A cancelled child does not report back to its parent.
/// </summary>
public sealed record CancelChildSaga<TChild>(string? Reason) : CancelChildSaga(Reason) where TChild : Saga;

/// <summary>SPIKE GH-5669</summary>
public abstract record CancelChildSaga(string? Reason);

/// <summary>SPIKE GH-5669. The parent of a child saga, kept with the child's state. Written by Wolverine</summary>
public sealed record SagaParentLink(string Id, string SagaType);

/// <summary>SPIKE GH-5669. A child saga its parent started and has not heard back from. Written by Wolverine</summary>
public sealed record ChildSagaLink(string Id, string SagaType);
