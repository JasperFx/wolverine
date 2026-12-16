using System.Diagnostics.CodeAnalysis;
using JasperFx.Core.Reflection;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Persistence.Sagas.Children;

/// <summary>
/// GH-5669. Which saga types are parents of which: a saga that handles <c>ChildSagaCompleted&lt;TChild&gt;</c> and
/// <c>ChildSagaFailed&lt;TChild&gt;</c> is a parent of TChild. Built once from handler discovery, read-only afterwards.
/// </summary>
internal sealed class ChildSagaRegistry
{
    public static readonly ChildSagaRegistry Empty = new(new Dictionary<Type, Type[]>(),
        new Dictionary<string, Func<string?, CancelChildSaga>>());

    private readonly Dictionary<Type, Type[]> _childrenByParent;
    private readonly Dictionary<string, Func<string?, CancelChildSaga>> _cancellations;

    private ChildSagaRegistry(Dictionary<Type, Type[]> childrenByParent,
        Dictionary<string, Func<string?, CancelChildSaga>> cancellations)
    {
        _childrenByParent = childrenByParent;
        _cancellations = cancellations;
        ParentTypes = childrenByParent.Keys.ToHashSet();
        ChildTypes = childrenByParent.Values.SelectMany(x => x).ToHashSet();
    }

    /// <summary>Saga types that start child sagas and hear back from them</summary>
    public IReadOnlySet<Type> ParentTypes { get; }

    /// <summary>Saga types some parent saga starts and hears back from</summary>
    public IReadOnlySet<Type> ChildTypes { get; }

    /// <summary>The child saga types of a parent saga type</summary>
    public IReadOnlyList<Type> ChildTypesOf(Type parentType)
        => _childrenByParent.TryGetValue(parentType, out var children) ? children : [];

    /// <summary>The parent saga types of a child saga type</summary>
    public IReadOnlyList<Type> ParentTypesOf(Type childType)
        => _childrenByParent.Where(x => x.Value.Contains(childType)).Select(x => x.Key).ToArray();

    /// <summary>The cancellation for a running child saga of the type named</summary>
    public CancelChildSaga CancellationFor(string childTypeName, string? reason)
        => _cancellations.TryGetValue(childTypeName, out var build)
            ? build(reason)
            : throw new InvalidOperationException(
                $"Cannot cancel child saga type {childTypeName}: no saga in this application handles ChildSagaCompleted<{childTypeName}>, so it is not a child saga type here");

    /// <summary>Refuses a StartChild that no parent could hear back from</summary>
    public void AssertCanStart(Type parentType, Type childType, Type messageType)
    {
        if (!ChildTypesOf(parentType).Contains(childType))
        {
            throw new InvalidSagaException(
                $"Saga {parentType.FullNameInCode()} started a child saga of type {childType.FullNameInCode()}, but it does not handle {nameof(ChildSagaCompleted<Saga>)}<{childType.NameInCode()}> and {nameof(ChildSagaFailed<Saga>)}<{childType.NameInCode()}>, so it would never hear back. Add both Handle methods to {parentType.NameInCode()}");
        }
    }

    /// <summary>
    /// Bootstrap: the parent and child saga types among the discovered handler calls, and for each child type the
    /// chain for its parent's cancellation: its own <c>Handle(CancelChildSaga&lt;TChild&gt;)</c> if it declares one, or
    /// one that simply completes it
    /// </summary>
    // Runs at bootstrap from handler discovery, in a native image too (the Static attach path still discovers handlers).
    // Both closures are over child saga types, which are reference types, so NativeAOT serves them from the shared
    // canonical code: the same shape as Fault<T> in SagaCompensations.FindCalls
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "CancelChildSaga<T> and cancellationOf<T>() closed over reference-type saga types rooted by handler discovery: shared canonical code in a native image, as Fault<T> in SagaCompensations.FindCalls.")]
    [UnconditionalSuppressMessage("Trimming", "IL2060",
        Justification = "cancellationOf<T>() is found by nameof and closed over saga types rooted by handler discovery.")]
    public static ChildSagaRegistry Build(IReadOnlyList<HandlerCall> discovered, out IReadOnlyList<HandlerCall> added)
    {
        var reports = discovered
            .Where(x => x.HandlerType.CanBeCastTo<Saga>())
            .Select(x => (Parent: x.HandlerType, Child: ChildSagaLinks.ChildTypeOfReport(x.MessageType), x.MessageType))
            .Where(x => x.Child != null)
            .ToArray();

        if (reports.Length == 0)
        {
            added = [];
            return Empty;
        }

        var childrenByParent = new Dictionary<Type, Type[]>();
        foreach (var group in reports.GroupBy(x => x.Parent))
        {
            var parentType = group.Key;
            var children = group.Select(x => x.Child!).Distinct().ToArray();

            foreach (var childType in children)
            {
                var handles = group.Where(x => x.Child == childType).Select(x => x.MessageType.GetGenericTypeDefinition()).ToArray();
                if (!handles.Contains(typeof(ChildSagaCompleted<>)) || !handles.Contains(typeof(ChildSagaFailed<>)))
                {
                    var missing = handles.Contains(typeof(ChildSagaCompleted<>)) ? "ChildSagaFailed" : "ChildSagaCompleted";
                    throw new InvalidSagaException(
                        $"Saga {parentType.FullNameInCode()} hears back from child saga {childType.FullNameInCode()}, but does not handle {missing}<{childType.NameInCode()}>. A parent handles both reports of each child type, or it could wait forever for a child that failed or finished");
                }

                assertNotEventSourced(childType, "child");
                if (childType.IsAbstract)
                {
                    throw new InvalidSagaException(
                        $"Saga {parentType.FullNameInCode()} hears back from child saga {childType.FullNameInCode()}, which is abstract. A child saga type is the concrete saga the child's starting message starts");
                }
            }

            assertNotEventSourced(parentType, "parent");
            childrenByParent[parentType] = children;
        }

        var cancellations = new Dictionary<string, Func<string?, CancelChildSaga>>();
        var calls = new List<HandlerCall>();
        foreach (var childType in childrenByParent.Values.SelectMany(x => x).Distinct())
        {
            cancellations[childType.FullName!] = (Func<string?, CancelChildSaga>)typeof(ChildSagaRegistry)
                .GetMethod(nameof(cancellationOf), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .MakeGenericMethod(childType)
                .Invoke(null, null)!;

            var cancelType = typeof(CancelChildSaga<>).MakeGenericType(childType);
            if (discovered.Any(x => x.HandlerType == childType && x.MessageType == cancelType)) continue;

            calls.Add(new HandlerCall(childType, ChildSagaLinks.CancelledByParentMethod, cancelType));
        }

        added = calls;
        return new ChildSagaRegistry(childrenByParent, cancellations);
    }

    private static Func<string?, CancelChildSaga> cancellationOf<TChild>() where TChild : Saga
        => reason => new CancelChildSaga<TChild>(reason);

    // Event-sourced sagas rebuild their state from their events, so the links would need events of their own
    private static void assertNotEventSourced(Type sagaType, string role)
    {
        if (sagaType.CanBeCastTo<EventSourcedSaga>())
        {
            throw new InvalidSagaException(
                $"Saga {sagaType.FullNameInCode()} is an event-sourced saga, which cannot be a {role} saga yet: parent and child saga links are kept with a stored saga's state (GH-5669)");
        }
    }
}
