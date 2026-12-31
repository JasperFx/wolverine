using JasperFx;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Actors;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Wolverine;

public static class WolverineActorsExtensions
{
    /// <summary>
    ///     Turn on actors: <see cref="Actor" /> types kept in memory on exactly one node, placed on the slots of a
    ///     global partitioned topology that this call configures. Without this call an application gets no actor
    ///     topology, routes or tables, and any <see cref="Actor" /> type found by handler discovery fails startup.
    /// </summary>
    /// <example>
    /// <code>
    /// opts.UseActors(actors =>
    /// {
    ///     actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("actors", 8));
    ///     actors.MaxConcurrentActorsPerSlot = 50;
    /// });
    /// </code>
    /// </example>
    public static WolverineOptions UseActors(this WolverineOptions options, Action<ActorOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configure);

        if (options.Actors is not ActorsFeature feature)
        {
            feature = new ActorsFeature(new ActorOptions(options));
            options.Actors = feature;

            // The registry and reminder tables in the main message store
            options.Durability.EnableActors = true;

            options.Services.AddSingleton<IActorRegistry, ActorRegistry>();

            // The generated handler code of actor types calls into this assembly
            options.CodeGeneration.ReferenceAssembly(typeof(ActorExecution).Assembly);

            // GH-6259. An actor handler can take an ActorStep for a long-running step
            options.CodeGeneration.Sources.Add(new ActorStepVariableSource());

            // GH-6256. Runs IActorRegistry's stop and passivate controls inside the actor's own mailbox
            options.Discovery.IncludeType(typeof(ActorControlHandler));

            // GH-6337. Asking the node that owns an actor's slot for its step progress
            options.RegisterMessageType(typeof(QueryActorProgress));
            options.RegisterMessageType(typeof(ActorProgressReport));

            // GH-6942. Asking the other nodes for their deepest mailboxes
            options.RegisterMessageType(typeof(QueryDeepestActorMailboxes));
            options.RegisterMessageType(typeof(DeepestActorMailboxes));

            // GH-6405. Pausing or resuming an actor on the node that owns its slot, acknowledged
            options.RegisterMessageType(typeof(ApplyActorPause));
            options.RegisterMessageType(typeof(ActorPauseApplied));

            // GH-7125. Asking the other nodes to finish writing a parking before a resume is refused
            options.RegisterMessageType(typeof(AwaitActorParking));
            options.RegisterMessageType(typeof(ActorParkingAwaited));

            // GH-6412. Cancelling a step and purging a tenant on the other nodes, acknowledged
            options.RegisterMessageType(typeof(ApplyActorStepCancel));
            options.RegisterMessageType(typeof(ActorStepCancelApplied));
            options.RegisterMessageType(typeof(ApplyActorTenantPurge));
            options.RegisterMessageType(typeof(ActorTenantPurgeApplied));

            // Ahead of every other route source: a message for an actor goes to its slot and nowhere else
            options.InternalRouteSources.Insert(0, new ActorRouteSource());
        }

        configure(feature.Options);
        return options;
    }

    /// <summary>
    ///     The actor configuration of these options, or null when actors are not turned on
    /// </summary>
    internal static ActorOptions? ActorOptions(this WolverineOptions options) => (options.Actors as ActorsFeature)?.Options;

    /// <summary>
    ///     The actor runtime of a started host, or null when actors are not turned on
    /// </summary>
    internal static ActorRuntime? ActorRuntime(this WolverineRuntime runtime) => runtime.Actors as ActorRuntime;
}

/// <summary>
///     What core Wolverine reaches the actor runtime through
/// </summary>
internal sealed class ActorsFeature : IActorsFeature
{
    public ActorsFeature(ActorOptions options)
    {
        Options = options;
        Lifecycles = new ActorLifecycles(options.Parent);
    }

    public ActorOptions Options { get; }

    public IActorsRuntime Build(WolverineRuntime runtime, IServiceContainer container)
    {
        // GH-7106. Before anything is read or written, and before the startup check of the JSON metadata
        ActorsJsonContext.AppendTo(runtime.Options);
        return ActorRuntime.Build(runtime, container, Options);
    }

    public bool RunsLongRunningStep(HandlerChain chain) => ActorStep.IsRunBy(chain);

    public Frame RetainFrame(Variable actor) => new RetainActorFrame(actor);

    public Frame FlushRemindersFrame(Variable actor, bool isNew) => new FlushActorRemindersFrame(actor, isNew);

    public Frame EnterEventSourcedFrame(Type actorType, Variable actorId) =>
        new EnterEventSourcedActorFrame(actorType, actorId);

    public Frame RetainEventSourcedFrame(Type actorType, Variable stream, Variable actor, Variable actorId) =>
        EventSourcedActorFrame.Retain(actorType, stream, actor, actorId);

    public Frame FlushEventSourcedRemindersFrame(Type actorType, Variable stream, Variable actor, Variable actorId,
        bool isNew) => EventSourcedActorFrame.Flush(actorType, stream, actor, actorId, isNew);

    /// <summary>
    ///     GH-6957. The <c>OnActivated</c> and <c>OnPassivating</c> methods of the actor types, and their generated code
    /// </summary>
    public ActorLifecycles Lifecycles { get; }

    // Only for an actor type with a lifecycle method, so every other actor type's generated code is what it was
    public Frame? ActivationFrame(Type actorType, Variable actor) =>
        Lifecycles.For(actorType) == null ? null : new ActivateActorFrame(actor);

    public IEnumerable<JasperFx.CodeGeneration.ICodeFile> LifecycleCodeFiles() => Lifecycles.CodeFiles();
}
