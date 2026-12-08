using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Persistence.Sagas.Children;

/// <summary>
/// SPIKE GH-5669. Runtime side of parent/child saga links. Throwaway code: reflection where the real thing would
/// generate code, a static type registry where the real thing would hang off the HandlerGraph
/// </summary>
public static class ChildSagas
{
    public const string ParentIdHeader = "wolverine.saga.parent-id";
    public const string ParentTypeHeader = "wolverine.saga.parent-type";

    private static readonly ConcurrentDictionary<string, Type> _childTypes = new();
    private static readonly ConcurrentDictionary<Type, MemberInfo?> _sagaIdMembers = new();
    private static readonly ConcurrentDictionary<(Type, Type), MemberInfo?> _messageIdMembers = new();

    internal static string IdOf(Saga saga)
    {
        var type = saga.GetType();
        var member = _sagaIdMembers.GetOrAdd(type, t => SagaChain.DetermineSagaIdMember(t, t));
        var value = member switch
        {
            PropertyInfo p => p.GetValue(saga),
            FieldInfo f => f.GetValue(saga),
            _ => null
        };

        return value?.ToString() ?? throw new InvalidOperationException(
            $"Saga {type.FullNameInCode()} has no identity yet, so it cannot start a child saga. Set its id before calling StartChild()");
    }

    internal static string ChildIdFor(Type childType, object message)
    {
        var member = _messageIdMembers.GetOrAdd((message.GetType(), childType),
            k => SagaChain.DetermineSagaIdMember(k.Item1, k.Item2));
        var value = member switch
        {
            PropertyInfo p => p.GetValue(message),
            FieldInfo f => f.GetValue(message),
            _ => null
        };

        return value?.ToString() ?? throw new InvalidOperationException(
            $"StartChild<{childType.FullNameInCode()}>() needs the child's saga id on {message.GetType().FullNameInCode()}, so the parent knows which children it is waiting for");
    }

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "SPIKE")]
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "SPIKE")]
    internal static object CancelMessageFor(ChildSagaLink child, string? reason)
        => Activator.CreateInstance(typeof(CancelChildSaga<>).MakeGenericType(ChildTypeNamed(child.SagaType)), reason)!;

    internal static Type ChildTypeNamed(string name)
        => _childTypes.TryGetValue(name, out var type)
            ? type
            : throw new InvalidOperationException($"Unknown child saga type {name}");

    /// <summary>Generated code: the child keeps the parent named on its starting message</summary>
    public static void CaptureParent(Saga saga, MessageContext context)
    {
        if (saga.ParentSaga != null) return;
        if (context.Envelope is not { HasHeaders: true } envelope) return;
        if (!envelope.Headers.TryGetValue(ParentIdHeader, out var parentId) || parentId == null) return;

        envelope.Headers.TryGetValue(ParentTypeHeader, out var parentType);
        saga.ParentSaga = new SagaParentLink(parentId, parentType ?? "");
    }

    /// <summary>Generated code: a child that has just completed tells its parent, in the same transaction</summary>
    public static ValueTask ReportAsync<TChild>(TChild saga, MessageContext context) where TChild : Saga
    {
        if (!saga.IsCompleted() || saga.ParentSaga is not { } parent) return ValueTask.CompletedTask;

        var childId = IdOf(saga);
        object report = failureOf(saga) is { } reason
            ? new ChildSagaFailed<TChild>(childId, saga, reason)
            : new ChildSagaCompleted<TChild>(childId, saga);

        // Addressed to the parent by the saga-id header: the report has no member naming the parent
        return context.PublishAsync(report, new DeliveryOptions { SagaId = parent.Id });
    }

    private static string? failureOf(Saga saga)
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
    /// Generated code, in the parent: the child is no longer running. False for a report the parent already had (or
    /// never asked for), which is then skipped
    /// </summary>
    public static bool Finish(Saga parent, ChildSagaReport report)
        => parent.RunningChildren != null && parent.RunningChildren.RemoveAll(x => x.Id == report.ChildId) > 0;

    internal static readonly MethodInfo CancelledByParentMethod = typeof(Saga).GetMethod(nameof(Saga.CancelledByParent))!;

    internal static Type? ChildTypeOfReport(Type messageType)
    {
        if (!messageType.IsGenericType) return null;
        var definition = messageType.GetGenericTypeDefinition();
        return definition == typeof(ChildSagaCompleted<>) || definition == typeof(ChildSagaFailed<>)
            ? messageType.GetGenericArguments()[0]
            : null;
    }

    internal static bool IsCancel(Type messageType)
        => messageType.IsGenericType && messageType.GetGenericTypeDefinition() == typeof(CancelChildSaga<>);

    /// <summary>
    /// Bootstrap: a saga that handles <c>ChildSagaCompleted&lt;TChild&gt;</c> or <c>ChildSagaFailed&lt;TChild&gt;</c>
    /// makes TChild a child saga type. Each child type gets a chain for <c>CancelChildSaga&lt;TChild&gt;</c>, its own
    /// <c>Handle</c> if it declares one, or one that simply completes it
    /// </summary>
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "SPIKE")]
    internal static IReadOnlyList<HandlerCall> FindCalls(IReadOnlyList<HandlerCall> discovered, out HashSet<Type> childTypes)
    {
        childTypes = discovered
            .Where(x => x.HandlerType.CanBeCastTo<Saga>())
            .Select(x => ChildTypeOfReport(x.MessageType))
            .OfType<Type>()
            .ToHashSet();

        var found = new List<HandlerCall>();
        foreach (var childType in childTypes)
        {
            _childTypes[childType.FullName!] = childType;

            var cancelType = typeof(CancelChildSaga<>).MakeGenericType(childType);
            if (discovered.Any(x => x.HandlerType == childType && x.MessageType == cancelType)) continue;

            found.Add(new HandlerCall(childType, CancelledByParentMethod, cancelType));
        }

        return found;
    }
}

/// <summary>SPIKE GH-5669. A child's starting message, sent with its parent's identity</summary>
internal sealed class ChildSagaStart : ISendMyself
{
    private readonly object _message;
    private readonly string _childId;
    private readonly SagaParentLink _parent;

    public ChildSagaStart(object message, string childId, SagaParentLink parent)
    {
        _message = message;
        _childId = childId;
        _parent = parent;
    }

    public object Message => _message;

    public ValueTask ApplyAsync(IMessageContext context)
    {
        // The child's own id, not the parent's: otherwise the start message would inherit the parent's saga id
        var options = new DeliveryOptions { SagaId = _childId };
        options.Headers[ChildSagas.ParentIdHeader] = _parent.Id;
        options.Headers[ChildSagas.ParentTypeHeader] = _parent.SagaType;
        return context.PublishAsync(_message, options);
    }
}

/// <summary>SPIKE GH-5669. In a child saga's starting chain, keep the parent named on the envelope</summary>
internal class CaptureParentSagaFrame : SyncFrame
{
    private readonly Variable _saga;
    private Variable? _context;

    public CaptureParentSagaFrame(Variable saga)
    {
        _saga = saga;
        uses.Add(saga);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(MessageContext));
        yield return _context;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-5669: a child saga keeps the parent that started it");
        writer.Write($"{typeof(ChildSagas).FullNameInCode()}.{nameof(ChildSagas.CaptureParent)}({_saga.Usage}, {_context!.Usage});");
        Next?.GenerateCode(method, writer);
    }
}

/// <summary>SPIKE GH-5669. In a child saga's chains, report to the parent once the child has completed</summary>
internal class ReportToParentSagaFrame : AsyncFrame
{
    private readonly Variable _saga;
    private Variable? _context;

    public ReportToParentSagaFrame(Variable saga)
    {
        _saga = saga;
        uses.Add(saga);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(MessageContext));
        yield return _context;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-5669: a completed child saga reports to its parent, in this transaction");
        writer.Write(
            $"await {typeof(ChildSagas).FullNameInCode()}.{nameof(ChildSagas.ReportAsync)}<{_saga.VariableType.FullNameInCode()}>({_saga.Usage}, {_context!.Usage}).ConfigureAwait(false);");
        Next?.GenerateCode(method, writer);
    }
}

/// <summary>SPIKE GH-5669. In a parent's chain for a child's report: skip a report for a child no longer running</summary>
internal class ChildReportGuardFrame : SyncFrame
{
    private readonly Variable _saga;
    private readonly Type _messageType;
    private Variable? _message;

    public ChildReportGuardFrame(Variable saga, Type messageType)
    {
        _saga = saga;
        _messageType = messageType;
        uses.Add(saga);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _message = chain.FindVariable(_messageType);
        yield return _message;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-5669: a report for a child the parent is no longer waiting for is a duplicate");
        writer.Write($"BLOCK:if (!{typeof(ChildSagas).FullNameInCode()}.{nameof(ChildSagas.Finish)}({_saga.Usage}, {_message!.Usage}))");
        new ReturnFrame().GenerateCode(method, writer);
        writer.FinishBlock();
        Next?.GenerateCode(method, writer);
    }
}
