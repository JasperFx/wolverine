using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using ImTools;
using JasperFx.Core.Reflection;
using Wolverine.Runtime;

namespace Wolverine.Persistence.Sagas.Children;

/// <summary>
/// GH-5669. The runtime side of parent and child saga links, called from the generated saga handlers. Not for
/// application code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ChildSagaLinks
{
    /// <summary>The envelope header naming the parent saga's id on a child saga's starting message</summary>
    public const string ParentIdHeader = "wolverine.saga.parent-id";

    /// <summary>The envelope header naming the parent saga's type on a child saga's starting message</summary>
    public const string ParentTypeHeader = "wolverine.saga.parent-type";

    private static ImHashMap<Type, MemberInfo?> _sagaIdMembers = ImHashMap<Type, MemberInfo?>.Empty;
    private static ImHashMap<(Type Message, Type Child), MemberInfo?> _messageIdMembers =
        ImHashMap<(Type Message, Type Child), MemberInfo?>.Empty;

    /// <summary>The saga's own id, as text: the same text Wolverine puts in the saga id envelope header</summary>
    internal static string IdOf(Saga saga)
    {
        var type = saga.GetType();
        if (!_sagaIdMembers.TryFind(type, out var member))
        {
            member = SagaChain.DetermineSagaIdMember(type, type);
            _sagaIdMembers = _sagaIdMembers.AddOrUpdate(type, member);
        }

        var value = valueOf(member, saga);
        return isEmpty(value)
            ? throw new InvalidOperationException(
                $"Saga {type.FullNameInCode()} has no identity yet, so it cannot start a child saga. Set its id before calling StartChild()")
            : value!.ToString()!;
    }

    /// <summary>The child saga's id, as text, read from its starting message</summary>
    internal static string ChildIdFor(Type childType, object message)
    {
        var messageType = message.GetType();
        if (!_messageIdMembers.TryFind((messageType, childType), out var member))
        {
            member = SagaChain.DetermineSagaIdMember(messageType, childType, handlerMethodsOf(childType, messageType));
            _messageIdMembers = _messageIdMembers.AddOrUpdate((messageType, childType), member);
        }

        if (member == null)
        {
            throw new InvalidOperationException(
                $"StartChild<{childType.FullNameInCode()}>() needs the child's saga id on its starting message, but {messageType.FullNameInCode()} has no saga identity member for {childType.FullNameInCode()}. The parent has to know which children it is waiting for");
        }

        var value = valueOf(member, message);
        return isEmpty(value)
            ? throw new InvalidOperationException(
                $"StartChild<{childType.FullNameInCode()}>() needs the child's saga id on its starting message, but {messageType.FullNameInCode()}.{member.Name} is empty")
            : value!.ToString()!;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Saga types are rooted by handler discovery. See the AOT guide.")]
    private static MethodInfo[] handlerMethodsOf(Type childType, Type messageType)
        => childType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Where(x => x.GetParameters().Any(p => p.ParameterType == messageType))
            .ToArray();

    private static object? valueOf(MemberInfo? member, object target) => member switch
    {
        PropertyInfo p => p.GetValue(target),
        FieldInfo f => f.GetValue(target),
        _ => null
    };

    private static bool isEmpty(object? value) => value switch
    {
        null => true,
        string s => string.IsNullOrEmpty(s),
        Guid g => g == Guid.Empty,
        int i => i == 0,
        long l => l == 0,
        _ => false
    };

    /// <summary>Generated code: a new child saga keeps the parent named on its starting message</summary>
    public static void CaptureParent(Saga saga, MessageContext context)
    {
        if (saga.SagaLinks?.Parent != null) return;
        if (context.Envelope is not { HasHeaders: true } envelope) return;
        if (!envelope.Headers.TryGetValue(ParentIdHeader, out var parentId) || string.IsNullOrEmpty(parentId)) return;

        envelope.Headers.TryGetValue(ParentTypeHeader, out var parentType);
        (saga.SagaLinks ??= new SagaLinks()).Parent = new SagaParentLink(parentId, parentType ?? string.Empty);
    }

    /// <summary>
    /// Generated code: a child saga that has just completed reports to its parent, in the same unit of work as the
    /// child's own state
    /// </summary>
    public static ValueTask ReportAsync<TChild>(TChild saga, MessageContext context) where TChild : Saga
    {
        if (!saga.IsCompleted() || saga.SagaLinks?.Parent is not { } parent) return ValueTask.CompletedTask;

        var childId = IdOf(saga);
        object report = FailureOf(saga) is { } reason
            ? new ChildSagaFailed<TChild>(childId, saga, reason)
            : new ChildSagaCompleted<TChild>(childId, saga);

        // Addressed to the parent by the saga id header: the report has no member naming the parent
        return context.PublishAsync(report, new DeliveryOptions { SagaId = parent.Id });
    }

    /// <summary>Why a completed saga failed, or null when it did not</summary>
    internal static string? FailureOf(Saga saga)
    {
        if (saga.HasFailed(out var reason)) return reason ?? "Failed";

        if (saga is CompensatingSaga { Status: SagaStatus.Compensated or SagaStatus.CompensationFailed } compensated)
        {
            var last = compensated.CompensationLog.LastOrDefault();
            return last == null
                ? $"Compensation ended {compensated.Status}"
                : $"{last.Step} failed with {last.ExceptionType}, compensation {last.Outcome}";
        }

        return null;
    }

    /// <summary>
    /// Generated code, in a parent's chain for a child's report: the child is no longer running. False for a report the
    /// parent already had, or never asked for, which then reaches neither the parent's handler nor its storage
    /// </summary>
    public static bool Finish(Saga parent, ChildSagaReport report)
        => parent.SagaLinks?.Children.RemoveAll(x => x.Id == report.ChildId) > 0;

    /// <summary>
    /// Generated code, in a parent saga's chains: a parent that has completed with children still running cancels
    /// them. Their cancellations go out in the parent's own unit of work
    /// </summary>
    public static async ValueTask CancelRunningChildrenAsync(Saga parent, MessageContext context)
    {
        if (!parent.IsCompleted() || parent.SagaLinks is not { Children.Count: > 0 } links) return;

        foreach (var cancellation in Cancellations(links, null)) await context.EnqueueCascadingAsync(cancellation).ConfigureAwait(false);
    }

    /// <summary>One cancellation per running child, which are then no longer waited for</summary>
    internal static List<object> Cancellations(SagaLinks? links, string? reason)
    {
        var cancellations = new List<object>();
        if (links == null) return cancellations;

        cancellations.AddRange(links.Children.Select(child => new ChildSagaCancellation(child, reason)));
        links.Children.Clear();
        return cancellations;
    }

    internal static readonly MethodInfo CancelledByParentMethod = typeof(Saga).GetMethod(nameof(Saga.CancelledByParent))!;

    /// <summary>The child saga type of a <c>ChildSagaCompleted&lt;T&gt;</c> or <c>ChildSagaFailed&lt;T&gt;</c>, or null</summary>
    internal static Type? ChildTypeOfReport(Type messageType)
    {
        if (!messageType.IsGenericType || messageType.IsGenericTypeDefinition) return null;

        var definition = messageType.GetGenericTypeDefinition();
        return definition == typeof(ChildSagaCompleted<>) || definition == typeof(ChildSagaFailed<>)
            ? messageType.GetGenericArguments()[0]
            : null;
    }

    /// <summary>Is this a <c>CancelChildSaga&lt;T&gt;</c>?</summary>
    internal static bool IsCancellation(Type messageType)
        => messageType is { IsGenericType: true, IsGenericTypeDefinition: false } &&
           messageType.GetGenericTypeDefinition() == typeof(CancelChildSaga<>);

    /// <summary>One of the messages Wolverine sends between parent and child sagas, always addressed by the saga id header</summary>
    internal static bool IsLinkMessage(Type messageType) => ChildTypeOfReport(messageType) != null || IsCancellation(messageType);
}

/// <summary>GH-5669. The cancellation of one running child saga, sent by its parent</summary>
internal sealed class ChildSagaCancellation : ISendMyself
{
    public ChildSagaCancellation(ChildSagaLink child, string? reason)
    {
        Child = child;
        Reason = reason;
    }

    public ChildSagaLink Child { get; }
    public string? Reason { get; }

    public ValueTask ApplyAsync(IMessageContext context)
    {
        var runtime = context is MessageContext { Runtime: WolverineRuntime r }
            ? r
            : throw new InvalidOperationException("A child saga can only be cancelled from a Wolverine message handler");

        var cancellation = runtime.Handlers.ChildSagas.CancellationFor(Child.SagaType, Reason);
        return context.PublishAsync(cancellation, new DeliveryOptions { SagaId = Child.Id });
    }
}
