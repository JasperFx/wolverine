using ImTools;
using JasperFx;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Wolverine.ErrorHandling;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Actors;

/// <summary>
///     GH-6255. The actor types of an application and the slots they are placed on. Built once at startup, after the
///     handler graph, and only when actors are turned on with <c>opts.UseActors(...)</c>.
/// </summary>
internal sealed class ActorRuntime
{
    private readonly ActorType[] _types;
    private ImHashMap<Type, ActorType> _byType = ImHashMap<Type, ActorType>.Empty;
    private ImHashMap<Type, ActorType[]> _byMessageType = ImHashMap<Type, ActorType[]>.Empty;
    private readonly Dictionary<string, ActorType> _byAlias = new();

    private ActorRuntime(WolverineRuntime runtime, ActorOptions options, ActorType[] types)
    {
        Runtime = runtime;
        Options = options;
        _types = types;

        foreach (var type in types)
        {
            _byType = _byType.AddOrUpdate(type.Type, type);
            _byAlias[type.Alias] = type;

            foreach (var messageType in type.MessageTypes)
            {
                var existing = _byMessageType.TryFind(messageType, out var found) ? found : [];
                _byMessageType = _byMessageType.AddOrUpdate(messageType, [..existing, type]);
            }
        }
    }

    public WolverineRuntime Runtime { get; }
    public ActorOptions Options { get; }

    public IReadOnlyList<ActorType> Types => _types;

    public IEnumerable<ActorTopology> Topologies => Options.AllTopologies();

    public ActorType? TypeFor(Type actorType) => _byType.TryFind(actorType, out var type) ? type : null;

    public ActorType? TypeForAlias(string alias) => _byAlias.TryGetValue(alias, out var type) ? type : null;

    public ActorType[] TypesHandling(Type messageType) =>
        _byMessageType.TryFind(messageType, out var types) ? types : [];

    public IEnumerable<ActorSlot> AllSlots() => Topologies.SelectMany(x => x.Slots);

    /// <summary>
    ///     Find the actor types among the handlers, and refuse anything that cannot run as an actor. Null when the
    ///     application does not use actors.
    /// </summary>
    public static ActorRuntime? Build(WolverineRuntime runtime, IServiceContainer container)
    {
        var options = runtime.Options;
        var actorChains = options.HandlerGraph.Chains.OfType<SagaChain>()
            .Where(x => x.SagaType.CanBeCastTo<Actor>())
            .ToArray();

        if (options.Actors == null)
        {
            if (actorChains.Length == 0) return null;

            var names = actorChains.Select(x => x.SagaType.FullNameInCode()).Distinct().Join(", ");
            throw new InvalidActorException(
                $"Actor types were found ({names}), but actors are not turned on. Call opts.{nameof(WolverineOptions.UseActors)}(...) to configure the slots they are placed on.");
        }

        var actorOptions = options.Actors;

        if (options.Durability.Mode is DurabilityMode.MediatorOnly or DurabilityMode.Serverless
            or DurabilityMode.ServerlessWithOutbox && !options.LightweightMode)
        {
            throw new InvalidActorException(
                $"Actors are placed on global partitioned slots owned by exclusive listener agents, and Durability.Mode {options.Durability.Mode} runs none. Run this host in Solo or Balanced mode, or remove opts.{nameof(WolverineOptions.UseActors)}()");
        }

        var topology = actorOptions.Topology ?? throw new InvalidActorException(
            $"opts.{nameof(WolverineOptions.UseActors)}() needs a global partitioned topology for its slots, such as actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues(\"actors\", 8))");

        var types = new Dictionary<Type, ActorType>();
        foreach (var chain in actorChains)
        {
            if (!types.TryGetValue(chain.SagaType, out var type))
            {
                type = new ActorType(chain.SagaType, topology);
                types[chain.SagaType] = type;

                assertStorageCanHoldActors(options, container, chain);
                assertNoIdNotProvided(chain.SagaType);
            }

            // One chain per message type: the actor's slot runs every handler of a message it receives
            var others = options.HandlerGraph.ChainsFor(chain.MessageType).Where(x => !ReferenceEquals(x, chain)).ToArray();
            if (others.Length != 0)
            {
                throw new InvalidActorException(
                    $"Message type {chain.MessageType.FullNameInCode()} is handled by actor type {chain.SagaType.FullNameInCode()} and by {others.Select(x => x.Description).Join(", ")}. A message for an actor runs in the actor's mailbox on the node that owns the actor, so it cannot also be handled anywhere else. Use a separate message type.");
            }

            type.RegisterMessage(chain.MessageType, chain.SagaIdMember);

            // The actor topology routes exactly the message types its actors handle
            topology.Global.Message(chain.MessageType);

            // GH-6255 / C2. A stale copy fails the version check. The copy is evicted with the failure, so one immediate
            // retry loads the actor from storage and normally succeeds; anything after that is the application's own
            // error handling
            chain.OnException<ConcurrencyException>().RetryOnce();
        }

        var duplicates = types.Values.GroupBy(x => x.Alias).Where(x => x.Count() > 1).ToArray();
        if (duplicates.Length != 0)
        {
            var group = duplicates[0];
            throw new InvalidActorException(
                $"Actor types {group.Select(x => x.Type.FullNameInCode()).Join(", ")} share the alias '{group.Key}'. Give each one its own name with [Actor(\"...\")]");
        }

        if (types.Count != 0)
        {
            topology.Global.AssertValidity();
        }

        return new ActorRuntime(runtime, actorOptions, types.Values.ToArray());
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Actor types come from handler discovery, which roots them.")]
    private static void assertNoIdNotProvided(Type actorType)
    {
        if (actorType.GetMethods().Any(x => x.Name is SagaChain.IdNotProvided or SagaChain.IdNotProvided + "Async"))
        {
            throw new InvalidActorException(
                $"Actor type {actorType.FullNameInCode()} declares {SagaChain.IdNotProvided}(), but a message for an actor must say which actor it is for: it is routed to that actor's slot by its id");
        }
    }

    private static void assertStorageCanHoldActors(WolverineOptions options, IServiceContainer container, SagaChain chain)
    {
        var provider = options.CodeGeneration.GetPersistenceProviders(chain, container);
        var reason = provider is IActorPersistenceSupport support
            ? support.WhyActorIsNotSupported(chain.SagaType, container)
            : $"its saga storage ({provider.GetType().FullNameInCode()}) has no optimistic concurrency check that Wolverine can rely on to fence a stale copy of an actor";

        if (reason != null)
        {
            throw new InvalidActorException($"Actor type {chain.SagaType.FullNameInCode()} cannot be used: {reason}");
        }
    }
}
