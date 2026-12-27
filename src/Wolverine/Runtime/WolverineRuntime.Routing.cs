using ImTools;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Wolverine.Configuration;
using Wolverine.Configuration.Capabilities;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.RemoteInvocation;
using Wolverine.Runtime.Routing;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Wolverine.Transports.Sending;

namespace Wolverine.Runtime;

#region sample_imessageroutesource
public interface IMessageRouteSource
{
    /// <summary>
    /// Given a message type, what message routes if any can this source find?
    /// </summary>
    /// <param name="messageType"></param>
    /// <param name="runtime"></param>
    /// <returns></returns>
    IEnumerable<IMessageRoute> FindRoutes(Type messageType, IWolverineRuntime runtime);
    
    /// <summary>
    /// If this route source finds matching routes, should Wolverine continue
    /// to add more routes from the subsequent routing sources?
    /// </summary>
    bool IsAdditive { get; }

    /// <summary>
    /// Diagnostic description of this route source for routing explanations, the
    /// describe-routing CLI, and service capabilities. The default implementation reports the
    /// type name and IsAdditive with no description; built-in and extension sources should
    /// override to supply a meaningful, AI-readable explanation (and any conventions consulted).
    /// </summary>
    RouteSourceDescriptor Describe(IWolverineRuntime runtime) => new()
    {
        Name = GetType().Name,
        Description = string.Empty,
        IsAdditive = IsAdditive
    };
}

#endregion

/// <summary>
/// Optional interface for an <see cref="IMessageRouteSource"/> whose routes should be combined with whatever
/// the rest of the route source chain finds, as if this source had not matched at all. Normally a terminating
/// source (explicit publishing rules, local routing, the stub transport) ends the chain as soon as ANY routes
/// have been found, including routes from an earlier additive source, so an additive custom source quietly
/// switches off every terminating source after it. The routes of a pass-through source do not count toward
/// that check: later sources still run and decide whether to route the message exactly as they would without
/// it. See GH-4930.
/// </summary>
public interface IPassThroughMessageRouteSource : IMessageRouteSource
{
    /// <summary>
    /// When true, the routes this source finds do not stop later route sources from routing the message
    /// </summary>
    bool IsPassThrough { get; }
}

/// <summary>
/// Optional interface for IMessageRouteSource implementations to expose their
/// target endpoints, enabling endpoint policies (like UseDurableOutboxOnAllSendingEndpoints)
/// to discover and configure them.
/// </summary>
public interface IEndpointSource
{
    IEnumerable<Endpoint> ActiveEndpoints();
}

internal class AgentMessages : IMessageRouteSource
{
    public IEnumerable<IMessageRoute> FindRoutes(Type messageType, IWolverineRuntime runtime)
    {
        if (messageType.CanBeCastTo<IAgentCommand>())
        {
            var queue = runtime.Endpoints.AgentForLocalQueue(TransportConstants.Agents);
            yield return MessageRoute.For(messageType, queue.Endpoint, runtime);
        }
    }

    public bool IsAdditive => false;

    public RouteSourceDescriptor Describe(IWolverineRuntime runtime) => new()
    {
        Name = "AgentCommands",
        Description = "Routes Wolverine agent command messages (types implementing IAgentCommand) to the internal agent local queue. Terminating: nothing else routes an agent command.",
        IsAdditive = IsAdditive
    };
}

internal class ExplicitRouting : IMessageRouteSource
{
    public IEnumerable<IMessageRoute> FindRoutes(Type messageType, IWolverineRuntime runtime)
    {
        var explicitRoutes = runtime
            .Options
            .Transports
            .AllEndpoints()
            .Where(x => x.ShouldSendMessage(messageType))
            .Select(x => MessageRoute.For(messageType, x, runtime));

        foreach (var explicitRoute in explicitRoutes)
        {
            yield return explicitRoute;
        }

        // GH-5046. Under ServerlessWithOutbox the local queues are gone, so an explicit rule to one routes to the
        // durability pass inbox instead
        if (runtime is WolverineRuntime { PassInbox: { } passInbox })
        {
            foreach (var inboxRoute in passInbox.ExplicitRoutesFor(messageType))
            {
                yield return inboxRoute;
            }
        }

        var partitioning = runtime.Options.MessagePartitioning;
        var routedToBatch = false;
        foreach (var topology in partitioning.AllTopologies)
        {
            // GH-5916. A message type that more than one topology publishes goes only through the topologies that
            // declare one of its handler types, so each handler runs once
            if (!topology.TryMatch(messageType, runtime, out var route)) continue;
            if (!partitioning.HandlerScopes.RoutesThrough(topology, messageType, runtime.Options.HandlerGraph)) continue;

            yield return route!;

            // GH-5917. This route is terminating, so local routing never sends the message to its batch's queue,
            // and the slot only runs the message's handler. Send the batch its own copy, as local routing does
            if (!routedToBatch && topology is Partitioning.LocalPartitionedMessageTopology &&
                batchRouteBesideHandlers(messageType, runtime) is { } batchRoute)
            {
                routedToBatch = true;
                yield return batchRoute;
            }
        }
    }

    /// <summary>
    /// GH-5917. The route to the <c>BatchMessagesOf&lt;T&gt;()</c> batch's queue of a message type that has handler
    /// chains of its own as well, or null. A message type with a batch and no handler chain needs nothing here: the
    /// slot it is routed to puts it into the batch itself. The assembled batches still go back to the topology's slots
    /// by group id (GH-3867)
    /// </summary>
    private static IMessageRoute? batchRouteBesideHandlers(Type messageType, IWolverineRuntime runtime)
    {
        var handlers = runtime.Options.HandlerGraph;
        if (handlers.BatchFor(messageType) is not { LocalExecutionQueueName: { } queueName }) return null;
        if (handlers.GroupFor(messageType) is not { Chains.Count: > 0 }) return null;

        var queue = runtime.Options.Transports.GetOrCreate<LocalTransport>().QueueFor(queueName);
        return MessageRoute.For(messageType, queue, runtime);
    }

    public bool IsAdditive => false;

    public RouteSourceDescriptor Describe(IWolverineRuntime runtime) => new()
    {
        Name = "ExplicitRouting",
        Description = "Routes to endpoints with explicit publishing rules (PublishMessage/PublishAllMessages/To...) that match this message type, plus any sharded or globally-partitioned message topologies. Terminating: when an explicit rule matches, conventional and local routing are skipped.",
        IsAdditive = IsAdditive
    };
}

internal class LocalRouting : IMessageRouteSource
{
    public IEnumerable<IMessageRoute> FindRoutes(Type messageType, IWolverineRuntime runtime)
    {
        // GH-5046. Under ServerlessWithOutbox there are no local queues, and a locally handled message goes to the
        // durability pass inbox instead
        if (runtime is WolverineRuntime { PassInbox: { } passInbox })
        {
            return passInbox.ConventionalRoutesFor(messageType);
        }

        var options = runtime.Options;
        if (options.LocalRoutingConventionDisabled) return Array.Empty<IMessageRoute>();
        
        if (options.HandlerGraph.CanHandle(messageType))
        {
            var endpoints = options.LocalRouting.DiscoverSenders(messageType, runtime).ToList();

            // GH-5138. The batch is a member of the element type's handler group, next to its handler chains,
            // on a local queue of its own. Route the element type to that queue as well.
            var batchEndpoint = FindSeparatedBatchEndpoint(messageType, options);
            if (batchEndpoint != null && endpoints.All(e => !Equals(e.Uri, batchEndpoint.Uri)))
            {
                endpoints.Add(batchEndpoint);
            }

            return endpoints.Select(e => MessageRoute.For(messageType, e, runtime));
        }

        // GH-5138. An element type with a batch and no handler chain of its own routes to the batch's queue
        var batching = options.HandlerGraph.BatchFor(messageType);
        if (batching == null)
        {
            return [];
        }

        var endpoint = options.Transports.GetOrCreate<LocalTransport>()
            .QueueFor(batching.LocalExecutionQueueName!);

        return [MessageRoute.For(messageType, endpoint, runtime)];

    }

    /// <summary>
    /// An element type that has a direct
    /// handler may ALSO have a <c>BatchMessagesOf&lt;T&gt;()</c> batch handler living on its own
    /// dedicated local queue. Returns that batch queue endpoint (if any) so the element type can be
    /// fanned out to it in addition to the direct handler's queue. Returns null when the element
    /// type has no batch definition.
    /// </summary>
    private static LocalQueue? FindSeparatedBatchEndpoint(Type messageType, WolverineOptions options)
    {
        var batchDefinition = options.HandlerGraph.BatchFor(messageType);
        if (batchDefinition?.LocalExecutionQueueName is { } batchQueueName)
        {
            return options.Transports.GetOrCreate<LocalTransport>().QueueFor(batchQueueName);
        }

        return null;
    }

    public bool IsAdditive { get; set; }

    public RouteSourceDescriptor Describe(IWolverineRuntime runtime) => new()
    {
        Name = "LocalRouting",
        Description = "Routes a message to a local in-process queue when the application has a handler for it (or a registered message batch). This is how commands handled in the same process are dispatched. Disabled by LocalRoutingConventionDisabled.",
        IsAdditive = IsAdditive
    };
}

internal class MessageRoutingConventions : IMessageRouteSource
{
    public IEnumerable<IMessageRoute> FindRoutes(Type messageType, IWolverineRuntime runtime)
    {
        return runtime.Options.RoutingConventions.SelectMany(x => x.DiscoverSenders(messageType, runtime))
            .Select(e => MessageRoute.For(messageType, e, runtime));
    }

    public bool IsAdditive => true;

    public RouteSourceDescriptor Describe(IWolverineRuntime runtime) => new()
    {
        Name = "ConventionalRouting",
        Description = "Routes via registered message routing conventions — including broker conventions (e.g. RabbitMQ/Kafka topic-or-queue-per-message-type) configured with UseConventionalRouting. Additive: convention routes are combined with any others.",
        IsAdditive = IsAdditive,
        Conventions = runtime.Options.RoutingConventions.Select(x => x.Describe(runtime)).ToArray()
    };
}

public partial class WolverineRuntime
{
    private ImHashMap<Type, IMessageRouter> _messageTypeRouting = ImHashMap<Type, IMessageRouter>.Empty;

    // GH-6528. Bumped by every clear, so a router RoutingFor() built from the routing before a clear is never cached
    // after it
    private long _routingGeneration;

    // RoutingFor is the per-message-type router-resolution entry point. Pre-populated at startup by
    // PrepopulateRoutingCache for every discovered message type, so the steady-state hot path is a pure
    // lookup; the miss path below is for a type nothing discovered.
    //
    // GH-4848. The miss path used to close MessageRouter<T> / EmptyMessageRouter<T> over the message type
    // reflectively. That is a generic close at runtime, and in a native image it had to be rooted per
    // message type by `codegen write` (GH-4287), hand-constructed for the framework's own internal messages
    // (GH-4287, GH-4825), could not be rooted at all for a VALUE TYPE -- a handler returning Guid died here
    // at startup -- and needed a typeof token for an interface. The routers only ever used T for typeof(T),
    // so they take the Type as an argument now and there is no close to root, no factory table to keep in
    // step, and no suppression to justify.
    public IMessageRouter RoutingFor(Type messageType)
    {
        if (messageType == typeof(object))
        {
            throw new ArgumentOutOfRangeException(nameof(messageType),
                "System.Object has been erroneously passed in as the message type");
        }

        if (_messageTypeRouting.TryFind(messageType, out var raw))
        {
            return raw;
        }

        var generation = Interlocked.Read(ref _routingGeneration);
        var routes = findRoutes(messageType);

        IMessageRouter router = routes.Count != 0
            ? new MessageRouter(this, messageType, routes)
            : new EmptyMessageRouter(this, messageType);

        // Skip framework-internal types (IAgentCommand, INotToBeRouted, IInternalMessage,
        // and types from assemblies marked [ExcludeFromServiceCapabilities]) so they
        // never reach observers like CritterWatch. See GH-2520.
        //
        // Also skip the observer call during "description" mode. WolverineSystemPart.
        // FindResources() walks every discovered message type through RoutingFor to
        // surface IStatefulResource instances for transports; while that pass runs,
        // WithinDescription is true and MessageRoute is allowed to take a null Sender
        // and a null Serializer (the endpoint may not have a DefaultSerializer assigned
        // until transports finish initializing). Routes in that degraded state are not
        // safe to hand to observers — calling MessageRoute.Describe() on them NREs on
        // Serializer.ContentType, killing the host at resource-setup-on-startup.
        // Observers re-fire from the real RoutingFor calls once the runtime is live,
        // so suppressing during description loses no signal. See GH-3088.
        if (!messageType.IsSystemMessageType() && !WolverineSystemPart.WithinDescription)
        {
            Observer.MessageRouted(messageType, router);
        }

        // Never cache routes built during "description" mode. While
        // WolverineSystemPart.WithinDescription is true, MessageRoute is allowed to take a
        // null Sender (the endpoint's sending agent may not be built yet — e.g. during
        // FindResources()/resource-setup-on-startup, before transports start). Caching such a
        // route would let a null Sender escape onto the runtime hot path and NRE inside
        // CreateForSending (the Envelope ctor dereferences agent.Endpoint). Routes requested
        // during description are display-only and ephemeral; the real cache is populated later
        // with live agents. See GH-2897.
        if (!WolverineSystemPart.WithinDescription)
        {
            cacheRouter(messageType, router, generation);
        }

        return router;
    }

    private List<IMessageRoute> findRoutes(Type messageType)
    {
        var routes = new List<IMessageRoute>();

        // GH-4930: routes from a pass-through source never end the chain, so only the others are counted
        var blocking = 0;
        foreach (var source in Options.RouteSources())
        {
            var found = source.FindRoutes(messageType, this).ToList();
            routes.AddRange(found);

            if (!source.IsPassThrough())
            {
                blocking += found.Count;
            }

            if (blocking != 0 && !source.IsAdditive) break;
        }

        return routes;
    }

    public RoutingExplanation ExplainRoutingFor(Type messageType)
    {
        var explanation = new RoutingExplanation
        {
            MessageType = messageType.FullNameInCode(),
            IsSystemMessageType = messageType.IsSystemMessageType(),
            LocalRoutingConventionDisabled = Options.LocalRoutingConventionDisabled
        };

        // Mirror findRoutes() exactly so the explanation matches real routing behavior: routes
        // accumulate across sources, and a non-additive (terminating) source short-circuits the
        // chain once the accumulated set is non-empty — even if that source itself produced none.
        // Routes from a pass-through source (GH-4930) are left out of that check.
        var accumulated = new List<IMessageRoute>();
        var blocking = 0;
        var terminated = false;
        string? terminatingSourceName = null;

        foreach (var source in Options.RouteSources())
        {
            var step = new RouteSourceStep { Source = source.Describe(this) };
            step.Source.IsPassThrough = source.IsPassThrough();

            if (terminated)
            {
                step.SkipReason =
                    $"not consulted — terminating source '{terminatingSourceName}' had already produced routes";
                explanation.Steps.Add(step);
                continue;
            }

            var produced = source.FindRoutes(messageType, this).ToList();
            step.Produced = produced.Select(x => x.Describe()).ToList();
            explanation.Steps.Add(step);

            accumulated.AddRange(produced);

            if (!source.IsPassThrough())
            {
                blocking += produced.Count;
            }

            if (blocking != 0 && !source.IsAdditive)
            {
                terminated = true;
                terminatingSourceName = step.Source.Name;
            }
        }

        // The authoritative final route set (with any de-duplication applied) is whatever
        // RoutingFor produces and caches.
        explanation.FinalRoutes = RoutingFor(messageType).Routes.Select(x => x.Describe()).ToList();

        return explanation;
    }

    /// <summary>
    /// Pre-populate the per-message-type router cache with the supplied message
    /// types. Called from <see cref="WolverineRuntime.HostService.StartAsync"/>
    /// after the handler graph has compiled and the route sources are wired up,
    /// so the per-message <see cref="RoutingFor"/> hot path never pays the
    /// first-occurrence router construction. Until GH-4848 that construction was a
    /// reflective generic close, and this warm-up was also where a native image
    /// found out about any message type nothing had rooted; the routers take the
    /// <see cref="Type"/> directly now, so it is a plain constructor call for
    /// every type. Closes the AOT story for the per-message router resolution
    /// from AOT pillar issue #2769.
    /// </summary>
    /// <remarks>
    /// Tolerates duplicates and the typeof(object) sentinel; <see cref="RoutingFor"/>
    /// itself filters those. <see cref="System.IsSystemMessageType"/>-flagged types
    /// are still visited so framework-internal routers get cached too — the
    /// cache lookup is the same dictionary either way.
    /// </remarks>
    /// <param name="messageTypes">Message types to resolve and cache.</param>
    internal void PrepopulateRoutingCache(IEnumerable<Type>? messageTypes)
    {
        if (messageTypes == null) return;

        foreach (var messageType in messageTypes)
        {
            if (messageType == null) continue;
            if (messageType == typeof(object)) continue;
            if (_messageTypeRouting.TryFind(messageType, out _)) continue;

            // RoutingFor populates _messageTypeRouting as a side effect of the
            // cache-miss path. Just drop the result.
            _ = RoutingFor(messageType);
        }
    }

    /// <summary>
    ///     GH-5046. Only under <see cref="DurabilityMode.ServerlessWithOutbox" />, once started: where the messages
    ///     this application handles itself, and the scheduled sends a transport cannot schedule natively, are
    ///     written for the durability pass. Null in every other mode
    /// </summary>
    internal DurabilityPassInbox? PassInbox { get; private set; }

    internal ISendingAgent? DetermineLocalSendingAgent(Type messageType)
    {
        if (Options.LocalRouting.Assignments.TryGetValue(messageType, out var endpoint))
        {
            return endpoint.Agent;
        }

        return null;
    }

    // GH-6528. CAS, so concurrent first routes of different message types never lose each other's routers, and a
    // clear that ran while this router was being built is never undone by caching it afterward
    private void cacheRouter(Type messageType, IMessageRouter router, long generation)
    {
        while (true)
        {
            var current = Volatile.Read(ref _messageTypeRouting);
            if (Interlocked.Read(ref _routingGeneration) != generation) return;

            var next = current.AddOrUpdate(messageType, router);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _messageTypeRouting, next, current), current)) return;
        }
    }

    private void clearAllRouting()
    {
        // The generation first, so a RoutingFor() that read it before this clear cannot cache after it
        Interlocked.Increment(ref _routingGeneration);
        Interlocked.Exchange(ref _messageTypeRouting, ImHashMap<Type, IMessageRouter>.Empty);
    }

    internal void ClearRoutingFor(Type messageType)
    {
        Interlocked.Increment(ref _routingGeneration);

        while (true)
        {
            var current = Volatile.Read(ref _messageTypeRouting);
            var next = current.Without(messageType);
            if (ReferenceEquals(next, current)) return;
            if (ReferenceEquals(Interlocked.CompareExchange(ref _messageTypeRouting, next, current), current)) return;
        }
    }
}

internal static class MessageRouteSourceExtensions
{
    internal static bool IsPassThrough(this IMessageRouteSource source)
    {
        return source is IPassThroughMessageRouteSource { IsPassThrough: true };
    }
}
