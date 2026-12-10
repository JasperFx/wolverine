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

        // GH-4829: the domain policies the declared models carry decide each slice's Domain
        var domains = await EventModelSliceDomains.DeclaredAssignmentsAsync(services, token).ConfigureAwait(false);

        // GH-6005: the store's tag registry, and reflection where the runtime can do it
        return Describe(options, services.GetService<IGrpcEndpointManifest>(), domains, EventModelDerivation.For(services));
    }

    /// <summary>
    ///     Describe every message handler chain on the runtime's handler graph as an Event Model slice.
    /// </summary>
    public static EventModelDescriptor Describe(IWolverineRuntime runtime, IGrpcEndpointManifest? grpc = null)
        => Describe(runtime.Options, grpc);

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

        foreach (var (chain, slice) in DescribedSlices(options, domains, derivation))
        {
            slices.Add(slice);

            knownTypes.TryAdd(chain.MessageType.FullName!, chain.MessageType);
            foreach (var call in chain.Handlers)
            foreach (var variable in call.Creates)
            {
                if (variable.VariableType.FullName is { } fullName) knownTypes.TryAdd(fullName, variable.VariableType);
            }

            // a sticky handler chain is bound to these listeners — that is what makes a listener the
            // trigger of this slice (GH-3989)
            if (chain.Endpoints.Count > 0)
            {
                if (!stickyEndpoints.TryGetValue(slice.Name, out var uris))
                {
                    uris = new HashSet<Uri>();
                    stickyEndpoints[slice.Name] = uris;
                }

                foreach (var endpoint in chain.Endpoints) uris.Add(endpoint.Uri);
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
        model = ApplyExternalSystems(model, options, stickyEndpoints, knownTypes, includeInbound: true);
        model = ApplyExternalEvents(model, options, stickyEndpoints);

        // GH-4425: stamped LAST, after every rewrite above, so none of them can drop it.
        return StampOrigin(FinishModel(model), SourceSubject);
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
            // GH-6373: a cron schedule is the textbook Automation, from the trigger, exactly as a TimeoutMessage is
            // in EventModelRoles. It used to change the trigger and leave the pattern unclaimed, so a cron-fired
            // handler came out with no pattern while a timeout-fired one came out an Automation
            Pattern = SlicePattern.Automation,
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
        bool includeInbound = true)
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
                slices[i] = withExternalSystem(slice, new ExternalSystemDescriptor(name, ExternalSystemDirection.Inbound, uri), flipPattern: true)
                    with
                    {
                        TriggerLabel = slice.TriggerLabel ?? label,
                        TriggerKind = TriggerKind.External,
                        TriggerOrigin = slice.TriggerOrigin ?? new PublisherOrigin { Label = label }
                    };
            }

            if (!matched)
            {
                // Nothing binds the listener to a slice — there is still a boundary to render
                slices.Add(new EventModelSliceDescriptor(
                    endpoint.EndpointName,
                    $"{name} → {endpoint.EndpointName}",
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

        static EventModelSliceDescriptor withExternalSystem(EventModelSliceDescriptor slice, ExternalSystemDescriptor system, bool flipPattern)
        {
            if (slice.ExternalSystems.Any(x => x.Name == system.Name && x.Direction == system.Direction)) return slice;

            var systems = slice.ExternalSystems.Concat(new[] { system }).ToList();
            // An external system on the inbound side makes this a translation slice. On the outbound side
            // a slice keeps its own pattern (a command slice that also notifies Stripe is still a command
            // slice) unless it is a pure relay — no aggregate, no events of its own.
            // GH-4387: a message-handler slice leaves Pattern unclaimed, so "still a plain command slice"
            // is now null OR Command.
            var pattern = flipPattern || (slice.AggregateTypes.Count == 0 && slice.EmittedEvents.Count == 0 &&
                                          slice.Pattern is null or SlicePattern.Command)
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
            // GH-4387: the slice behind an RPC is derived off a message handler chain, which no longer
            // claims Pattern. An RPC is an inbound request somebody made, exactly as an HTTP route is, so
            // the trigger answers the question the handler signature could not.
            // GH-4395: unconditionally, so a [SlicePattern] on the handler behind the RPC fills no gap
            // here -- the trigger outranks a declaration, the same as an HTTP route's derived pattern does.
            // GH-4975: except a Query. An RPC says somebody asked, which rules out an Automation but not a
            // read, and gRPC has no GET to tell a read from a write; a handler declared
            // [SlicePattern(SlicePattern.Query)] is the one evidence there is. Inferring a read from "returns
            // a reply and appends nothing" would call every imperative EF write a Query.
            Pattern = slice.Pattern == SlicePattern.Query ? SlicePattern.Query : SlicePattern.Command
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
    ///     Model-wide derivations that need every slice at once: a slice whose command only ever arrives
    ///     because <em>another</em> slice hands it off is an <see cref="SlicePattern.Automation" /> — the
    ///     "when X, do Y" reaction — not a command slice.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         GH-4387: this is the evidence that lets the derived rung claim <c>Pattern</c> for a message
    ///         handler, which <see cref="EventModelRoles.Describe(IChain, EventModelSliceSeed)" /> otherwise leaves unclaimed because a
    ///         handler signature cannot tell a Command from an Automation. Here the <em>model</em> can:
    ///         nothing else in this application originates the message.
    ///     </para>
    ///     <para>
    ///         <b>The return shape does not matter</b> (GH-6373). A producer counts whether it returns the message
    ///         as a single value, a nullable, a <c>Task</c> of one, a tuple member, a <c>DeliveryMessage&lt;T&gt;</c>
    ///         or a typed collection (<c>IEnumerable&lt;T&gt;</c>, <c>T[]</c>, <c>List&lt;T&gt;</c>,
    ///         <c>IAsyncEnumerable&lt;T&gt;</c>). The collection used to be read as an untyped event collection, so a
    ///         handler whose commands arrived as a sequence was left unclaimed while an otherwise identical one fed a
    ///         single command was promoted. What is still invisible is a message sent through <c>IMessageBus</c>, put
    ///         in <c>OutgoingMessages</c>, or returned from an HTTP endpoint or gRPC service (another source), unless
    ///         the sending handler declares it with <c>[Sends]</c> or <c>[Schedules]</c> (GH-6409); the whole rule, with
    ///         the triggers and the declaration ahead of it, is on <c>SlicePatternAttribute</c>.
    ///     </para>
    ///     <para>
    ///         <b>An emitted event and a cascaded message count the same.</b> The distinction the pattern
    ///         turns on is "did a person ask for this, or did the system react", and a message that only
    ///         reaches a handler because another handler returned it is a reaction either way. Reading only
    ///         <c>EmittedEvents</c> meant an application with no event sourcing at all — the shape of the
    ///         <c>Quickstart</c> sample, and of most Wolverine services — derived no pattern on any slice.
    ///     </para>
    ///     <para>
    ///         <b>Only a message-handler trigger is promoted.</b> An HTTP route, a gRPC RPC or a named
    ///         listener already names its initiator, and a person invoking a route that some handler also
    ///         cascades has not thereby made the route an automation. A slice whose only producer is
    ///         <em>itself</em> is a loop, which says nothing about how the message first arrives.
    ///     </para>
    ///     <para>
    ///         <b>A declared pattern is never promoted.</b> <see cref="EventModelRoles.Describe(IChain, EventModelSliceSeed)" /> leaves a
    ///         message-handler slice's pattern unclaimed unless the handler declares one with
    ///         <c>[SlicePattern]</c> (GH-4395), so a pattern already on such a slice here is a declaration. It
    ///         answers the very question this rule infers -- a message another slice cascades may also arrive
    ///         from outside the model -- so it stands.
    ///     </para>
    /// </remarks>
    public static EventModelDescriptor FinishModel(EventModelDescriptor model)
    {
        // GH-4419. This used to carry a private copy of the join: a dictionary of every emitted event and
        // published message, keyed on FullName, mapped to the slices producing it. That computation is
        // EventModelLinks.Compute upstream (jasperfx#823), exposed as EventModelDescriptor.Links and
        // recomputed on every read — so re-basing on it means the pattern derived here and the arrow a
        // viewer draws can never disagree.
        //
        // BOTH trigger kinds count, not only EventTriggers. Upstream splits the join in two: an emitted
        // event yields EventTriggers, a cascaded message yields MessageTriggers. The question this rule
        // turns on has always been "did a person ask for this, or did the system react", and a cascaded
        // message answers it the same way an emitted event does. Reading only EventTriggers would
        // un-classify every message-cascade automation — including an application with no event sourcing
        // at all, which is the shape of most Wolverine services and of the Quickstart sample.
        //
        // Two guards are gone from here because the links already enforce them: a slice never links to
        // itself upstream, so a slice that merely re-publishes what it handles still cannot promote
        // itself; and the To end is matched on the consuming slice's CommandType *or* TriggerType, so the
        // CommandType null-check is subsumed. Matching TriggerType too is a deliberate widening — it
        // cannot fire for a purely Wolverine-derived model, where TriggerType is never stamped, but it
        // does once an overlay or a spec has contributed one to the same merged model.
        var triggered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in model.Links)
        {
            if (link.Kind is EventModelLinkKind.EventTriggers or EventModelLinkKind.MessageTriggers)
            {
                triggered.Add(link.ToSlice);
            }
        }

        if (triggered.Count == 0) return model;

        var slices = model.Slices.Select(promote).ToList();

        return model with { Slices = slices };

        EventModelSliceDescriptor promote(EventModelSliceDescriptor slice)
        {
            if (slice.TriggerKind != TriggerKind.MessageHandler) return slice;
            if (slice.Pattern is not null) return slice; // GH-4395: declared with [SlicePattern]
            if (!triggered.Contains(slice.Name)) return slice;

            return slice with { Pattern = SlicePattern.Automation };
        }
    }
}
