using System.Text;
using System.Diagnostics.CodeAnalysis;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Configuration.Capabilities;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.Handlers;
using Wolverine.Runtime.Routing;
using Wolverine.Util;

namespace Wolverine.Transports.Local;

internal class LocalTransport : TransportBase<LocalQueue>, ILocalMessageRoutingConvention
{
    private readonly List<IDelayedEndpointConfiguration> _delayedConfigurations = new();
    private readonly Cache<string, LocalQueue> _queues;

    private Action<Type, IListenerConfiguration> _customization = (_, _) => { };
    private Func<Type, string> _determineName = t => t.ToMessageTypeName().Replace('+', '.').Replace("[", "").Replace("]", "");
    private bool _queuesNamedByHandlerType;


    public LocalTransport() : base(TransportConstants.Local, "Local (In Memory)", ["local"])
    {
        _queues = new Cache<string, LocalQueue>(name => new LocalQueue(name));

        _queues.FillDefault(TransportConstants.Default);
        _queues.FillDefault(TransportConstants.Replies);

        var scheduledQueue = _queues[TransportConstants.Scheduled];
        scheduledQueue.Mode = EndpointMode.Durable;
        scheduledQueue.Role = EndpointRole.System;

        var durableQueue = _queues[TransportConstants.Durable];
        durableQueue.Mode = EndpointMode.Durable;
        durableQueue.Role = EndpointRole.System;

        var agentQueue = _queues[TransportConstants.Agents];
        agentQueue.TelemetryEnabled = false;
        agentQueue.Subscriptions.Add(new Subscription
            { Scope = RoutingScope.Implements, BaseType = typeof(IAgentCommand) });
        agentQueue.MaxDegreeOfParallelism = 20;
        agentQueue.Role = EndpointRole.System;
        agentQueue.Mode = EndpointMode.BufferedInMemory;
    }
    
    public override bool TryBuildBrokerUsage(out BrokerDescription description)
    {
        description = default!;
        return false;
    }

    public Dictionary<Type, LocalQueue> Assignments { get; } = new();

    /// <summary>
    ///     Override the type to local queue naming. By default this is the MessageTypeName
    ///     to lower case invariant
    /// </summary>
    /// <param name="determineName"></param>
    /// <returns></returns>
    /// <exception cref="ArgumentNullException"></exception>
    public ILocalMessageRoutingConvention Named(Func<Type, string> determineName)
    {
        _determineName = determineName ?? throw new ArgumentNullException(nameof(determineName));
        return this;
    }

    /// <summary>
    ///     Customize the endpoints
    /// </summary>
    /// <param name="customization"></param>
    /// <returns></returns>
    /// <exception cref="ArgumentNullException"></exception>
    public ILocalMessageRoutingConvention CustomizeQueues(Action<Type, IListenerConfiguration> customization)
    {
        _customization = customization ?? throw new ArgumentNullException(nameof(customization));
        return this;
    }

    /// <summary>
    ///     GH-5518. Name the local queue of every handler chain that is not sticky for its handler type,
    ///     even when the message type has only one handler type. Off by default
    /// </summary>
    /// <returns></returns>
    public ILocalMessageRoutingConvention NameQueuesByHandlerType()
    {
        _queuesNamedByHandlerType = true;
        return this;
    }

    /// <summary>
    ///     The name of the local queue of a handler type: its full name, lower case. Used for each handler type
    ///     of a message type with several handler types, and for every handler type that is not sticky with
    ///     <see cref="NameQueuesByHandlerType"/>
    /// </summary>
    /// <summary>
    /// GH-5136 / GH-5754. The name of the local queue for one handler type of a message type with several. A
    /// non-generic handler type keeps its lower cased full name, which durable inboxes persist. A generic one
    /// spells its type arguments out in characters a local:// Uri host accepts: <c>Relay&lt;Ping&gt;</c> becomes
    /// <c>relay-of-ping-end</c>, with "-and-" between arguments, so every closing of a generic type gets its own
    /// queue.
    /// </summary>
    internal static string QueueNameForHandlerType(Type handlerType)
    {
        var name = handlerType.FullNameInCode().ToLowerInvariant();
        return isUriSafeQueueName(name) ? name : sanitizeQueueName(name);
    }

    private static bool isUriSafeQueueName(string name)
    {
        foreach (var c in name)
        {
            if (!isUriSafeQueueCharacter(c)) return false;
        }

        return true;
    }

    private static bool isUriSafeQueueCharacter(char c)
        => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '-' or '_';

    private static string sanitizeQueueName(string name)
    {
        var builder = new StringBuilder(name.Length + 16);
        foreach (var c in name)
        {
            switch (c)
            {
                case '<':
                    builder.Append("-of-");
                    break;
                case '>':
                    builder.Append("-end");
                    break;
                case ',':
                    builder.Append("-and-");
                    break;
                case '[':
                    builder.Append("-array");
                    break;
                case '?':
                    builder.Append("-nullable");
                    break;
                case ']':
                case ' ':
                    break;
                default:
                    builder.Append(isUriSafeQueueCharacter(c) ? c : '-');
                    break;
            }
        }

        return builder.ToString();
    }

    public ILocalMessageRoutingConvention IsAdditive(bool additive)
    {
        
        return this;
    }

    protected override IEnumerable<LocalQueue> endpoints()
    {
        return _queues;
    }

    protected override LocalQueue findEndpointByUri(Uri uri)
    {
        var queueName = QueueName(uri);
        var settings = _queues[queueName];

        return settings;
    }

    public override Endpoint ReplyEndpoint()
    {
        return _queues[TransportConstants.Replies];
    }

    public IEnumerable<LocalQueue> AllQueues()
    {
        return _queues;
    }

    /// <summary>
    ///     Retrieves a local queue by name
    /// </summary>
    /// <param name="queueName"></param>
    /// <returns></returns>
    public LocalQueue QueueFor(string queueName)
    {
        return _queues[queueName.ToLowerInvariant()];
    }

    public static string QueueName(Uri uri)
    {
        if (uri == TransportConstants.LocalUri)
        {
            return TransportConstants.Default;
        }

        if (uri == TransportConstants.DurableLocalUri)
        {
            return TransportConstants.Durable;
        }

        if (uri.Scheme == TransportConstants.Local)
        {
            return uri.Host;
        }

        var lastSegment = uri.Segments.Skip(1).LastOrDefault();

        return lastSegment ?? TransportConstants.Default;
    }

    public static Uri AtQueue(Uri uri, string queueName)
    {
        if (queueName.IsEmpty())
        {
            return uri;
        }

        if (uri.Scheme == TransportConstants.Local && uri.Host != TransportConstants.Durable)
        {
            return new Uri("local://" + queueName);
        }

        return new Uri(uri, queueName);
    }

    internal LocalQueue FindQueueForMessageType(Type messageType)
    {
        if (Assignments.TryGetValue(messageType, out var queue))
        {
            return queue;
        }

        return FindOrCreateQueueForMessageTypeByConvention(messageType);
    }

    internal void DiscoverListeners(IWolverineRuntime runtime, IReadOnlyList<Type> handledMessageTypes)
    {
        if (!runtime.Options.LocalRoutingConventionDisabled)
        {
            foreach (var messageType in handledMessageTypes)
            {
                // GH-5136. The message type's own queue is for a chain that is not bound to an endpoint of
                // its own: the only chain of a message type with one handler type that is not sticky
                var group = runtime.Options.HandlerGraph.GroupFor(messageType);
                if (group != null && hasUnboundChain(group))
                {
                    if (_queuesNamedByHandlerType)
                    {
                        findOrCreateQueueForHandlerType(messageType, group);
                    }
                    else
                    {
                        FindOrCreateQueueForMessageTypeByConvention(messageType);
                    }
                }
            }
        }

        // Apply individual queue configuration
        foreach (var delayedConfiguration in _delayedConfigurations)
        {
            delayedConfiguration.Apply();
        }

        warnAboutMessageTypeQueuesNothingRoutesTo(runtime);
    }

    private static bool hasUnboundChain(MessageHandlerGroup group) => group.UnboundChains().Any(x => x.Handlers.Any());

    // GH-5137. LocalQueueFor<T>() or [LocalQueue] on a message type with several handler types configures a queue
    // that only drains envelopes persisted before the handler types were split: each handler type runs on a
    // queue of its own
    private void warnAboutMessageTypeQueuesNothingRoutesTo(IWolverineRuntime runtime)
    {
        foreach (var (messageType, queue) in Assignments)
        {
            var group = runtime.Options.HandlerGraph.GroupFor(messageType);
            if (group == null || group.Chains.Count == 0 || hasUnboundChain(group)) continue;

            runtime.Logger.LogWarning(
                "Local queue {Queue} is configured for message type {MessageType}, but that message type is handled by {HandlerTypes}, each on a local queue of its own, so nothing routes to {Queue}. Configure the handler types' queues instead",
                queue.Uri, messageType.FullNameInCode(), group.DescribeBindings(), queue.Uri);
        }
    }

    // GH-5518. With NameQueuesByHandlerType(), the message type's only chain runs on the queue named for its handler
    // type, the same queue it would get next to a second handler type. The chain itself stays unbound -- it still
    // runs wherever the message type is received -- so the broker routing conventions, which name a listener for
    // the handler type only when a chain is bound to an endpoint of its own, keep their message type names. And
    // envelopes persisted to the message type's queue before the opt-in still run on that chain when recovered.
    // [LocalQueue] on the message type still names the queue
    private LocalQueue findOrCreateQueueForHandlerType(Type messageType, MessageHandlerGroup group)
    {
        if (messageType.HasAttribute<LocalQueueAttribute>())
        {
            return FindOrCreateQueueForMessageTypeByConvention(messageType);
        }

        var chain = group.UnboundChains().First(x => x.Handlers.Any());
        return findOrCreateQueue(messageType, QueueNameForHandlerType(MessageHandlerGroup.HandlerTypeOf(chain)));
    }

    internal LocalQueue FindOrCreateQueueForMessageTypeByConvention(Type messageType)
    {
        var queueName = messageType.GetAttribute<LocalQueueAttribute>()?.QueueName ?? _determineName(messageType);

        return findOrCreateQueue(messageType, queueName);
    }

    private LocalQueue findOrCreateQueue(Type messageType, string queueName)
    {
        if (queueName.IsEmpty())
        {
            return _queues[TransportConstants.Default];
        }

        var queue = AllQueues().FirstOrDefault(x => x.EndpointName == queueName);

        if (queue == null)
        {
            queue = QueueFor(queueName);

            var listener = new ListenerConfiguration(queue);
            _customization(messageType, listener);

            listener.As<IDelayedEndpointConfiguration>().Apply();
        }

        // GH-6682: the Event Model may assign the queues on an unstarted host before a start assigns them again
        if (!queue.HandledMessageTypes.Contains(messageType)) queue.HandledMessageTypes.Add(messageType);

        Assignments[messageType] = queue;

        return queue;
    }

    internal IEnumerable<Endpoint> DiscoverSenders(Type messageType, IWolverineRuntime runtime)
    {
        var group = runtime.Options.HandlerGraph.GroupFor(messageType);
        
        // This only covers the default message type to local queue routing. GH-5137: when every chain of the
        // message type is bound to a queue of its own, the message type's queue -- created anyway by
        // LocalQueueFor<T>() or [LocalQueue] -- only drains what was persisted to it before the handler types
        // were split. Routing there too would relay a second copy to every handler type
        if (Assignments.TryGetValue(messageType, out var queue) && (group == null || hasUnboundChain(group)))
        {
            yield return queue;
        }
        
        // Now do "sticky" assignments too

        if (group == null)
        {
            yield break;
        }
        
        foreach (var endpoint in group.BoundChains().SelectMany(x => x.Endpoints))
        {
            // GH-4510. A sticky handler binding says "deliver this message type to this listener". It is NOT a
            // claim that anything can send to the endpoint, and conflating the two crashed host startup: an
            // Azure Service Bus subscription is receive-only -- you publish to its topic -- so building a
            // sending agent for it threw NotSupportedException out of PrepopulateRoutingCache, which runs for
            // every discovered message type during StartAsync. On 5.x routes were built lazily on first send,
            // so a message type that was only ever received never hit this path at all.
            if (!endpoint.CanSend) continue;

            yield return endpoint;
        }
    }

    /// <summary>
    ///     GH-6117. Message types given a local queue explicitly (<c>LocalQueueFor&lt;T&gt;()</c> or
    ///     <see cref="IConfigureLocalQueue"/>), as opposed to the local routing convention. Only read by diagnostics
    /// </summary>
    internal HashSet<Type> ExplicitlyConfiguredMessageTypes { get; } = new();

    internal LocalQueueConfiguration ConfigureQueueFor(Type messageType)
    {
        ExplicitlyConfiguredMessageTypes.Add(messageType);

        var configuration = new LocalQueueConfiguration(() => FindQueueForMessageType(messageType));
        _delayedConfigurations.Add(configuration);

        return configuration;
    }

    // CloseAndBuildAs<IApplier>(handlerType) closes the internal Applier<>
    // pseudo-generic over a runtime-resolved IConfigureLocalQueue handler type.
    // Apps in TypeLoadMode.Static have their handler graph pre-discovered into
    // source-generated registration code (see the AOT publishing guide); the
    // handler types they reference are statically rooted and CloseAndBuildAs's
    // reflection finds them safely. Trim-only apps without source generation
    // need handler types preserved via TrimmerRootDescriptor or
    // [DynamicallyAccessedMembers] on the surface that produces the handler
    // type list.
    //
    // Leaf suppression rather than annotating ApplyConfiguration with
    // [RequiresDynamicCode] because LocalTransport.ApplyConfiguration is on
    // the bootstrap-time HandlerGraph.Compile cascade — propagating [Requires*]
    // up that cascade would force every Wolverine startup path to acknowledge
    // the warning. The AOT-clean Static-mode path doesn't add new runtime
    // codegen at startup; it just runs the source-generated registrations.
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Runtime-resolved handler types; AOT-clean apps in TypeLoadMode.Static have these baked into source-generated registration. See AOT guide.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Runtime-resolved handler types; AOT-clean apps in TypeLoadMode.Static have these baked into source-generated registration. See AOT guide.")]
    internal void ApplyConfiguration(HandlerChain chain)
    {
        var configured = chain.Handlers.Select(x => x.HandlerType)
            .Where(x => x.CanBeCastTo(typeof(IConfigureLocalQueue))).ToArray();

        if (!configured.Any()) return;

        // Is it sticky?
        if (chain.Endpoints.OfType<LocalQueue>().Any())
        {
            foreach (var handlerType in configured)
            {
                var applier = typeof(Applier<>).CloseAndBuildAs<IApplier>(handlerType);
                foreach (var localQueue in chain.Endpoints.OfType<LocalQueue>())
                {
                    applier.Apply(new LocalQueueConfiguration(localQueue));
                }
            }
        }
        else
        {
            var configuration = ConfigureQueueFor(chain.MessageType);
            foreach (var handlerType in configured)
            {
                typeof(Applier<>).CloseAndBuildAs<IApplier>(handlerType).Apply(configuration);
            }
        }
    }

    private interface IApplier
    {
        void Apply(LocalQueueConfiguration configuration);
    }

    private class Applier<T> : IApplier where T : IConfigureLocalQueue
    {
        public void Apply(LocalQueueConfiguration configuration)
        {
            T.Configure(configuration);
        }
    }
        
}