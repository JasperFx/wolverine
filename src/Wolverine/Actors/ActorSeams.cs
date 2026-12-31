using JasperFx;
using JasperFx.Blocks;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Wolverine.Configuration.Capabilities;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Actors;

// The actor runtime lives in the WolverineFx.Actors package. Core keeps only the store-facing contracts
// (IActorStore, the reminder records, the write cache) and these seams, which the package implements, so the
// handler pipeline, the listeners and the saga code generation can reach the actor runtime without referencing it.

/// <summary>
///     Marks the <c>Actor</c> and <c>EventSourcedActor</c> base classes of WolverineFx.Actors
/// </summary>
internal interface IActorSaga;

/// <summary>
///     What makes a saga type an actor
/// </summary>
public static class ActorTypes
{
    /// <summary>
    ///     Is this saga type an actor: an <c>Actor</c> or an <c>EventSourcedActor</c> from WolverineFx.Actors?
    /// </summary>
    public static bool IsActorType(Type type) => type.CanBeCastTo<IActorSaga>();

    /// <summary>
    ///     Is this saga type an <c>EventSourcedActor</c>, whose state is its own event stream?
    /// </summary>
    public static bool IsEventSourcedActorType(Type type) =>
        IsActorType(type) && type.CanBeCastTo<EventSourcedSaga>();
}

/// <summary>
///     GH-6255. An actor type or an actor message that Wolverine cannot run as an actor
/// </summary>
public class InvalidActorException : Exception
{
    public InvalidActorException(string message) : base(message)
    {
        HelpLink = WolverineErrorReference.For("invalid-actor-exception");
    }

    /// <summary>The message, with a last line linking to this exception's page in the Wolverine error reference (GH-6186).</summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}

/// <summary>
///     Set on <see cref="WolverineOptions" /> by <c>opts.UseActors()</c>
/// </summary>
internal interface IActorsFeature
{
    IActorsRuntime Build(WolverineRuntime runtime, IServiceContainer container);

    /// <summary>
    ///     GH-6452. Does a handler of this chain run a long-running step (take an <c>ActorStep</c>)? Such a chain is
    ///     exempt from <see cref="WolverineOptions.DefaultExecutionTimeout" />
    /// </summary>
    bool RunsLongRunningStep(HandlerChain chain);

    /// <summary>Keep a document actor in memory once its message succeeded</summary>
    Frame RetainFrame(Variable actor);

    /// <summary>Write the reminder changes of an actor's message with its state</summary>
    Frame FlushRemindersFrame(Variable actor, bool isNew);

    /// <summary>Serve an event-sourced actor from its slot's memory through the event store's write cache</summary>
    Frame EnterEventSourcedFrame(Type actorType, Variable actorId);

    Frame RetainEventSourcedFrame(Type actorType, Variable stream, Variable actor, Variable actorId);

    Frame FlushEventSourcedRemindersFrame(Type actorType, Variable stream, Variable actor, Variable actorId, bool isNew);

    /// <summary>
    ///     GH-6957. Runs the actor type's <c>OnActivated</c> method on a copy of the actor that has just come into
    ///     memory, ahead of the handler for the message that follows. Null when the actor type declares neither
    ///     <c>OnActivated</c> nor <c>OnPassivating</c>, so its generated code is what it was
    /// </summary>
    Frame? ActivationFrame(Type actorType, Variable actor);

    /// <summary>
    ///     GH-6957. The generated code that calls the actor types' <c>OnActivated</c> and <c>OnPassivating</c> methods:
    ///     one file for each actor type that declares either. They are files of the handler graph, so
    ///     <c>codegen write</c> and <c>codegen preview</c> see them beside the handlers, and under
    ///     <c>TypeLoadMode.Static</c> they are found and rooted for Native AOT the way a generated handler is
    /// </summary>
    IEnumerable<JasperFx.CodeGeneration.ICodeFile> LifecycleCodeFiles();
}

/// <summary>
///     Set on <see cref="WolverineRuntime" /> at startup when actors are turned on
/// </summary>
internal interface IActorsRuntime
{
    /// <summary>Is this message type handled by an actor?</summary>
    bool HandlesMessage(Type messageType);

    /// <summary>
    ///     GH-6940. A message sent by a handler of an actor's request-then-continue request is its reply when the asking
    ///     actor's type handles it: address it to the asking actor, with the request's id. Anything else is unchanged
    /// </summary>
    DeliveryOptions? AddressReply(Envelope incoming, Type messageType, DeliveryOptions? options);

    ActorDescriptor? Describe(Type actorType);

    Task DeclareWellKnownActorsAsync(CancellationToken token);

    /// <summary>
    ///     Checks before any slot can start. GH-6946: check the layout of every actor topology against the recorded one,
    ///     and record it when none is or when no other node is alive. GH-6949: warn about ReloadOnEveryMessage outside
    ///     Development
    /// </summary>
    Task RunStartupChecksAsync(CancellationToken token);

    /// <summary>
    ///     GH-7105. Whether this node may own slots that it has to hold when it was out of touch with the cluster, so its node
    ///     controller looks into every gap in its heartbeats, also while it owns no slot yet
    /// </summary>
    bool HoldsSlotsWhenOutOfTouch { get; }

    Task<int> PurgeTenantAsync(string tenantId, CancellationToken token);

    /// <summary>GH-7047. <c>AskActorAsync&lt;T&gt;()</c>, for the HTTP endpoints and gRPC methods Wolverine generates</summary>
    Task<T> AskAsync<T>(IMessageBus bus, object message, TimeSpan? timeout, CancellationToken cancellation);

    /// <summary>
    ///     GH-6410. Testing support: when the earliest reminder held on the slots this node owns comes due on the
    ///     application's clock, leaving out reminders already on their way and those of paused actors. Null for none.
    ///     A tracked session plays reminders through this and <see cref="FireDueReminders" /> as time passes
    /// </summary>
    DateTimeOffset? NextReminderDue();

    /// <summary>
    ///     GH-6410. Deliver every reminder due now on the application's clock on the slots this node owns, as the slots'
    ///     own polls would, and return how many were delivered
    /// </summary>
    int FireDueReminders();

    /// <summary>
    ///     GH-6410. Whether a delivered reminder's message is still running on this node
    /// </summary>
    bool HasRemindersInFlight();

    /// <summary>
    ///     GH-6875. The message storage was cleared (<c>IHost.ResetResourceState()</c>, <c>resources clear</c>), and the
    ///     actors and reminders with it. A slot reads its actors and reminders into memory as soon as this node owns it,
    ///     which is before a test can reset anything, so the slots this node owns forget what they hold. Otherwise an
    ///     earlier run's reminder still fires, at an actor that is still in memory
    /// </summary>
    Task StorageWasClearedAsync(CancellationToken token);

    /// <summary>
    ///     GH-6284. The latest progress of this actor's long-running step, from the node that owns its slot, as
    ///     <c>IActorRegistry.ProgressAsync()</c> reports it. Null when the actor never ran a step there or the owning
    ///     node could not be asked. Read by the generated HTTP status endpoint of an actor
    /// </summary>
    Task<ActorProgress?> ProgressOfAsync(Saga actor, string? tenantId, CancellationToken token);

    /// <summary>
    ///     GH-7094. The application is stopping, and its long-running steps have ended: wait for the progress observers to
    ///     hear how, for up to 5 seconds or <see cref="DurabilitySettings.DrainTimeout" />, whichever is shorter
    /// </summary>
    Task DrainProgressReportsAsync();
}

/// <summary>
///     One slot of an actor topology, set on the companion local queue endpoint of a global partitioned slot
/// </summary>
internal interface IActorSlot
{
    /// <summary>This node now owns the slot. Idempotent: a back pressure resume calls it again</summary>
    ValueTask AcquiredAsync(IWolverineRuntime runtime);

    /// <summary>This node is giving the slot up: stop the slot's background work before the companion queue drains</summary>
    ValueTask ReleasingAsync(IWolverineRuntime runtime);

    /// <summary>The companion queue drained: forget the slot's actors</summary>
    ValueTask ReleasedAsync(IWolverineRuntime runtime);

    /// <summary>
    ///     GH-7105. This node may have lost the slot and does not know yet. It recovers nothing for the slot meanwhile: the rows
    ///     may be waiting for the slot's new owner
    /// </summary>
    bool IsOutOfTouch { get; }

    /// <summary>The execution block of the companion queue: one mailbox per actor</summary>
    IBlock<Envelope> BuildMailbox(int boundedCapacity, Func<Envelope, CancellationToken, Task> execute,
        IHandlerPipeline pipeline);
}

/// <summary>
///     The in-memory copy of one actor, set on the envelope of each message that runs through the actor's mailbox
/// </summary>
internal interface IActorActivation
{
    string ActorUri { get; }

    /// <summary>Take out the copy kept in memory, if any</summary>
    Saga? Take();

    bool TryTakeEventSourced([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Saga? saga, out long version);

    bool RetainEventSourced(Saga saga, long version);

    void Evict();

    /// <summary>
    ///     GH-6454. Whether the message running now ran a long-running step that the application stopping or a handover
    ///     interrupted. Such a message is never completed, however its handler returned: it is handed to the slot's next
    ///     owner without counting an attempt. Decided once, so a step that got past its commit is never held afterwards
    /// </summary>
    bool HoldsInterruptedStep();

    /// <summary>
    ///     GH-7105. Whether the message running now failed while this node did not know whether it still owns the actor's slot.
    ///     Its failure, a version conflict most of all, then says nothing about the message: it is neither retried here nor
    ///     put through the error policies, but waits with the actor's other messages (<see cref="PutBack" />)
    /// </summary>
    bool FailedOutOfTouch(Exception exception);

    /// <summary>
    ///     GH-7105. Put the message running now back in front of the actor's mailbox. False when the actor is gone from memory
    /// </summary>
    bool PutBack(Envelope envelope);
}

/// <summary>
///     GH-6939. Why an actor's node refused an ask without running it, and what to tell the caller
/// </summary>
internal sealed record ActorAskRefusalNotice(string Reason, string Message);

/// <summary>
///     Called by the generated handler code of actor types. Not meant for application code.
/// </summary>
public static class ActorMemory
{
    /// <summary>
    ///     The copy of the actor that its slot keeps in memory, taken out for this one message, or null when the slot
    ///     has none (the actor is not loaded yet, the last message for it failed, or the message did not come through
    ///     the actor's mailbox at all). Taking it leaves nothing behind: the copy only goes back after the message
    ///     succeeded, so any failure evicts it and the retry loads the actor from storage.
    /// </summary>
    public static T? TakeInMemory<T>(MessageContext context) where T : Saga
    {
        return context.Envelope?.ActorActivation?.Take() as T;
    }
}

internal static class ActorStartup
{
    /// <summary>
    ///     Actor types need <c>opts.UseActors()</c> to place them on slots. Refuse them at startup when it was never
    ///     called
    /// </summary>
    public static IActorsRuntime? RefuseActorTypesWithoutActors(WolverineOptions options)
    {
        var names = options.HandlerGraph.Chains.OfType<Wolverine.Persistence.Sagas.SagaChain>()
            .Where(x => ActorTypes.IsActorType(x.SagaType))
            .Select(x => x.SagaType.FullNameInCode())
            .Distinct()
            .ToArray();

        if (names.Length == 0) return null;

        throw new InvalidActorException(
            $"Actor types were found ({string.Join(", ", names)}), but actors are not turned on. Call opts.UseActors(...) to configure the slots they are placed on.");
    }
}
