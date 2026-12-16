using System.Diagnostics.CodeAnalysis;
using JasperFx.Core;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Attributes;
using Wolverine.Configuration.Capabilities;
using Wolverine.ErrorHandling;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
using Wolverine.Runtime.Partitioning;
using Wolverine.Runtime.Routing;
using Wolverine.Transports.Local;

namespace Wolverine.Configuration.EventModeling;

/// <summary>
///     GH-6682 (jasperfx#1438). What the running configuration does to deliver each message type, reported to the Event
///     Model as <see cref="MessageEndpointObservation" />s: one per sending endpoint the message is routed to and one per
///     listening endpoint it is handled from. JasperFx infers the as-built delivery guarantee and ordering from them
///     (the weakest link wins) and compares that with what the model declares with
///     <c>model.Message&lt;T&gt;().Delivery(...)</c>, raising a <c>DeliveryDisagreement</c> or <c>OrderingDisagreement</c>.
/// </summary>
/// <remarks>
///     <para>A sender reports the endpoint's mode, whether it uses the durable outbox (a durable endpoint with a message
///     store), whether it sends a message again after a failure, and the order it keeps when it keys what it sends by
///     group id (a Kafka topic) or shards it over a partitioned topology.</para>
///     <para>A listener reports the endpoint's mode, whether it uses the durable inbox, whether it de-duplicates
///     (<c>[Deduplicated]</c> on the handler, or <c>opts.Policies.RequireDeduplicationId(...)</c>; never the inbox or
///     an in-memory idempotency guard, which key on the envelope id), whether it acknowledges only after handling on a
///     broker that redelivers what is not acknowledged (an inline or native-ack listener on such a broker; never a local
///     queue), whether the error policies retry or requeue, and the order it keeps: <c>Sequential()</c> (one listener,
///     no parallelism), or partitioned processing by group id under the message partitioning rules.</para>
///     <para>Only reads the configuration. On a host that was never started, the local queues are assigned and the
///     endpoints compiled as a start would, so endpoint policies such as <c>UseDurableLocalQueues()</c> count; no
///     listener, sending agent or broker connection is started.</para>
/// </remarks>
public static class EventModelDelivery
{
    /// <summary>
    ///     <paramref name="model" /> with an observation for every endpoint each of <paramref name="messageTypes" />
    ///     crosses. A message type that crosses no endpoint -- nothing routes it and nothing here listens for it -- gets
    ///     nothing.
    /// </summary>
    public static EventModelDescriptor Observe(EventModelDescriptor model, IWolverineRuntime runtime,
        IEnumerable<Type> messageTypes)
    {
        foreach (var messageType in messageTypes.Distinct().OrderBy(x => x.FullName, StringComparer.Ordinal))
        {
            var descriptor = TypeDescriptor.For(messageType);
            foreach (var observation in ObservationsFor(runtime, messageType))
            {
                model = model.Observe(descriptor, observation);
            }
        }

        return model;
    }

    /// <summary>
    ///     The message types a source should observe for <paramref name="model" />: what its slices publish, and, with
    ///     <paramref name="handled" />, the handled commands too. Descriptors are resolved through
    ///     <paramref name="knownTypes" /> first, then by name.
    /// </summary>
    internal static IEnumerable<Type> MessageTypesOf(EventModelDescriptor model, IEnumerable<Type> handled,
        IReadOnlyDictionary<string, Type>? knownTypes = null)
    {
        foreach (var type in handled)
        {
            if (!type.IsSystemMessageType()) yield return type;
        }

        foreach (var slice in model.Slices)
        {
            foreach (var published in slice.PublishedMessages)
            {
                if (Resolve(published, knownTypes) is { } type && !type.IsSystemMessageType()) yield return type;
            }
        }
    }

    /// <summary>
    ///     GH-6712. The message types a publishing rule names explicitly: <c>opts.PublishMessage&lt;T&gt;().To...()</c>,
    ///     <c>opts.PublishMessage(typeof(T))</c>, or <c>opts.Publish(x => x.Message&lt;T&gt;().To...())</c>. A message the
    ///     application only publishes -- an integration contract with no handler here, whose handler or publishing code
    ///     the derived model cannot read (<c>OutgoingMessages</c>, <c>IMessageBus</c>) -- is observed by its sending end
    ///     alone. Rules by namespace, assembly or base type (<c>PublishAllMessages()</c> among them) name no type, so the
    ///     types they route are observed when something else names them: a handler, a slice, or a declared model
    ///     (<see cref="DeclaredMessageTypes" />).
    /// </summary>
    internal static IEnumerable<Type> ExplicitlyRoutedMessageTypes(WolverineOptions options)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in options.Transports.AllEndpoints())
        {
            foreach (var subscription in endpoint.Subscriptions)
            {
                if (subscription.Scope == RoutingScope.Type && subscription.Match.IsNotEmpty()) names.Add(subscription.Match);
            }
        }

        foreach (var name in names.Order(StringComparer.Ordinal))
        {
            if (resolveByFullName(options, name) is { } type && !type.IsSystemMessageType()) yield return type;
        }
    }

    /// <summary>
    ///     GH-6712. The message types the declared Event Models name as messages: each <c>model.Message&lt;T&gt;()</c>
    ///     declaration, and what each declared slice publishes. A declared message nothing here handles is still observed
    ///     where a rule or a routing convention routes it, so its declared delivery guarantee is checked against the sender
    ///     alone. A type declared by name, with no assembly, is resolved nowhere.
    /// </summary>
    internal static IEnumerable<Type> DeclaredMessageTypes(IEnumerable<EventModelDescriptor> declared)
    {
        foreach (var model in declared)
        {
            var named = (model.Messages ?? []).Select(x => x.MessageType)
                .Concat(model.Slices.SelectMany(x => x.PublishedMessages));

            foreach (var descriptor in named)
            {
                if (Resolve(descriptor) is { } type && !type.IsSystemMessageType()) yield return type;
            }
        }
    }

    // A publishing rule names its type by full name only: the application's assemblies first, then whatever is loaded
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Event Model description path; never dispatch.")]
    private static Type? resolveByFullName(WolverineOptions options, string fullName)
    {
        var assemblies = new[] { options.ApplicationAssembly }.Concat(options.Assemblies).OfType<System.Reflection.Assembly>()
            .Concat(AppDomain.CurrentDomain.GetAssemblies().Where(x => !x.IsDynamic))
            .Distinct();

        foreach (var assembly in assemblies)
        {
            try
            {
                if (assembly.GetType(fullName, throwOnError: false) is { } type) return type;
            }
            catch (Exception)
            {
                // An assembly that cannot be read names nothing here
            }
        }

        return null;
    }

    // A message type a slice publishes, by the name the descriptor carries: a diagnostic path, never dispatch
    [UnconditionalSuppressMessage("Trimming", "IL2057", Justification = "Event Model description path; never dispatch.")]
    internal static Type? Resolve(TypeDescriptor descriptor, IReadOnlyDictionary<string, Type>? knownTypes = null)
    {
        if (knownTypes != null && knownTypes.TryGetValue(descriptor.FullName, out var known)) return known;
        if (descriptor.AssemblyName.IsEmpty()) return null;

        try
        {
            return Type.GetType($"{descriptor.FullName}, {descriptor.AssemblyName}", throwOnError: false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    ///     The endpoints <paramref name="messageType" /> crosses in this application, and what each does to keep it.
    /// </summary>
    public static IReadOnlyList<MessageEndpointObservation> ObservationsFor(IWolverineRuntime runtime, Type messageType)
    {
        if (messageType == typeof(object) || messageType.IsSystemMessageType()) return [];

        // As describe-routing and resource discovery do: routes built here may lack a sending agent and are never cached
        var previous = WolverineSystemPart.WithinDescription;
        WolverineSystemPart.WithinDescription = true;
        try
        {
            if (runtime is WolverineRuntime wolverine) wolverine.DiscoverLocalQueuesForDescription();

            return observe(runtime, messageType);
        }
        finally
        {
            WolverineSystemPart.WithinDescription = previous;
        }
    }

    private static IReadOnlyList<MessageEndpointObservation> observe(IWolverineRuntime runtime, Type messageType)
    {
        var options = runtime.Options;
        var partitioning = options.MessagePartitioning;
        var group = options.HandlerGraph.GroupFor(messageType);
        var handled = group != null && group.Chains.Any(x => x.Handlers.Count > 0);
        var hasStore = hasMessageStore(runtime);

        var senders = new List<MessageEndpointObservation>();
        var listeners = new Dictionary<Uri, MessageEndpointObservation>();

        IMessageRoute[] routes;
        try
        {
            routes = runtime.RoutingFor(messageType).Routes;
        }
        catch (Exception)
        {
            // Routing that cannot be worked out without a started host says nothing here
            routes = [];
        }

        foreach (var route in routes)
        {
            if (route is not MessageRoute messageRoute) continue;

            var endpoint = messageRoute.Endpoint;
            compile(endpoint, runtime);
            senders.Add(sender(endpoint, messageType, runtime, hasStore));

            // A route to an endpoint this application also listens to -- a local queue, or a broker queue it reads
            // back -- is where it handles the message
            if (handled && (endpoint is LocalQueue || endpoint.IsListener))
            {
                listeners.TryAdd(endpoint.Uri, listener(endpoint, messageType, runtime, hasStore, group!));
            }
        }

        // A sharded topology routes the message to one of its slots by group id, and listens on the slots
        if (partitioning.TryFindTopology(messageType, out var sharded) && sharded!.Slots.FirstOrDefault() is { } slot)
        {
            compile(slot, runtime);
            var grouped = partitioning.TryDescribeGrouping(messageType, out var key);
            senders.Add(sender(slot, messageType, runtime, hasStore) with
            {
                Endpoint = sharded.Uri.ToString(),
                Ordering = grouped ? MessageOrdering.OrderedBy : MessageOrdering.Unordered,
                OrderingKey = grouped ? key : null
            });

            if (handled && sharded.ListensLocally && (slot is LocalQueue || slot.IsListener))
            {
                var observed = listener(slot, messageType, runtime, hasStore, group!);
                var ordered = grouped && observed.Ordering is MessageOrdering.Sequential or MessageOrdering.OrderedBy;
                listeners.TryAdd(sharded.Uri, observed with
                {
                    Endpoint = sharded.Uri.ToString(),
                    Ordering = ordered ? MessageOrdering.OrderedBy : MessageOrdering.Unordered,
                    OrderingKey = ordered ? key : null
                });
            }
        }

        // Global partitioning: no two messages with the same group id at once, anywhere in the cluster
        if (partitioning.TryFindGlobalTopology(messageType, out var global) && global!.ExternalTopology is { } external &&
            external.Slots.FirstOrDefault() is { } externalSlot)
        {
            compile(externalSlot, runtime);
            var grouped = partitioning.TryDescribeGrouping(messageType, out var key);
            var ordering = grouped ? MessageOrdering.OrderedBy : MessageOrdering.Unordered;
            senders.Add(sender(externalSlot, messageType, runtime, hasStore) with
            {
                Endpoint = external.Uri.ToString(), Ordering = ordering, OrderingKey = grouped ? key : null
            });

            if (handled)
            {
                listeners.TryAdd(external.Uri, listener(externalSlot, messageType, runtime, hasStore, group!) with
                {
                    Endpoint = external.Uri.ToString(), Ordering = ordering, OrderingKey = grouped ? key : null
                });
            }
        }

        if (handled)
        {
            foreach (var endpoint in boundListeners(options, messageType, group!))
            {
                if (listeners.ContainsKey(endpoint.Uri)) continue;

                compile(endpoint, runtime);
                listeners[endpoint.Uri] = listener(endpoint, messageType, runtime, hasStore, group!);
            }
        }

        return senders.Distinct().Concat(listeners.Values).ToList();
    }

    // The listeners the handler of the message type is tied to without a route from here: a sticky handler's listener,
    // the listener a broker routing convention created for it, or a listener declared for the message type
    private static IEnumerable<Endpoint> boundListeners(WolverineOptions options, Type messageType, MessageHandlerGroup group)
    {
        foreach (var chain in group.Chains)
        {
            foreach (var endpoint in chain.Endpoints) yield return endpoint;
        }

        foreach (var endpoint in options.Transports.AllEndpoints())
        {
            if (!endpoint.IsListener) continue;

            if (endpoint.MessageType == messageType ||
                endpoint.ConventionalListenerBindings.Any(x => x.MessageType == messageType))
            {
                yield return endpoint;
            }
        }
    }

    private static void compile(Endpoint endpoint, IWolverineRuntime runtime)
    {
        // Endpoint policies (UseDurableLocalQueues(), UseDurableOutboxOnAllSendingEndpoints(), ...) and the endpoint's
        // own delayed configuration apply when it compiles, which a start does and an unstarted host never did.
        // Idempotent, and resource setup compiles endpoints ahead of a start the same way
        try
        {
            endpoint.Compile(runtime);
        }
        catch (Exception)
        {
            // An endpoint whose configuration cannot compile -- a mode its transport does not support, say -- fails the
            // start the same way. Here it is reported as configured so far
        }
    }

    private static bool hasMessageStore(IWolverineRuntime runtime)
    {
        try
        {
            // Exactly the placeholder an application without message persistence gets, not a store built on it
            return runtime.Storage.GetType() != typeof(NullMessageStore);
        }
        catch (Exception)
        {
            // A store that cannot be built here is still configured
            return true;
        }
    }

    internal static EndpointDurability DurabilityOf(EndpointMode mode) => mode switch
    {
        EndpointMode.Durable => EndpointDurability.Durable,
        EndpointMode.Inline => EndpointDurability.Inline,
        // The broker holds the delivery until the handler is done, as an inline listener does
        EndpointMode.NativeAck => EndpointDurability.Inline,
        _ => EndpointDurability.Buffered
    };

    private static MessageEndpointObservation sender(Endpoint endpoint, Type messageType, IWolverineRuntime runtime,
        bool hasStore)
    {
        var durable = endpoint.Mode == EndpointMode.Durable;
        var observation = MessageEndpointObservation.Sender(DurabilityOf(endpoint.Mode), durable && hasStore,
            endpoint.Uri.ToString()) with
        {
            // The outbox sends again whatever was not acknowledged. An inline send says so only when a sending failure
            // rule retries it; a buffered sender is FireAndForget whatever it does
            Redelivers = endpoint.Mode switch
            {
                EndpointMode.Durable => true,
                EndpointMode.Inline => retries(endpoint.SendingFailure?.Failures),
                _ => null
            },
            Provenance = EventModelProvenance.Derived
        };

        // An endpoint that keys records by group id keeps the order of each group
        if (endpoint.KeysSendsByGroupId)
        {
            var grouped = runtime.Options.MessagePartitioning.TryDescribeGrouping(messageType, out var key);
            observation = observation with
            {
                Ordering = grouped ? MessageOrdering.OrderedBy : MessageOrdering.Unordered,
                OrderingKey = grouped ? key : null
            };
        }

        return observation;
    }

    private static MessageEndpointObservation listener(Endpoint endpoint, Type messageType, IWolverineRuntime runtime,
        bool hasStore, MessageHandlerGroup group)
    {
        var options = runtime.Options;
        var durable = endpoint.Mode == EndpointMode.Durable;
        var chains = group.Chains.Where(x => x.Handlers.Count > 0).ToList();

        var (ordering, key) = orderingOf(endpoint, messageType, options.MessagePartitioning);

        return MessageEndpointObservation.Listener(DurabilityOf(endpoint.Mode), durable && hasStore,
            endpoint.Uri.ToString()) with
        {
            // Only explicit de-duplication by a business id counts: [Deduplicated] on the handler, or
            // opts.Policies.RequireDeduplicationId(...). The inbox and the in-memory idempotency guard key on the
            // envelope id, so neither makes a route EffectivelyOnce (jasperfx#1442)
            Deduplicated = chains.Count > 0 && chains.All(chain => deduplicates(chain, options)),
            // An inline or native-ack listener acknowledges only once the handler is done, and a broker that redelivers
            // what is not acknowledged still holds the message after a crash. Never a local queue or TCP: nothing
            // stands behind them (jasperfx#1442). GH-6715: when the acknowledgement happens decides, not the mode, so a
            // buffered listener that settles only after handling (Kafka) counts too
            AcknowledgesAfterHandling = AcknowledgesAfterHandling(endpoint),
            // The inbox handles again what a crash interrupted, and the broker redelivers what a native-ack listener
            // did not settle; otherwise only an error policy that retries or requeues handles a message twice
            Redelivers = durable || endpoint.Mode == EndpointMode.NativeAck ||
                         chains.Any(x => retries(x.Failures)) || retries(options.HandlerGraph.Failures),
            Ordering = ordering,
            OrderingKey = key,
            Provenance = EventModelProvenance.Derived
        };
    }

    /// <summary>
    ///     GH-6715. Whether a listener on <paramref name="endpoint" /> acknowledges a message only once it is handled, on a
    ///     broker that delivers it again when it is not acknowledged, so a crash cannot lose it there. Inline and native-ack
    ///     listeners acknowledge after handling; a buffered one does only when its transport settles each delivery once the
    ///     message is handled (<see cref="Endpoint.BufferedListenerSettlesAfterHandling" />), as Kafka's does. A durable
    ///     listener is the inbox's business, and a local queue has no broker behind it.
    /// </summary>
    internal static bool AcknowledgesAfterHandling(Endpoint endpoint)
    {
        if (endpoint is LocalQueue || !endpoint.RedeliversUnacknowledged) return false;

        return endpoint.Mode switch
        {
            EndpointMode.Inline or EndpointMode.NativeAck => true,
            EndpointMode.BufferedInMemory => endpoint.BufferedListenerSettlesAfterHandling,
            _ => false
        };
    }

    // [Deduplicated] is applied to the chain as its code is generated, and opts.Policies.RequireDeduplicationId(...) when
    // the handler policies run, neither of which an unstarted host has done yet
    private static bool deduplicates(HandlerChain chain, WolverineOptions options)
        => chain.Deduplication != null ||
           chain.Handlers.Any(call =>
               call.Method.IsDefined(typeof(DeduplicatedAttribute), true) ||
               call.HandlerType.IsDefined(typeof(DeduplicatedAttribute), true)) ||
           options.RegisteredPolicies.OfType<RequireDeduplicationIdPolicy>().Any(policy => policy.Matches(chain));

    private static (MessageOrdering Ordering, string? Key) orderingOf(Endpoint endpoint, Type messageType,
        MessagePartitioningRules partitioning)
    {
        // PartitionProcessingByGroupId(): one message per group id at a time, in order within each group
        if (endpoint.GroupShardingSlotNumber != null && endpoint.Mode != EndpointMode.Inline &&
            !partitioning.IsExemptFromPartitionedProcessing(messageType) &&
            partitioning.TryDescribeGrouping(messageType, out var key))
        {
            return (MessageOrdering.OrderedBy, key);
        }

        // Sequential(): one listener and one message at a time. An inline endpoint has no execution block to widen
        var oneAtATime = endpoint.Mode == EndpointMode.Inline || endpoint.MaxDegreeOfParallelism == 1;
        return endpoint.ListenerCount <= 1 && oneAtATime
            ? (MessageOrdering.Sequential, null)
            : (MessageOrdering.Unordered, null);
    }

    // Does any rule hand the message back for another attempt?
    private static bool retries(FailureRuleCollection? failures)
    {
        if (failures == null) return false;
        if (failures.MaximumAttempts is > 1) return true;

        return failures.Any(rule =>
            rule.SelectMany(slot => slot.Sources).Any(isRetry) || (rule.InfiniteSource is { } infinite && isRetry(infinite)));

        static bool isRetry(IContinuationSource source) => source is RequeueContinuation or RetryInlineContinuation
            or ScheduledRetryContinuation or DoThenRetryContinuationSource;
    }

    /// <summary>
    ///     GH-6682. The one case the Event Model asks about a message nobody declared: a slice that appends events
    ///     <em>and</em> publishes or sends a message whose delivery guarantee is not declared gets the standard
    ///     <see cref="HotspotDescriptor.UndeclaredDelivery" /> question -- must the message commit with the slice's
    ///     events? Nothing else does: a slice that only publishes, or a message whose guarantee is declared, is left alone.
    /// </summary>
    /// <param name="model">The assembled model, with every source's declarations merged onto its <c>Messages</c>.</param>
    public static EventModelDescriptor WithUndeclaredDeliveryQuestions(EventModelDescriptor model)
    {
        var changed = false;
        var slices = model.Slices.Select(slice =>
        {
            if (slice.EmittedEvents.Count == 0 || slice.PublishedMessages.Count == 0) return slice;

            var questions = slice.PublishedMessages
                .Where(message => model.MessageOf(message)?.Guarantee is null)
                .Select(message => HotspotDescriptor.UndeclaredDelivery(message.Name))
                .Where(question => slice.Hotspots.All(x => x.Text != question.Text))
                .ToList();
            if (questions.Count == 0) return slice;

            changed = true;
            return slice with { Hotspots = slice.Hotspots.Concat(questions).ToList() };
        }).ToList();

        return changed ? model with { Slices = slices } : model;
    }

    /// <summary>
    ///     The lines <c>describe-event-model</c> prints for the model's messages: each one's
    ///     <see cref="MessageDeliveryDescriptor.Describe" />, the heading unindented and the rest under it.
    /// </summary>
    public static IEnumerable<string> Describe(EventModelDescriptor model)
    {
        foreach (var message in (model.Messages ?? []).OrderBy(x => x.MessageType.Name, StringComparer.Ordinal))
        {
            var lines = message.Describe();
            for (var i = 0; i < lines.Count; i++)
            {
                yield return i == 0 ? lines[i] : "  " + lines[i];
            }
        }
    }

    /// <summary>
    ///     Build the model with the runtime's observations for every message the model's slices handle or publish, when
    ///     the services hold a Wolverine runtime.
    /// </summary>
    internal static EventModelDescriptor ObserveFrom(IServiceProvider services, EventModelDescriptor model,
        IEnumerable<Type> handled, IReadOnlyDictionary<string, Type>? knownTypes = null)
    {
        if (services.GetService<IWolverineRuntime>() is not { } runtime) return model;

        return Observe(model, runtime, MessageTypesOf(model, handled, knownTypes));
    }
}
