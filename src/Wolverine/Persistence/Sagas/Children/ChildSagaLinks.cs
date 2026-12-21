using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using ImTools;
using JasperFx.Core.Reflection;
using JasperFx.Events;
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

    /// <summary>GH-6731. The envelope header naming the child saga's type on a child saga's starting message</summary>
    public const string ChildTypeHeader = "wolverine.saga.child-type";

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
        if (parentNamedBy(context) is not { } parent) return;

        (saga.SagaLinks ??= new SagaLinks()).Parent = parent;
    }

    private static SagaParentLink? parentNamedBy(MessageContext context)
    {
        if (context.Envelope is not { HasHeaders: true } envelope) return null;
        if (!envelope.Headers.TryGetValue(ParentIdHeader, out var parentId) || string.IsNullOrEmpty(parentId)) return null;

        envelope.Headers.TryGetValue(ParentTypeHeader, out var parentType);
        return new SagaParentLink(parentId, parentType ?? string.Empty);
    }

    /// <summary>
    /// GH-6731. Generated code, in an event-sourced child saga's starting chain: the new child records the parent named
    /// on its starting message with a <see cref="SagaParentLinked" /> event
    /// </summary>
    public static ValueTask CaptureParentAsync<TSaga>(IEventStream<TSaga> stream, TSaga? saga, object sagaId,
        MessageContext context) where TSaga : EventSourcedSaga
    {
        if (SagaLinkEvents.ParentOf(saga, appended(stream)) != null) return ValueTask.CompletedTask;
        if (parentNamedBy(context) is not { } parent) return ValueTask.CompletedTask;

        var linked = new SagaParentLinked(parent.Id, parent.SagaType);
        stream.AppendOne(linked);

        // An instance Start runs on a saga that is not the stream's aggregate yet, and is not saved: the event is
        if (saga != null) SagaLinkEvents.Apply(saga, linked);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// GH-6731. Generated code, in an event-sourced parent saga's chains once its handler ran: a
    /// <see cref="SagaChildStarted" /> for each child it started and a <see cref="SagaChildFinished" /> for each child
    /// it cancelled, read from the messages it sent. A parent that has completed with children still running cancels
    /// them, as a document parent does
    /// </summary>
    public static async ValueTask RecordChildLinksAsync<TSaga>(IEventStream<TSaga> stream, TSaga? saga, object sagaId,
        MessageContext context) where TSaga : EventSourcedSaga
    {
        var parentId = sagaId.ToString();
        var parentType = typeof(TSaga).FullName;

        var started = new List<string>();
        var cancelled = new List<string>();
        foreach (var envelope in context.Outstanding)
        {
            if (envelope.SagaId is not { Length: > 0 } childId) continue;

            if (envelope.Message is CancelChildSaga cancel)
            {
                if (cancelled.Contains(childId)) continue;

                cancelled.Add(childId);
                stream.AppendOne(new SagaChildFinished(childId, ChildSagaOutcome.Cancelled) { Reason = cancel.Reason });
                continue;
            }

            if (!envelope.HasHeaders ||
                !envelope.Headers.TryGetValue(ParentIdHeader, out var parent) || parent != parentId ||
                !envelope.Headers.TryGetValue(ParentTypeHeader, out var type) || type != parentType ||
                !envelope.Headers.TryGetValue(ChildTypeHeader, out var childType) || childType == null)
            {
                continue;
            }

            // One child start goes to every endpoint its message is routed to
            if (started.Contains(childId)) continue;
            started.Add(childId);
            stream.AppendOne(new SagaChildStarted(childId, childType));
        }

        if (!isCompleted(stream, saga)) return;

        var running = SagaLinkEvents.RunningChildren(saga, appended(stream));
        if (running.Count == 0) return;

        foreach (var child in running)
        {
            await context.EnqueueCascadingAsync(new ChildSagaCancellation(child, null)).ConfigureAwait(false);
            stream.AppendOne(new SagaChildFinished(child.Id, ChildSagaOutcome.Cancelled));
        }

        saga?.SagaLinks?.Children.Clear();
    }

    /// <summary>
    /// GH-6731. Generated code, in an event-sourced parent saga's chain for a child's report: as
    /// <see cref="Finish" />, and the parent records a <see cref="SagaChildFinished" /> event
    /// </summary>
    public static bool FinishEventSourced<TSaga>(IEventStream<TSaga> stream, TSaga parent, ChildSagaReport report)
        where TSaga : EventSourcedSaga
    {
        if (!Finish(parent, report)) return false;

        stream.AppendOne(new SagaChildFinished(report.ChildId, report.Outcome) { Reason = report.FailureReason });
        return true;
    }

    /// <summary>
    /// GH-6731. Generated code, in an event-sourced child saga's chains once Wolverine's own events are appended: a child
    /// that has just completed reports to its parent, in the same unit of work as its events. The report carries the
    /// child's state with those events applied, by the store's own live aggregation
    /// </summary>
    public static async ValueTask ReportEventSourcedAsync<TChild>(IEventStream<TChild> stream, TChild? saga,
        object sagaId, MessageContext context) where TChild : EventSourcedSaga
    {
        var events = appended(stream);
        if (!isCompleted(stream, saga) || SagaLinkEvents.ParentOf(saga, events) is not { } parent) return;

        var evolver = context.Runtime.Options.EventSourcedSagas.EvolverFor(typeof(TChild));
        var final = await evolver.EvolveAsync(context, saga, stream.Events, stream.Cancellation)
            .ConfigureAwait(false) ?? saga;

        // The events are not saved yet, so the store may not have stamped them: an unsaved SagaCompleted applies the
        // default timestamp. The copy says when it was reported instead; the stream keeps the recorded time
        if (final is { CompletedAt: { } completedAt } && completedAt == default) final.CompletedAt = context.Runtime.Options.Durability.Clock.GetUtcNow();

        // MarkFailed() is only in memory: the evolved state cannot know it
        var reason = saga != null && saga.HasFailed(out var failure)
            ? failure ?? "Failed"
            : final == null ? null : FailureOf(final);

        var childId = sagaId.ToString()!;
        object report = reason != null
            ? new ChildSagaFailed<TChild>(childId, final!, reason)
            : new ChildSagaCompleted<TChild>(childId, final!);

        await context.PublishAsync(report, new DeliveryOptions { SagaId = parent.Id }).ConfigureAwait(false);
    }

    private static IEnumerable<object> appended<TSaga>(IEventStream<TSaga> stream) where TSaga : notnull
        => stream.Events.Select(x => x.Data);

    // A saga loaded completed never reaches a handler, so it is completed by this message: with MarkCompleted(), or with
    // an event the handler returned
    private static bool isCompleted<TSaga>(IEventStream<TSaga> stream, TSaga? saga) where TSaga : EventSourcedSaga
        => saga?.IsCompleted() == true || stream.Events.Any(x => x.Data is SagaCompleted or Archived);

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
