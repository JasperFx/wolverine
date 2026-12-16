using JasperFx.Core;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Configuration.Capabilities;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
using Wolverine.Transports;

namespace Wolverine.Configuration.EventModeling;

/// <summary>
///     The Wolverine-derived <see cref="IEventModelDefinitionSource" /> (GH-3988): one slice per message
///     handler chain, with the roles <see cref="EventModelRoles" /> derives off the chain, plus the gRPC
///     trigger for any message an RPC forwards to the bus.
/// </summary>
/// <remarks>
///     HTTP chains are described by <c>Wolverine.Http</c>'s sibling source — the HTTP graph is not known to
///     Wolverine core — and both contribute to the same model, named for the service, so the
///     assembled picture has one model per service however many sources fed it.
/// </remarks>
public sealed class WolverineEventModelSource : IEventModelDefinitionSource
{
    /// <summary>URI scheme for the Wolverine-derived source: <c>event-model://wolverine/{service}</c>.</summary>
    public const string Scheme = "event-model";

    /// <summary>
    ///     GH-4425. Also stamped on every slice this source emits, as
    ///     <see cref="EventModelSliceDescriptor.Origin" />. Without it, a same-rung disagreement between
    ///     this source and Wolverine.HTTP's renders as <c>Derived claims X; Derived claims Y</c> — both
    ///     halves reading <c>Derived</c>, which tells a reader nothing about which of the two to go and
    ///     fix. Static because the <c>Describe</c> overloads are static and must stamp the same subject
    ///     the instance reports.
    /// </summary>
    public static readonly Uri SourceSubject = new($"{Scheme}://wolverine");

    public Uri Subject => SourceSubject;

    /// <summary>
    ///     GH-4147/GH-4152. Every role this source claims is read off a compiled handler chain, so it sits
    ///     on the <see cref="EventModelProvenance.Derived" /> rung rather than the
    ///     <see cref="EventModelProvenance.Declared" /> default (jasperfx#703).
    ///
    ///     <para>This is what makes derived roles beat an overlay's. Until JasperFx 2.56 the mechanism was
    ///     registration order — <c>UseWolverine()</c> did <c>services.Insert(0, ...)</c> purely so this
    ///     source merged first — which was load-bearing behaviour that nothing in the registration
    ///     explained. Precedence is now on the ladder, so the insert is gone and the ordering no longer
    ///     matters.</para>
    ///
    ///     <para>Note the deliberate inversion: a source that <em>observes</em> a running system outranks
    ///     this one. That is the point of the ladder, not a regression — production truth beats what the
    ///     code says it should do. Precedence is also per <em>claimed</em> role, so this does not start
    ///     overwriting an overlay's slice names, domains or specification links; nothing else claims the
    ///     factual roles this source fills in.</para>
    /// </summary>
    public EventModelProvenance Provenance => EventModelProvenance.Derived;

    public async Task<EventModelDescriptor?> TryCreateAsync(IServiceProvider services, CancellationToken token)
    {
        // WolverineOptions rather than IWolverineRuntime on purpose: the export command (GH-3990)
        // describes a host that was never started, and the options + a compiled handler graph are
        // all this needs. A started host has the same options, so the two paths agree.
        var options = services.GetService<WolverineOptions>();
        if (options is null) return null;

        // GH-6630: the listeners a broker routing convention creates at startup, on a host that is never started too
        DiscoverConventionalEndpointsOnUnstartedHost(services);

        // GH-4829: the domain policies the declared models carry decide each slice's Domain
        var declared = await EventModelSliceDomains.DeclaredModelsAsync(services, token).ConfigureAwait(false);
        var domains = EventModelSliceDomains.AssignmentsOf(declared);

        // GH-6005: the store's tag registry, and reflection where the runtime can do it
        var model = Describe(options, services.GetService<IGrpcEndpointManifest>(), domains, EventModelDerivation.For(services));

        // GH-6682: what each endpoint a handled or published message crosses does to deliver it. GH-6712: and a message
        // the application only publishes -- routed explicitly, or one the declared models name -- with no handler here
        return EventModelDelivery.ObserveFrom(services, model, handledMessageTypes(options)
            .Concat(EventModelDelivery.ExplicitlyRoutedMessageTypes(options))
            .Concat(EventModelDelivery.DeclaredMessageTypes(declared)));
    }

    private static IEnumerable<Type> handledMessageTypes(WolverineOptions options)
        => DescribedChains(options).Select(x => x.MessageType).Distinct();

    /// <summary>
    ///     GH-6630. <c>describe-event-model</c>, <c>write-specs</c> and <c>scaffold</c> build the host and never start it,
    ///     and a broker routing convention (<c>UseConventionalRouting()</c>) only creates its listeners and sender
    ///     subscriptions when the host starts. Run that discovery here, without connecting to the broker, so the Event
    ///     Model of an unstarted host has the conventional listeners a started one has. Does nothing on a started host,
    ///     without a built-in broker routing convention, or before the handler graph has compiled (resolve the code file
    ///     collections first, as the commands do). Idempotent with the startup discovery.
    /// </summary>
    internal static void DiscoverConventionalEndpointsOnUnstartedHost(IServiceProvider services)
    {
        // Checked on the options first, so an application without conventional broker routing never builds its
        // runtime on this path
        if (services.GetService<WolverineOptions>() is not { } options) return;
        if (!options.HandlerGraph.HasCompiled) return;
        if (!options.RoutingConventions.OfType<Wolverine.Runtime.Routing.IDiscoversEndpointsWithoutTheBroker>().Any()) return;

        if (services.GetService<IWolverineRuntime>() is WolverineRuntime runtime)
        {
            runtime.DiscoverConventionalEndpointsForDescription();
        }
    }

    /// <summary>
    ///     Describe every message handler chain on the runtime's handler graph as an Event Model slice.
    /// </summary>
    public static EventModelDescriptor Describe(IWolverineRuntime runtime, IGrpcEndpointManifest? grpc = null)
    {
        // GH-6682: with the runtime in hand, what each endpoint a message crosses does to deliver it
        var model = Describe(runtime.Options, grpc);
        return EventModelDelivery.Observe(model, runtime,
            EventModelDelivery.MessageTypesOf(model, handledMessageTypes(runtime.Options)));
    }

    /// <summary>
    ///     Describe every message handler chain on the runtime's handler graph as an Event Model slice.
    ///     The model is named for the service; slices are named for their message type.
    /// </summary>
    /// <param name="options">The Wolverine options — the handler graph must have been compiled (a started host, or the code file collections resolved as the <c>event-model</c> command does).</param>
    /// <param name="grpc">The gRPC endpoint manifest, when <c>Wolverine.Grpc</c> is in play, so an RPC that forwards a message to the bus is reported as that slice's trigger.</param>
    public static EventModelDescriptor Describe(WolverineOptions options, IGrpcEndpointManifest? grpc = null)
        => Describe(options, grpc, Array.Empty<DomainAssignmentDescriptor>());

    /// <summary>
    ///     Describe every message handler chain as an Event Model slice, giving each the
    ///     <see cref="EventModelSliceDescriptor.Domain" /> that <paramref name="domains" /> or a
    ///     <see cref="DomainAttribute" /> declares for its handler (GH-4829).
    /// </summary>
    /// <param name="options">The Wolverine options, with a compiled handler graph.</param>
    /// <param name="grpc">The gRPC endpoint manifest, when <c>Wolverine.Grpc</c> is in play.</param>
    /// <param name="domains">The domain policies of the application's declared Event Models; see <see cref="EventModelSliceDomains.DeclaredAssignmentsAsync" />.</param>
    public static EventModelDescriptor Describe(WolverineOptions options, IGrpcEndpointManifest? grpc,
        IReadOnlyList<DomainAssignmentDescriptor> domains)
        => Describe(options, grpc, domains, EventModelDerivation.Default);

    /// <summary>
    ///     Describe every message handler chain as an Event Model slice, with the store's tag registry, the
    ///     reflected field shapes and the documentation comments that <paramref name="derivation" /> allows
    ///     (GH-6005).
    /// </summary>
    /// <param name="options">The Wolverine options, with a compiled handler graph.</param>
    /// <param name="grpc">The gRPC endpoint manifest, when <c>Wolverine.Grpc</c> is in play.</param>
    /// <param name="domains">The domain policies of the application's declared Event Models; see <see cref="EventModelSliceDomains.DeclaredAssignmentsAsync" />.</param>
    /// <param name="derivation">The store's registered tag types and the describe-time options; <see cref="EventModelDerivation.For" /> reads them off a built host.</param>
    public static EventModelDescriptor Describe(WolverineOptions options, IGrpcEndpointManifest? grpc,
        IReadOnlyList<DomainAssignmentDescriptor> domains, EventModelDerivation derivation)
    {
        var slices = new List<EventModelSliceDescriptor>();
        var aggregates = new List<AggregateDescriptor>();
        var aggregateNames = new HashSet<string>(StringComparer.Ordinal);
        var stickyEndpoints = new Dictionary<string, HashSet<Uri>>(StringComparer.Ordinal);
        var knownTypes = new Dictionary<string, Type>(StringComparer.Ordinal);
        var shapeTypes = new List<Type>();
        var scheduledBy = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var declaredPatterns = new Dictionary<string, SlicePattern>(StringComparer.Ordinal);
        var conventionalListeners = conventionalListenersByChain(options);

        foreach (var (chain, slice) in DescribedSlices(options, domains, derivation))
        {
            slices.Add(slice);

            // GH-6553: a declared [SlicePattern] always wins, so no trigger-derived rewrite below may replace it
            if (EventModelRoles.DeclaredPatternOf(chain) is { } declared) declaredPatterns.TryAdd(slice.Name, declared);

            knownTypes.TryAdd(chain.MessageType.FullName!, chain.MessageType);
            foreach (var call in chain.Handlers)
            foreach (var variable in call.Creates)
            {
                if (variable.VariableType.FullName is { } fullName) knownTypes.TryAdd(fullName, variable.VariableType);
            }

            // a sticky handler chain is bound to these listeners — that is what makes a listener the
            // trigger of this slice (GH-3989). GH-6637: so is the listener a broker routing convention created for
            // this chain, which is not stuck to it
            var bound = chain.Endpoints.Select(x => x.Uri).ToList();
            if (conventionalListeners.Count > 0 &&
                conventionalListeners.TryGetValue((chain.MessageType, MessageHandlerGroup.HandlerTypeOf(chain)), out var conventional))
            {
                bound.AddRange(conventional);
            }

            if (bound.Count > 0)
            {
                if (!stickyEndpoints.TryGetValue(slice.Name, out var uris))
                {
                    uris = new HashSet<Uri>();
                    stickyEndpoints[slice.Name] = uris;
                }

                foreach (var uri in bound) uris.Add(uri);
            }
            foreach (var aggregate in EventModelRoles.AggregatesFor(chain))
            {
                if (aggregateNames.Add(aggregate.Type.FullName)) aggregates.Add(aggregate);
            }

            // GH-6005: the types whose fields the model carries, and the messages this slice schedules
            var seed = seedOf(chain);
            shapeTypes.AddRange(EventModelRoles.ReferencedTypes(chain, seed));
            foreach (var scheduled in EventModelRoles.ScheduledMessagesOf(chain, seed))
            {
                if (scheduled.FullName is not { } name) continue;
                if (!scheduledBy.TryGetValue(name, out var producers)) scheduledBy[name] = producers = new List<string>();
                if (!producers.Contains(slice.Name)) producers.Add(slice.Name);
            }
        }

        var model = new EventModelDescriptor(options.ServiceName, slices)
        {
            Aggregates = aggregates,
            // GH-6005 (jasperfx#1297, #1299): the store's tag catalogue and the reflected shapes, model level
            Tags = EventModelTags.Catalogue(derivation.TagTypes),
            Shapes = derivation.ReflectShapes ? EventModelShapes.For(shapeTypes, derivation) : Array.Empty<TypeShapeDescriptor>()
        };
        model = ApplyScheduledMessages(model, scheduledBy);
        model = ApplyGrpcTriggers(model, grpc);
        model = ApplyExternalSystems(model, options, stickyEndpoints, knownTypes, includeInbound: true, declaredPatterns);
        model = ApplyExternalEvents(model, options, stickyEndpoints);

        // GH-4425: stamped LAST, after every rewrite above, so none of them can drop it.
        return StampOrigin(FinishModel(model), SourceSubject);
    }

    /// <summary>
    ///     GH-6637. The listeners a broker routing convention created for each handler chain, by the chain's message
    ///     type and handler type (<see cref="Endpoint.ConventionalListenerBindings" />). Such a chain is not stuck to its
    ///     listener and the listener has no <see cref="Endpoint.MessageType" />, so without this the listener was a
    ///     trigger-only slice named for the queue instead of the chain's slice's inbound edge.
    /// </summary>
    private static Dictionary<(Type MessageType, Type HandlerType), List<Uri>> conventionalListenersByChain(WolverineOptions options)
    {
        var bindings = new Dictionary<(Type MessageType, Type HandlerType), List<Uri>>();
        foreach (var endpoint in options.Transports.AllEndpoints())
        {
            if (!endpoint.IsListener) continue;

            foreach (var binding in endpoint.ConventionalListenerBindings)
            {
                if (!bindings.TryGetValue(binding, out var uris)) bindings[binding] = uris = new List<Uri>();
                if (!uris.Contains(endpoint.Uri)) uris.Add(endpoint.Uri);
            }
        }

        return bindings;
    }

    private static EventModelSliceSeed seedOf(HandlerChain chain)
    {
        var handler = chain.Handlers.FirstOrDefault();
        return new EventModelSliceSeed(EventModelRoles.DisplayNameFor(chain.MessageType),
            TriggerKind.MessageHandler, null, chain.MessageType, handler?.HandlerType)
        {
            HandlerMethod = handler?.Method
        };
    }

    /// <summary>
    ///     GH-6005 (jasperfx#1298). A slice whose command another slice returns as a
    ///     <see cref="ScheduledMessage{T}" /> or a <see cref="TimeoutMessage" /> is fired by the scheduler when
    ///     that producer says, so its <see cref="EventModelSliceDescriptor.Schedule" /> is a named one -- named
    ///     for the producer, because the delay is a value in the producer's body and is never read. A recurring
    ///     cron registration on the same message already said when, and keeps its say.
    /// </summary>
    /// <param name="model">The model to annotate.</param>
    /// <param name="scheduledBy">The slices scheduling each message type, by the type's full name.</param>
    public static EventModelDescriptor ApplyScheduledMessages(EventModelDescriptor model,
        IReadOnlyDictionary<string, List<string>> scheduledBy)
    {
        if (scheduledBy.Count == 0) return model;

        var slices = model.Slices.Select(slice =>
        {
            if (slice.Schedule is not null || slice.CommandType?.FullName is not { } command) return slice;
            if (!scheduledBy.TryGetValue(command, out var producers)) return slice;

            // A slice scheduling its own command is a loop, which says nothing about when it first fires
            var others = producers.Where(x => !string.Equals(x, slice.Name, StringComparison.Ordinal)).ToList();
            if (others.Count == 0) return slice;

            return slice with { Schedule = ScheduleDescriptor.Named($"scheduled by {string.Join(", ", others)}") };
        }).ToList();

        return model with { Slices = slices };
    }

    /// <summary>
    ///     GH-6005 (jasperfx#1298). A consumed message that arrives on a listener outside this process -- a
    ///     broker queue, never the local transport -- and that no slice in the model emits or publishes comes
    ///     from an external system: the one the listener names with <c>.ExternalSystem("...")</c>, else the
    ///     listener itself. Recorded on <see cref="EventModelSliceDescriptor.ExternalEvents" /> against the
    ///     slice's command, which is the event it consumes, so a canvas draws it on the stream row under the
    ///     external system's name instead of an aggregate.
    /// </summary>
    /// <param name="model">The model to annotate.</param>
    /// <param name="options">The Wolverine options — the listeners come from <c>Transports.AllEndpoints()</c>.</param>
    /// <param name="stickyEndpointsBySlice">Listener URIs each slice's chain is stuck to, by slice name. May be empty.</param>
    public static EventModelDescriptor ApplyExternalEvents(EventModelDescriptor model, WolverineOptions options,
        IReadOnlyDictionary<string, HashSet<Uri>>? stickyEndpointsBySlice = null)
    {
        var listeners = options.Transports.AllEndpoints()
            .Where(x => x.IsListener && x.Uri.Scheme != TransportConstants.Local)
            .OrderBy(x => x.Uri.ToString(), StringComparer.Ordinal)
            .ToArray();
        if (listeners.Length == 0) return model;

        var produced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slice in model.Slices)
        {
            foreach (var type in slice.EmittedEvents.Concat(slice.PublishedMessages)) produced.Add(type.FullName);
        }

        var slices = model.Slices.Select(slice =>
        {
            if (slice.CommandType is not { } command || produced.Contains(command.FullName)) return slice;
            if (slice.ExternalEvents.Any(x => EventModelSliceDescriptor.SameType(x.Event, command))) return slice;

            var listener = listeners.FirstOrDefault(endpoint =>
                (stickyEndpointsBySlice != null && stickyEndpointsBySlice.TryGetValue(slice.Name, out var uris) && uris.Contains(endpoint.Uri)) ||
                (endpoint.MessageType != null && endpoint.MessageType.FullName == command.FullName));
            if (listener is null) return slice;

            var system = listener.ExternalSystemName.IsNotEmpty() ? listener.ExternalSystemName! : listener.EndpointName;
            return slice with
            {
                ExternalEvents = slice.ExternalEvents.Concat(new[] { new ExternalEventDescriptor(command, system) }).ToList()
            };
        }).ToList();

        return model with { Slices = slices };
    }

    /// <summary>
    ///     GH-4425. Stamp <paramref name="subject" /> as the <see cref="EventModelSliceDescriptor.Origin" />
    ///     of every slice in <paramref name="model" /> that does not already carry one — recording
    ///     <em>which source</em> produced the slice, as against <c>Provenance</c>'s <em>which rung</em>.
    /// </summary>
    /// <remarks>
    ///     Deliberately NOT done inside <see cref="FinishModel" />, though GH-4425 suggests it as an
    ///     option: <c>Wolverine.Http</c>'s source calls FinishModel too, so stamping there would label
    ///     every HTTP slice <c>event-model://wolverine</c> — inventing exactly the confusion this exists
    ///     to remove. Each source stamps its own subject instead.
    /// </remarks>
    public static EventModelDescriptor StampOrigin(EventModelDescriptor model, Uri subject)
    {
        if (model.Slices.Count == 0) return model;

        var slices = model.Slices
            .Select(slice => slice.Origin is null ? slice with { Origin = subject } : slice)
            .ToList();

        return model with { Slices = slices };
    }

    /// <summary>
    ///     A slice whose message type has a registered recurring (cron) schedule is triggered by the job
    ///     scheduler, not an ad-hoc message publish — same treatment <see cref="EventModelRoles.ForHandlerChain(HandlerChain)" />
    ///     gives <see cref="TimeoutMessage" /> — and the trigger origin's label documents itself as the
    ///     cron expression, populated from the registration rather than invented as a parallel surface.
    /// </summary>
    private static EventModelSliceDescriptor applyRecurringTrigger(EventModelSliceDescriptor slice,
        Type messageType, WolverineOptions options)
    {
        if (!options.Schedules.Any()) return slice;

        var expressions = options.Schedules
            .Where(x => x.MessageType == messageType)
            .Select(x => x.Schedule.Expression)
            .Distinct()
            .ToArray();

        if (expressions.Length == 0) return slice;

        return slice with
        {
            TriggerKind = TriggerKind.JobScheduler,
            // GH-6553: the pattern is left as EventModelRoles derived it -- a Command, unless declared. Automation is
            // never inferred, not even from a schedule; declare it with [SlicePattern] or in the Event Model.
            TriggerOrigin = slice.TriggerOrigin ?? new PublisherOrigin { Label = string.Join("; ", expressions) },
            // GH-6005 (jasperfx#1298): the cadence itself, from the registration; several registrations of
            // one message read as one cron schedule listing each expression
            Schedule = ScheduleDescriptor.OnCron(string.Join("; ", expressions))
        };
    }

    /// <summary>
    ///     Every handler chain that gets a slice, in the order the model lists them: sticky per-endpoint
    ///     sub-chains ahead of the parent chain they hang off, whole graph ordered by message type. Shared
    ///     with <see cref="ForGrpcEndpoint" /> so a slice attached to one route is the same slice, chosen the
    ///     same way, as the one the assembled model carries.
    /// </summary>
    internal static IEnumerable<HandlerChain> DescribedChains(WolverineOptions options)
        => options.HandlerGraph.Chains
            .OrderBy(x => x.MessageType.FullName, StringComparer.Ordinal)
            .SelectMany(describedChains);

    /// <summary>
    ///     Every described chain with its slice, in model order. GH-4829: a message with more than one
    ///     handler chain — one per handler type, like the modules of a modular monolith
    ///     — gets one slice per chain, each named apart by <see cref="EventModelSliceDomains.QualifyNames" />,
    ///     instead of one name every module's slice folded into.
    /// </summary>
    internal static IEnumerable<(HandlerChain Chain, EventModelSliceDescriptor Slice)> DescribedSlices(
        WolverineOptions options, IReadOnlyList<DomainAssignmentDescriptor> domains)
        => DescribedSlices(options, domains, EventModelDerivation.Default);

    internal static IEnumerable<(HandlerChain Chain, EventModelSliceDescriptor Slice)> DescribedSlices(
        WolverineOptions options, IReadOnlyList<DomainAssignmentDescriptor> domains, EventModelDerivation derivation)
    {
        foreach (var group in DescribedChains(options).GroupBy(x => x.MessageType))
        {
            var chains = group.ToList();
            var members = chains.Select(chain =>
            {
                var call = chain.Handlers.FirstOrDefault();
                var slice = applyRecurringTrigger(EventModelRoles.ForHandlerChain(chain, derivation), chain.MessageType, options);
                slice = EventModelSliceDomains.ApplyDomain(slice, call?.HandlerType, call?.Method, domains);
                return (slice, call?.HandlerType.FullName, chain.Endpoints.FirstOrDefault()?.Uri);
            }).ToList();

            var named = EventModelSliceDomains.QualifyNames(members);
            for (var i = 0; i < chains.Count; i++)
            {
                yield return (chains[i], named[i]);
            }
        }
    }

    private static IEnumerable<HandlerChain> describedChains(HandlerChain chain)
    {
        if (chain.MessageType.IsSystemMessageType()) yield break;

        if (chain.Handlers.Count > 0) yield return chain;
    }

    /// <summary>
    ///     GH-3989: the <em>edge</em> of a translation slice is the endpoint — a listener receiving from, or a
    ///     sender publishing to, something outside this application — and the external system's
    ///     <em>name</em> is what the application declared on that endpoint with <c>.ExternalSystem("...")</c>.
    ///     Inbound: the named listener is the trigger of every slice stuck to it, or whose command is its
    ///     <see cref="Endpoint.MessageType"/>; a listener bound to no slice still renders, as a trigger-only
    ///     translation slice. Outbound: every slice whose published messages or emitted events the named
    ///     endpoint subscribes to gets the external system on its far end.
    /// </summary>
    /// <param name="model">The model to annotate.</param>
    /// <param name="options">The Wolverine options — the endpoints come from <c>Transports.AllEndpoints()</c>.</param>
    /// <param name="stickyEndpointsBySlice">Listener URIs each slice's chain is stuck to, by slice name. May be empty.</param>
    /// <param name="knownTypes">The CLR types behind the slices' message / event descriptors, by full name, so a subscription's own matching rules decide the outbound edge. Descriptors with no known type fall back to a name match.</param>
    /// <param name="includeInbound">False for a source whose slices have no listener (Wolverine.HTTP): only outbound edges apply.</param>
    public static EventModelDescriptor ApplyExternalSystems(
        EventModelDescriptor model,
        WolverineOptions options,
        IReadOnlyDictionary<string, HashSet<Uri>>? stickyEndpointsBySlice = null,
        IReadOnlyDictionary<string, Type>? knownTypes = null,
        bool includeInbound = true,
        IReadOnlyDictionary<string, SlicePattern>? declaredPatterns = null)
    {
        var named = options.Transports.AllEndpoints()
            .Where(x => !string.IsNullOrWhiteSpace(x.ExternalSystemName))
            .OrderBy(x => x.Uri.ToString(), StringComparer.Ordinal)
            .ToArray();
        if (named.Length == 0) return model;

        var slices = model.Slices.ToList();

        foreach (var endpoint in named)
        {
            var name = endpoint.ExternalSystemName!;
            var uri = endpoint.Uri.ToString();

            // Outbound: the endpoint subscribes to a message this slice publishes or an event it emits
            for (var i = 0; i < slices.Count; i++)
            {
                var slice = slices[i];
                var outgoing = slice.PublishedMessages.Concat(slice.EmittedEvents).ToArray();
                if (outgoing.Length == 0) continue;

                if (endpoint.Subscriptions.Any(subscription => outgoing.Any(type => matches(subscription, type, knownTypes))))
                {
                    slices[i] = withExternalSystem(slice, new ExternalSystemDescriptor(name, ExternalSystemDirection.Outbound, uri), flipPattern: false);
                }
            }

            if (!includeInbound || !endpoint.IsListener) continue;

            // Inbound: the listener is the trigger of a slice stuck to it, or whose command is its message type
            var matched = false;
            for (var i = 0; i < slices.Count; i++)
            {
                var slice = slices[i];
                var stuck = stickyEndpointsBySlice != null &&
                            stickyEndpointsBySlice.TryGetValue(slice.Name, out var uris) && uris.Contains(endpoint.Uri);
                var byType = endpoint.MessageType != null && slice.CommandType?.FullName == endpoint.MessageType.FullName;
                if (!stuck && !byType) continue;

                matched = true;
                var label = $"{name} → {endpoint.EndpointName}";

                // GH-6604, the GH-4181 rule: TriggerLabel is deliberately NOT claimed. The external system and the
                // listener already ride on TriggerOrigin; a Derived claim on the label beat the label a declared
                // translation gives ("The inventory system reports") and minted a SourceDisagreement per slice.
                slices[i] = withExternalSystem(slice, new ExternalSystemDescriptor(name, ExternalSystemDirection.Inbound, uri), flipPattern: true)
                    with
                    {
                        TriggerKind = TriggerKind.External,
                        TriggerOrigin = slice.TriggerOrigin ?? new PublisherOrigin { Label = label }
                    };
            }

            if (!matched)
            {
                // Nothing binds the listener to a slice — there is still a boundary to render
                slices.Add(new EventModelSliceDescriptor(
                    endpoint.EndpointName,
                    // GH-6604: TriggerLabel unclaimed (GH-4181); the origin below names the system and the listener
                    null,
                    null,
                    endpoint.MessageType is null ? null : JasperFx.Descriptors.TypeDescriptor.For(endpoint.MessageType),
                    null,
                    Array.Empty<JasperFx.Descriptors.TypeDescriptor>(),
                    Array.Empty<JasperFx.Descriptors.TypeDescriptor>(),
                    Array.Empty<JasperFx.Descriptors.TypeDescriptor>())
                {
                    Pattern = SlicePattern.Translation,
                    TriggerKind = TriggerKind.External,
                    TriggerOrigin = new PublisherOrigin { Label = $"{name} → {endpoint.EndpointName}" },
                    ExternalSystems = new[] { new ExternalSystemDescriptor(name, ExternalSystemDirection.Inbound, uri) }
                });
            }
        }

        return model with { Slices = slices };

        static bool matches(Wolverine.Runtime.Routing.Subscription subscription, JasperFx.Descriptors.TypeDescriptor descriptor,
            IReadOnlyDictionary<string, Type>? knownTypes)
        {
            // Subscriptions match on Type; the slice carries TypeDescriptors. The source that derived the
            // slice knows the types, so the subscription's own rules decide; a descriptor nobody resolved
            // (an overlay's, say) gets the name-only approximation of the same rules.
            if (knownTypes != null && knownTypes.TryGetValue(descriptor.FullName, out var type))
            {
                return subscription.Matches(type);
            }

            return subscription.Scope switch
            {
                Wolverine.Runtime.Routing.RoutingScope.Type => descriptor.Name.Equals(subscription.Match, StringComparison.OrdinalIgnoreCase) ||
                                                               descriptor.FullName.Equals(subscription.Match, StringComparison.OrdinalIgnoreCase),
                Wolverine.Runtime.Routing.RoutingScope.TypeName => descriptor.FullName.Equals(subscription.Match, StringComparison.OrdinalIgnoreCase),
                Wolverine.Runtime.Routing.RoutingScope.Namespace => descriptor.FullName.StartsWith(subscription.Match + ".", StringComparison.OrdinalIgnoreCase),
                Wolverine.Runtime.Routing.RoutingScope.Assembly => descriptor.AssemblyName.Equals(subscription.Match, StringComparison.OrdinalIgnoreCase),
                Wolverine.Runtime.Routing.RoutingScope.Implements => false,
                _ => true,
            };
        }

        EventModelSliceDescriptor withExternalSystem(EventModelSliceDescriptor slice, ExternalSystemDescriptor system, bool flipPattern)
        {
            if (slice.ExternalSystems.Any(x => x.Name == system.Name && x.Direction == system.Direction)) return slice;

            var systems = slice.ExternalSystems.Concat(new[] { system }).ToList();
            // An external system on the inbound side makes this a translation slice. On the outbound side
            // a slice keeps its own pattern (a command slice that also notifies Stripe is still a command
            // slice) unless it is a pure relay — no aggregate, no events of its own.
            // "Still a plain command slice" is null (a slice from another source) or Command. GH-6553: a pattern the
            // handler declares with [SlicePattern] is never flipped.
            var declared = declaredPatterns != null && declaredPatterns.ContainsKey(slice.Name);
            var pattern = !declared && (flipPattern || (slice.AggregateTypes.Count == 0 && slice.EmittedEvents.Count == 0 &&
                                                        slice.Pattern is null or SlicePattern.Command))
                ? SlicePattern.Translation
                : slice.Pattern;

            return slice with { ExternalSystems = systems, Pattern = pattern };
        }
    }

    /// <summary>
    ///     An RPC whose generated wrapper forwards its request to the message bus <em>is</em> the trigger of
    ///     that message's slice — stamp the gRPC trigger onto it, or add a trigger-only slice when no
    ///     handler chain exists for the request type in this process.
    /// </summary>
    internal static EventModelDescriptor ApplyGrpcTriggers(EventModelDescriptor model, IGrpcEndpointManifest? grpc)
    {
        if (grpc is null || grpc.Endpoints.Count == 0) return model;

        var slices = model.Slices.ToList();
        foreach (var endpoint in grpc.Endpoints.OrderBy(x => x.ServiceName + "::" + x.MethodName, StringComparer.Ordinal))
        {
            var origin = GrpcOriginFor(endpoint);

            var index = slices.FindIndex(x => x.CommandType?.FullName == endpoint.RequestType.FullName);
            if (index >= 0)
            {
                slices[index] = withGrpcTrigger(slices[index], origin);
            }
            else
            {
                slices.Add(grpcTriggerOnlySlice(endpoint, origin));
            }
        }

        return model with { Slices = slices };
    }

    /// <summary>
    ///     GH-4000: the Event Model slice for one gRPC RPC, so the descriptor for that RPC can carry the
    ///     slice next to the method rather than leaving a consumer to find it in the assembled model. The
    ///     RPC forwards its request to the bus, so the slice is the <em>forwarded message's</em> slice with
    ///     the RPC stamped on as its trigger — or, when nothing in this process handles that message, the
    ///     trigger-only slice the assembled model would carry for it.
    /// </summary>
    /// <param name="endpoint">The discovered RPC.</param>
    /// <param name="options">The Wolverine options, so the forwarded message's handler chain can be found. Null yields the trigger-only slice.</param>
    public static EventModelSliceDescriptor ForGrpcEndpoint(GrpcEndpointDescriptor endpoint, WolverineOptions? options)
    {
        var origin = GrpcOriginFor(endpoint);

        // the same chain, chosen the same way, that Describe() would have turned into the slice
        // ApplyGrpcTriggers then stamps: first match in model order wins
        var slice = options is null
            ? null
            : DescribedSlices(options, Array.Empty<DomainAssignmentDescriptor>())
                .FirstOrDefault(x => x.Chain.MessageType.FullName == endpoint.RequestType.FullName).Slice;

        return slice is null
            ? grpcTriggerOnlySlice(endpoint, origin)
            : withGrpcTrigger(slice, origin);
    }

    internal static PublisherOrigin GrpcOriginFor(GrpcEndpointDescriptor endpoint) => new()
    {
        GrpcService = endpoint.ServiceName,
        GrpcMethod = endpoint.MethodName,
        Label = $"{endpoint.ServiceName}/{endpoint.MethodName}"
    };

    private static EventModelSliceDescriptor withGrpcTrigger(EventModelSliceDescriptor slice, PublisherOrigin origin)
        => slice with
        {
            TriggerKind = TriggerKind.Grpc,
            TriggerOrigin = slice.TriggerOrigin ?? origin,
            // An RPC is an inbound request somebody made, exactly as an HTTP route is: a Command. GH-6553: the slice
            // behind it is derived off a message handler chain, which is already a Command unless its handler
            // declares a pattern with [SlicePattern], and a declared pattern always wins -- a Query, which gRPC has
            // no GET to tell apart from a write (GH-4975), or anything else.
            Pattern = slice.Pattern ?? SlicePattern.Command
        };

    private static EventModelSliceDescriptor grpcTriggerOnlySlice(GrpcEndpointDescriptor endpoint, PublisherOrigin origin)
        => new(
            EventModelRoles.DisplayNameFor(endpoint.RequestType),
            // GH-4181: TriggerLabel unclaimed, for the same reason EventModelRoles.Describe leaves it
            // unclaimed -- this slice sets the origin two lines down, so claiming the label as well only
            // duplicated the origin onto the Derived rung and beat any label an overlay declared
            null,
            null,
            JasperFx.Descriptors.TypeDescriptor.For(endpoint.RequestType),
            // The user's proto-first stub or code-first contract type, and the RPC method on it -- never the
            // generated service wrapper. Nothing in this process handles the forwarded message, so the RPC is
            // the only code there is to navigate to.
            JasperFx.Descriptors.TypeDescriptor.For(endpoint.HandlerType),
            Array.Empty<JasperFx.Descriptors.TypeDescriptor>(),
            Array.Empty<JasperFx.Descriptors.TypeDescriptor>(),
            Array.Empty<JasperFx.Descriptors.TypeDescriptor>())
        {
            Pattern = SlicePattern.Command,
            HandlerMethod = endpoint.MethodName,
            TriggerKind = TriggerKind.Grpc,
            TriggerOrigin = origin
        };

    /// <summary>
    ///     Model-wide derivations that need every slice at once. Today there are none left: kept as the one place
    ///     both Wolverine sources finish a model, so a future model-wide rule has somewhere to go.
    /// </summary>
    /// <remarks>
    ///     GH-6553: this used to promote a message handler's slice to <see cref="SlicePattern.Automation" /> when
    ///     another slice of the application produced its message (GH-4387, GH-6373). Automation is now only ever
    ///     declared, never inferred, so a message handler is a <see cref="SlicePattern.Command" /> unless
    ///     <c>[SlicePattern]</c> or a declared Event Model says otherwise, and a declared Command produced by another
    ///     handler no longer raises a disagreement that only an attribute could silence.
    /// </remarks>
    public static EventModelDescriptor FinishModel(EventModelDescriptor model) => model;
}
