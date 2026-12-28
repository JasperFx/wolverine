using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx.CodeGeneration.Frames;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Tags;
using Wolverine.Attributes;
using Wolverine.Persistence;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Configuration.EventModeling;

/// <summary>
///     The non-derivable half of a slice — what the chain's <em>kind</em> knows and its handler
///     signature does not: the slice name, how the slice is triggered, the inbound command and the
///     handler type. <see cref="EventModelRoles.Describe(IChain, EventModelSliceSeed)" /> derives everything else off the chain.
/// </summary>
/// <param name="SliceName">Display name of the slice — also the merge key across sources (GH-3988).</param>
/// <param name="TriggerKind">What starts the slice — a message handler, an HTTP request, a gRPC call.</param>
/// <param name="TriggerOrigin">Structured trigger detail (route + verb, service + method), when there is one.</param>
/// <param name="CommandType">The inbound message / request type, when there is one.</param>
/// <param name="HandlerType">The handler or endpoint type that processes it.</param>
public sealed record EventModelSliceSeed(
    string SliceName,
    TriggerKind TriggerKind,
    PublisherOrigin? TriggerOrigin,
    Type? CommandType,
    Type? HandlerType)
{
    /// <summary>
    ///     The method on <see cref="HandlerType" /> that handles the command -- the user's <c>Handle</c> /
    ///     <c>Consume</c> / endpoint method, never the generated <c>MessageHandler</c> / <c>HttpHandler</c>
    ///     override. Its name becomes <see cref="EventModelSliceDescriptor.HandlerMethod" />, so a viewer can
    ///     navigate from a slice to the code that implements it.
    /// </summary>
    public MethodInfo? HandlerMethod { get; init; }

    /// <summary>
    ///     The chain's response type, when it has one an HTTP resource, a gRPC response. A response is
    ///     never an emitted event or a published message, so it is excluded from the return values
    ///     <see cref="EventModelRoles.Describe(IChain, EventModelSliceSeed)" /> classifies. Null for chains that have no response concept.
    /// </summary>
    public Type? ResponseType { get; init; }

    /// <summary>
    ///     True when the first return value of the primary handler call <em>is</em> the response
    ///     (Wolverine.HTTP's convention), so that variable is skipped even when its type cannot be
    ///     named up front.
    /// </summary>
    public bool FirstReturnValueIsResponse { get; init; }

    /// <summary>
    ///     True for a read-only trigger — an HTTP <c>GET</c> / <c>HEAD</c>. A query chain that writes
    ///     nothing is a <see cref="SlicePattern.Query" /> slice reading its response type
    ///     (<see cref="EventModelSliceDescriptor.ReadsFrom" />) — GH-4975.
    /// </summary>
    public bool IsQuery { get; init; }

    /// <summary>
    ///     GH-6005 (jasperfx#1298). The authorization roles the trigger requires of whoever invokes it, read
    ///     off the endpoint's authorization metadata by the source that knows the trigger (Wolverine.HTTP's
    ///     <c>[Authorize(Roles = "...")]</c>). They become the slice's <see cref="EventModelSliceDescriptor.Actor" />.
    /// </summary>
    public IReadOnlyList<string> RequiredRoles { get; init; } = Array.Empty<string>();

    /// <summary>
    ///     GH-6903. The names of the trigger's route parameters, for an HTTP endpoint. An <c>[Entity]</c> parameter
    ///     looks for its identity in the route before the request body, so a name the route supplies is not a member of
    ///     the command, and the slice records no <see cref="EventModelSliceDescriptor.ReadKeys" /> entry for it.
    /// </summary>
    public IReadOnlyList<string> RouteParameters { get; init; } = Array.Empty<string>();
}

/// <summary>
///     Derives a chain's Event Modeling roles — aggregates, emitted events, read models, published
///     messages, slice pattern — from what the chain already knows about itself, and writes them
///     as a JasperFx <see cref="EventModelSliceDescriptor" /> (GH-3988; jasperfx#687).
/// </summary>
/// <remarks>
///     <para>
///         <b>Everything here is derived, never declared</b> (Spec Driven Development decision D2). The
///         roles come from two places: the chain's <see cref="IChain.Tags" /> — where the shared aggregate
///         handler workflow (<c>AggregateHandling</c>) and the DCB workflow (<c>BoundaryHandling</c>) record
///         what they loaded when the chain was customised — and the handler signature itself, so that a chain
///         whose code has not been generated yet (Dynamic code generation assembles chains lazily) still
///         reports the same roles. The two agree; the reflection walk is the one that cannot be late.
///     </para>
///     <para>
///         <b>Out of scope by decision of record:</b> imperative <c>session.Events.Append(...)</c> inside a
///         handler body is invisible at runtime — only <em>declarative</em> returns (typed events, the
///         store's <c>Events</c> collection, <c>EventsToAppend</c>, <c>IStorageAction</c>) can be read here.
///         CritterWatch's Roslyn source generator stays in place for exactly that case; it is not solved
///         here, and this class does not try to.
///     </para>
/// </remarks>
public static class EventModelRoles
{
    /// <summary>
    ///     How a message or request type is named on the Event Model canvas. GH-4205.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <see cref="Type.Name" /> spells a generic in CLR notation, so an <c>IEvent&lt;ClaimReleased&gt;</c>
    ///         relay handler minted a slice labelled <c>IEvent`1</c> — unreadable, and identical for every
    ///         closed form of the same open generic. <c>ShortNameInCode()</c> renders it as source would.
    ///     </para>
    ///     <para>
    ///         Deliberately only for generics. A slice name is also the <b>merge key</b> across model
    ///         sources (GH-3988), and <c>ShortNameInCode()</c> prefixes a nested type with its declaring
    ///         type — so applying it everywhere would rename every slice whose message is a nested class,
    ///         for no gain. Every source that names a slice has to agree on this, or the same message
    ///         reached through a handler and through HTTP would stop merging into one slice.
    ///     </para>
    /// </remarks>
    public static string DisplayNameFor(Type type)
    {
        return type.IsGenericType ? type.ShortNameInCode() : type.Name;
    }

    /// <summary>
    ///     Describe a message handler chain. The slice is named for the message type, triggered by a
    ///     message handler — or by the job scheduler for a <see cref="TimeoutMessage" /> — and the
    ///     command is the message type itself.
    /// </summary>
    public static EventModelSliceDescriptor ForHandlerChain(HandlerChain chain)
        => ForHandlerChain(chain, EventModelDerivation.Default);

    /// <summary>
    ///     Describe a message handler chain with the store's tag registry and the describe-time options in
    ///     <paramref name="derivation" /> (GH-6005).
    /// </summary>
    public static EventModelSliceDescriptor ForHandlerChain(HandlerChain chain, EventModelDerivation derivation)
    {
        var triggerKind = chain.MessageType.CanBeCastTo<TimeoutMessage>()
            ? TriggerKind.JobScheduler
            : TriggerKind.MessageHandler;

        // The user's handler class and method -- never the generated MessageHandler subclass
        var handler = chain.Handlers.FirstOrDefault();

        return Describe(chain, new EventModelSliceSeed(
            DisplayNameFor(chain.MessageType),
            triggerKind,
            null,
            chain.MessageType,
            handler?.HandlerType)
        {
            HandlerMethod = handler?.Method
        }, derivation);
    }

    /// <summary>
    ///     Derive the roles for any chain — message handler, HTTP endpoint, gRPC service — from its
    ///     handler calls, its tags and the supplied <paramref name="seed" />.
    /// </summary>
    public static EventModelSliceDescriptor Describe(IChain chain, EventModelSliceSeed seed)
        => Describe(chain, seed, EventModelDerivation.Default);

    /// <summary>
    ///     GH-6005. The messages a chain <em>schedules</em> rather than publishes outright: the <c>T</c> of every
    ///     <see cref="ScheduledMessage{T}" /> it returns, and every <see cref="TimeoutMessage" /> it returns. The
    ///     slice handling such a message is fired by the scheduler, which its
    ///     <see cref="EventModelSliceDescriptor.Schedule" /> records.
    /// </summary>
    public static IReadOnlyList<Type> ScheduledMessagesOf(IChain chain, EventModelSliceSeed seed)
        => derive(chain, seed, EventModelDerivation.Default).Roles.ScheduledMessages.ToList();

    /// <summary>
    ///     GH-6005. Every type a chain's slice names -- its command, the aggregates and models it loads, what it
    ///     emits, publishes, reads and produces, and its response -- so the fields of each can be reflected into
    ///     <see cref="EventModelDescriptor.Shapes" /> (jasperfx#1299). Since jasperfx#1371 also the events each of its
    ///     aggregates applies: the events in the stream.
    /// </summary>
    public static IReadOnlyList<Type> ReferencedTypes(IChain chain, EventModelSliceSeed seed)
    {
        var roles = derive(chain, seed, EventModelDerivation.Default).Roles;
        var types = new List<Type>();

        void add(Type? type)
        {
            if (type is not null && !types.Contains(type)) types.Add(type);
        }

        add(seed.CommandType);
        foreach (var type in roles.AllTypes()) add(type);
        if (seed.ResponseType is { } response && response != typeof(void)) add(readModelOf(response));

        // jasperfx#1371: the events the aggregates' streams hold, which the chain appends through the stream or the
        // aggregate applies, though no signature names them
        foreach (var aggregate in roles.AggregateKinds.Keys.ToList())
        {
            foreach (var applied in AppliedEventTypesOf(aggregate)) add(applied);
        }

        return types;
    }

    /// <summary>
    ///     Derive the roles for any chain with the store's tag registry and the describe-time options in
    ///     <paramref name="derivation" /> (GH-6005).
    /// </summary>
    public static EventModelSliceDescriptor Describe(IChain chain, EventModelSliceSeed seed, EventModelDerivation derivation)
        => derive(chain, seed, derivation).Slice;

    // GH-6568. Two codes for one call, type.Closes(typeof(IStorageAction<>)) over each returned type: the Roslyn analyzer
    // reports the return value of typedElementOf() / IEnumerator.Current as IL2072, while ILC cannot follow the value
    // through the array of returned types at all and reports IL2062 for the same line. This used to suppress IL2067,
    // which neither of them raises here, so ILC's IL2062 reached every Native AOT publish.
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Diagnostic only. Reached at runtime in a native image too, through MessageHandlerDescriptor, but it only describes the chain: Closes() reads the interface list of a handler method's return type, a type the handler's own signature names. Should the trimmer drop an interface, the slice is described less precisely; nothing fails.")]
    [UnconditionalSuppressMessage("Trimming", "IL2062",
        Justification = "Diagnostic only. Reached at runtime in a native image too, through MessageHandlerDescriptor, but it only describes the chain: Closes() reads the interface list of a handler method's return type, a type the handler's own signature names. Should the trimmer drop an interface, the slice is described less precisely; nothing fails.")]
    private static (EventModelSliceDescriptor Slice, RoleSet Roles) derive(IChain chain, EventModelSliceSeed seed,
        EventModelDerivation derivation)
    {
        var roles = new RoleSet();

        readTags(chain, roles);

        foreach (var call in chain.HandlerCalls())
        {
            readSignature(chain, call, roles);
        }

        // GH-7025. Whatever a handler of an event-sourced saga -- an EventSourcedActor is one -- returns is appended to the
        // saga's own stream (EventSourcedSagaReturnActionSource), unless it is a message Wolverine sends itself: an
        // OutgoingMessages, a DeliveryMessage<T> or a TimeoutMessage, which are read as published below. Nothing on the
        // signature says so, so the returned events were read as cascaded messages and asked about their delivery
        if (chain is SagaChain { IsEventSourced: true })
        {
            roles.IsEventSourced = true;
        }

        // GH-6373. A collection whose element type is one concrete message or event -- IEnumerable<RollAvailability>,
        // RollAvailability[], List<T>, IAsyncEnumerable<T> -- names that type as plainly as a single return value does,
        // so it is read as one. It used to count as an untyped event collection: the element type was lost, and a
        // handler cascading its commands as a sequence produced nothing the model could link, so the handler of those
        // commands was promoted to Automation or not depending only on the shape its producer returned them in. The
        // chain's signature (an aggregate, a [DcbModel], a stream) still decides whether the elements are events or
        // cascaded messages, as it does for a single return value.
        //
        // No tuple of (returned, element) here on purpose: a ValueTuple field carries no trim annotation, so the type
        // read back out of one fails Closes()'s DynamicallyAccessedMembers(Interfaces) requirement (IL2077 on net11.0).
        // typedElementOf() is called where the type is used instead, which is the return-value flow (IL2072) this
        // method already suppresses for return types that come from handler discovery.
        var eventSourcedBySignature = roles.IsEventSourced;
        var returnTypes = returnedTypes(chain, seed).ToArray();

        // A return value that is a collection-of-events — the store's Events, EventsToAppend, any
        // IEnumerable<object> — says "this handler appends events" even though the element types
        // cannot be read off it. That is enough to classify the chain, so the other return values
        // are read as events rather than as cascaded messages. A typed collection says so only on a chain
        // its signature already makes event sourced: anywhere else Wolverine cascades its elements as messages.
        var returnsEventCollection = returnTypes.Any(x =>
            typedElementOf(x) is null ? isUntypedEventCollection(x) : eventSourcedBySignature);
        if (returnsEventCollection)
        {
            roles.IsEventSourced = true;
        }

        // GH-4386. StartStream / AppendEvents are ISideEffectAware, so isEventOrMessageCandidate
        // rejects them and the chain was not even recorded as appending events. It plainly does.
        // Kept apart from IsEventSourced on purpose: this says nothing about how the chain's OTHER
        // return values should read, and folding it in would flip a cascaded message of a handler
        // that only starts a stream into an emitted event of it.
        if (returnTypes.Any(isEventAppendingSideEffect))
        {
            roles.AppendsThroughSideEffect = true;
        }

        // GH-7025: a NotFound method of an event-sourced saga has no stream to append to, so what only it returns is sent
        var sentByNotFound = chain is SagaChain { IsEventSourced: true } ? returnedOnlyByNotFound(chain) : [];

        foreach (var returned in returnTypes)
        {
            var element = typedElementOf(returned);
            if (element is null && isUntypedEventCollection(returned)) continue;
            var type = element ?? returned;

            if (type.Closes(typeof(IStorageAction<>)))
            {
                // Store / Insert / Update / Delete of a document: the slice *produces* that read model
                roles.ReadModels.Add(type.GetGenericArguments()[0]);
                continue;
            }

            // GH-6005. A DeliveryMessage<T> -- ScheduledMessage<T>, DelayedFor(), ToDestination() -- is a
            // published T wrapped in delivery options, and a TimeoutMessage is itself the message, sent to
            // this application on a delay. Both are ISendMyself, which the candidate test below rejects as
            // "a return type", so they were invisible to the model. The scheduled ones are remembered apart,
            // because the slice that handles one is fired by the scheduler.
            if (genericArgumentOf(type, typeof(DeliveryMessage<>)) is { } delivered)
            {
                roles.PublishedMessages.Add(delivered);
                if (genericArgumentOf(type, typeof(ScheduledMessage<>)) is not null) roles.ScheduledMessages.Add(delivered);
                continue;
            }

            if (type.CanBeCastTo<TimeoutMessage>() && !type.IsAbstract)
            {
                roles.PublishedMessages.Add(type);
                roles.ScheduledMessages.Add(type);
                continue;
            }

            if (!isEventOrMessageCandidate(type)) continue;

            // GH-4204. "This chain is event sourced" does not mean "everything it returns is an event".
            // A handler holding an IEventStream<T> appends imperatively INTO the stream, so its return
            // value is a reply or a cascaded message -- Stoat's ClaimResult, for one, was being reported
            // as an emitted event of the slice. A chain that returns an untyped event collection is the
            // opposite case and keeps the old reading: the element types cannot be read off the
            // collection, so the other return values are the events.
            if (roles.IsEventSourced && (returnsEventCollection || !roles.AppendsThroughStream) && !sentByNotFound.Contains(returned))
            {
                roles.EmittedEvents.Add(type);
            }
            else
            {
                roles.PublishedMessages.Add(type);
            }
        }

        // GH-6553. The pattern, first match wins:
        //
        //   1. A declaration: [SlicePattern] on the handler or endpoint method, else on its type. A declared pattern
        //      always wins, whatever the trigger, and a model that declares the slice's pattern wins over all of this
        //      in the merge (EventModelSliceAlignment.AlignDeclaredPatterns).
        //   2. An HTTP GET (or HEAD): a Query, by the verb.
        //   3. Everything else -- any other HTTP verb, a message handler, a TimeoutMessage, a gRPC RPC: a Command.
        //
        // An inbound external system then makes the slice a Translation (WolverineEventModelSource.ApplyExternalSystems),
        // unless rule 1 declared it otherwise. Automation is never inferred: a handler is an Automation only when
        // something declares it so. Before 7.2 a message handler left the pattern unclaimed (GH-4387) and was promoted
        // to Automation when another handler produced its message (GH-6373), and a TimeoutMessage or a cron schedule
        // was an Automation from its trigger. A model declaring such a slice a Command then needed [SlicePattern] on the
        // handler as well to silence the disagreement.
        SlicePattern? pattern = SlicePattern.Command;
        if (DeclaredPatternOf(chain) is { } declared)
        {
            pattern = declared;
        }
        else if (seed.IsQuery)
        {
            // GH-4975 (jasperfx#1003). A read-only trigger is a Query slice, not a View: it READS its
            // response's read model, aggregate or document, it does not produce it. The View that does
            // produce it -- usually a projection -- stays its own slice, and the read on ReadsFrom is what
            // links the two (EventModelLinkKind.ReadModelRead). GH-6553: by the verb alone, so a GET that also
            // writes is still a Query, and upstream flags the write as a PatternViolation hotspot.
            pattern = SlicePattern.Query;
        }

        if (pattern == SlicePattern.Query && seed.TriggerKind == TriggerKind.Http &&
            seed.ResponseType is { } response && response != typeof(void))
        {
            roles.ReadsFrom.Add(readModelOf(response));
        }

        // GH-4975. A handler declared [SlicePattern(SlicePattern.Query)] answers InvokeAsync<T>: what it
        // returns is the reply, which it READS, not a message it cascades. Only when the handler writes
        // nothing -- a "query" that appends events keeps them, and upstream flags it as a
        // PatternViolation hotspot rather than this reader hiding it.
        if (pattern == SlicePattern.Query && seed.TriggerKind != TriggerKind.Http && !roles.AppendsEvents &&
            roles.EmittedEvents.Count == 0)
        {
            foreach (var reply in roles.PublishedMessages) roles.ReadsFrom.Add(readModelOf(reply));
            roles.PublishedMessages.Clear();
        }

        // GH-4181. TriggerLabel is deliberately NOT claimed here. Every structural fact a derived
        // trigger knows -- the route and verb, the gRPC service and method -- already rides on
        // TriggerOrigin, losslessly, and a viewer resolves the trigger element from TriggerType /
        // TriggerLabel / TriggerOrigin together. Claiming the label as well duplicated the origin onto
        // the Derived rung, where per-role precedence (jasperfx#703) made it beat any label an overlay
        // declared -- and minted a SourceDisagreement hotspot per labelled route for the privilege.
        // A trigger *label* is a naming concern ("Customer at the ATM"), which is exactly what the SDD
        // decisions reserve for declarations: the code cannot express it. Leaving the role unclaimed
        // means an overlay's label wins by default, because nothing else claims it.
        //
        // GH-6005 (jasperfx#1297, #1298). The consistency boundary, the actor and the descriptions below are
        // read the same way as everything above: off the signature, the chain's tags, the store's registry
        // and the XML documentation file. RejectionReasons is deliberately NOT claimed -- which guard refuses
        // with what message is in the method body, and the derived rung never reads one.
        var handlerType = seed.HandlerType ?? chain.HandlerCalls().FirstOrDefault()?.HandlerType;
        var loadsByTags = handlerType is not null && hasTagQueryLoad(handlerType);
        // GH-6808. [ReadsBoundaryBy] states the tags Load() builds its query from, which the derived rung can't read
        var statedTags = loadsByTags ? readsBoundaryByOf(handlerType!, seed.HandlerMethod) : null;
        var reads = readsOf(seed, roles, derivation, loadsByTags, statedTags);
        var statedTagHotspots = statedTagHotspotsOf(seed, roles, derivation, statedTags);
        var eventTags = eventTagsOf(roles, derivation, loadsByTags);
        var (description, elementDescriptions) = descriptionsOf(seed, roles, derivation);

        var slice = new EventModelSliceDescriptor(
            seed.SliceName,
            null,
            null,
            seed.CommandType is null ? null : TypeDescriptor.For(seed.CommandType),
            seed.HandlerType is null ? null : TypeDescriptor.For(seed.HandlerType),
            roles.EmittedEvents.Select(TypeDescriptor.For).ToList(),
            Array.Empty<TypeDescriptor>(),
            roles.ReadModels.Select(TypeDescriptor.For).ToList())
        {
            Pattern = pattern,
            HandlerMethod = seed.HandlerMethod?.Name,
            TriggerKind = seed.TriggerKind,
            TriggerOrigin = seed.TriggerOrigin,
            AggregateTypes = roles.Aggregates.Select(TypeDescriptor.For).ToList(),
            PublishedMessages = roles.PublishedMessages.Select(TypeDescriptor.For).ToList(),
            // GH-4419. A type the chain both reads and writes appears in BOTH lists, which is correct and
            // is what upstream expects: it renders as one element, not two, and the link computation needs
            // the produce side and the read side named separately to join them at all.
            ReadsFrom = roles.ReadsFrom.Select(TypeDescriptor.For).ToList(),
            // GH-6903 (jasperfx#1429): the command member each [Entity] parameter is loaded by
            ReadKeys = readKeysOf(chain, seed),
            EventTags = eventTags,
            Reads = reads,
            // The actor is named by the roles it needs, because the code knows nothing else about who calls
            // it; a declared persona ("Coordinator") is put back on by EventModelSliceAlignment.AlignActorNames,
            // so the merge compares the roles, which are the finding, not the name.
            Actor = seed.RequiredRoles.Count > 0 ? new ActorDescriptor(string.Join(", ", seed.RequiredRoles), seed.RequiredRoles) : null,
            Description = description,
            ElementDescriptions = elementDescriptions,
        };

        if (statedTagHotspots.Count > 0)
        {
            slice = slice with { Hotspots = slice.Hotspots.Concat(statedTagHotspots).ToList() };
        }

        return (slice, roles);
    }

    private static readonly string[] _tagQueryLoadMethodNames = ["Load", "LoadAsync", "Before", "BeforeAsync"];

    /// <summary>
    ///     Does the handler type declare the <c>Load()</c> / <c>Before()</c> method returning an
    ///     <see cref="EventTagQuery" /> that the DCB workflow calls for its boundary? A signature fact: the
    ///     method's body, which says <em>which</em> tags, is never read.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Handler types come from handler discovery, which already roots them. Diagnostic surface only.")]
    private static bool hasTagQueryLoad(Type handlerType)
        => handlerType.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance)
            .Any(m => _tagQueryLoadMethodNames.Contains(m.Name) &&
                      (m.ReturnType == typeof(EventTagQuery) ||
                       m.ReturnType == typeof(Task<EventTagQuery>) ||
                       m.ReturnType == typeof(ValueTask<EventTagQuery>)));

    /// <summary>
    ///     GH-6005 (jasperfx#1297). What the command reads before it decides, for a slice whose handler loads a
    ///     boundary by tags: the <c>[DcbModel]</c> models (else the write aggregates a tag-loading
    ///     <c>[DeciderFunction]</c> folds), each selected by every consistency tag the command carries -- a
    ///     member whose type the store registered as a tag -- and by every tag the registry binds to the model
    ///     that the command does not carry. The boundary query is computed from these upstream.
    /// </summary>
    private static IReadOnlyList<BoundaryReadDescriptor> readsOf(EventModelSliceSeed seed, RoleSet roles,
        EventModelDerivation derivation, bool loadsByTags, IReadOnlyList<Type>? statedTags)
    {
        if (seed.CommandType is null || !loadsByTags) return Array.Empty<BoundaryReadDescriptor>();

        var models = boundaryModelsOf(roles);
        if (models.Count == 0) return Array.Empty<BoundaryReadDescriptor>();

        if (statedTags is not null) return statedReadsOf(seed.CommandType, models, derivation, statedTags);

        var commandMembers = EventModelTags.TagMembersOf(seed.CommandType, derivation);
        var reads = new List<BoundaryReadDescriptor>();

        foreach (var model in models)
        {
            var type = TypeDescriptor.For(model);

            // GH-6728 (jasperfx#1445): the events the code reads through the boundary are the events the model folds,
            // on every read of it. The tags still come from the command's members, never from Load()'s body
            var fold = BoundaryFoldOf(model);
            BoundaryReadDescriptor withFold(BoundaryReadDescriptor read) => fold.Unknown
                ? read with { DerivedEventTypesUnknown = true }
                : read with { DerivedEventTypes = fold.EventTypes };

            var members = boundaryTagMembersOf(commandMembers, model, fold.Unknown, derivation);
            foreach (var (member, _, tag) in members)
            {
                reads.Add(withFold(new BoundaryReadDescriptor(BoundaryReadKind.Model, type, tag, member)));
            }

            foreach (var registration in derivation.TagTypes.Where(x => x.AggregateType == model))
            {
                if (members.Any(x => x.TagType == registration.TagType)) continue;
                reads.Add(withFold(new BoundaryReadDescriptor(BoundaryReadKind.Model, type, EventTagDescriptor.NameFor(registration.TagType))));
            }
        }

        return reads;
    }

    // The boundary models a tag-loading handler reads: its [DcbModel] models, else the write aggregates it folds
    private static List<Type> boundaryModelsOf(RoleSet roles)
    {
        var models = roles.AggregateKinds.Where(x => x.Value == AggregateKind.BoundaryModel).Select(x => x.Key).ToList();
        if (models.Count == 0)
        {
            models = roles.AggregateKinds
                .Where(x => x.Value is AggregateKind.WriteAggregate or AggregateKind.ConsistentAggregate)
                .Select(x => x.Key)
                .ToList();
        }

        return models;
    }

    /// <summary>
    ///     GH-6808. The <see cref="ReadsBoundaryByAttribute" /> on the handler's <c>Load()</c> / <c>Before()</c> method
    ///     returning the <see cref="EventTagQuery" />, else on the handler method, else on the handler class. Null when
    ///     there is none, which leaves the derived reads as they were.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Handler types come from handler discovery, which already roots them. Diagnostic surface only.")]
    private static IReadOnlyList<Type>? readsBoundaryByOf(Type handlerType, MethodInfo? handlerMethod)
    {
        var onLoad = handlerType.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance)
            .Where(m => _tagQueryLoadMethodNames.Contains(m.Name))
            .Select(m => m.GetCustomAttribute<ReadsBoundaryByAttribute>())
            .FirstOrDefault(x => x is not null);

        var attribute = onLoad ?? handlerMethod?.GetCustomAttribute<ReadsBoundaryByAttribute>() ??
                        handlerType.GetCustomAttribute<ReadsBoundaryByAttribute>();

        return attribute?.TagTypes.Distinct().ToList();
    }

    /// <summary>
    ///     GH-6808. The reads of a handler whose <see cref="ReadsBoundaryByAttribute" /> states the tags: each boundary
    ///     model read by exactly those tags, from the command member of that tag type when it has one, and with no
    ///     member when it doesn't (a command carrying the plain value the tag wraps). Nothing is added from the command's
    ///     other tag members or from the registry, because the attribute says what the query is built from.
    /// </summary>
    private static IReadOnlyList<BoundaryReadDescriptor> statedReadsOf(Type commandType, IReadOnlyList<Type> models,
        EventModelDerivation derivation, IReadOnlyList<Type> statedTags)
    {
        var commandMembers = EventModelTags.TagMembersOf(commandType, derivation);
        var reads = new List<BoundaryReadDescriptor>();

        foreach (var model in models)
        {
            var type = TypeDescriptor.For(model);
            var fold = BoundaryFoldOf(model);
            BoundaryReadDescriptor withFold(BoundaryReadDescriptor read) => fold.Unknown
                ? read with { DerivedEventTypesUnknown = true }
                : read with { DerivedEventTypes = fold.EventTypes };

            foreach (var tagType in statedTags)
            {
                var tag = EventTagDescriptor.NameFor(tagType);
                var members = commandMembers.Where(x => x.TagType == tagType).ToList();
                if (members.Count == 0)
                {
                    reads.Add(withFold(new BoundaryReadDescriptor(BoundaryReadKind.Model, type, tag)));
                    continue;
                }

                foreach (var (member, _, _) in members)
                {
                    reads.Add(withFold(new BoundaryReadDescriptor(BoundaryReadKind.Model, type, tag, member)));
                }
            }
        }

        return reads;
    }

    /// <summary>
    ///     GH-6808. A tag <see cref="ReadsBoundaryByAttribute" /> names that no event a boundary model folds carries
    ///     disagrees with the code's own fold: the query would select events the model never applies. Raised only when
    ///     every folded event's tags can be read, as <see cref="boundaryTagMembersOf" /> decides.
    /// </summary>
    private static IReadOnlyList<HotspotDescriptor> statedTagHotspotsOf(EventModelSliceSeed seed, RoleSet roles,
        EventModelDerivation derivation, IReadOnlyList<Type>? statedTags)
    {
        if (statedTags is null || seed.CommandType is null) return Array.Empty<HotspotDescriptor>();

        var hotspots = new List<HotspotDescriptor>();
        foreach (var model in boundaryModelsOf(roles))
        {
            var folded = boundaryFoldTypesOf(model);
            if (folded.Count == 0) continue;

            var tagsOfFoldedEvents = folded.Select(x => EventModelTags.TagsOf(x, derivation)).ToList();
            if (tagsOfFoldedEvents.Any(x => x.Count == 0)) continue;

            var carried = tagsOfFoldedEvents.SelectMany(x => x).ToHashSet(StringComparer.Ordinal);
            foreach (var tag in statedTags.Select(EventTagDescriptor.NameFor).Where(x => !carried.Contains(x)))
            {
                hotspots.Add(new HotspotDescriptor(HotspotOrigin.SourceDisagreement,
                    $"Boundary of {model.Name} by {tag}: [ReadsBoundaryBy] says Load() reads the boundary by {tag}, but no event {model.Name} folds carries that tag. Correct the attribute or the events the model folds"));
            }
        }

        return hotspots;
    }

    /// <summary>
    ///     GH-6741. Which of the command's tag members the boundary is read by. A command carries every tag-typed member
    ///     it needs for its own purposes (<c>CheckOut(BookingId, GuestEmail)</c> checks the email against the booking),
    ///     and its <c>Load()</c> may build the query from only some of them, which the derived rung cannot read. So when
    ///     the command has more than one tag member, only those the boundary model can be read by count: a tag carried by
    ///     an event the model folds (a <c>[DcbTag]</c> member, a typed tag rule, or the tag the store infers for an
    ///     event with no tags of its own). A member no folded event carries is left out as unknown rather than claimed,
    ///     as GH-6728 leaves an unknown fold. With one tag member, a fold that cannot be listed, a folded event whose tags
    ///     the model cannot read (an untyped tag rule could tag it with anything), or no member that can be told apart,
    ///     the members are read as before.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Boundary model types come from handler discovery, which already roots them. Diagnostic surface only.")]
    private static IReadOnlyList<(string Member, Type TagType, string Tag)> boundaryTagMembersOf(
        IReadOnlyList<(string Member, Type TagType, string Tag)> members, Type model, bool foldUnknown,
        EventModelDerivation derivation)
    {
        if (members.Count <= 1 || foldUnknown) return members;

        var tagsOfFoldedEvents = boundaryFoldTypesOf(model).Select(x => EventModelTags.TagsOf(x, derivation)).ToList();

        // A folded event with no tags the model can read may be tagged by an untyped rule, by anything
        if (tagsOfFoldedEvents.Any(x => x.Count == 0)) return members;

        var carried = tagsOfFoldedEvents.SelectMany(x => x).ToHashSet(StringComparer.Ordinal);

        var evidenced = members.Where(x => carried.Contains(x.Tag)).ToList();
        return evidenced.Count == 0 ? members : evidenced;
    }

    private static readonly string[] _boundaryFoldMethodNames =
        ["Apply", "ApplyAsync", "Create", "CreateAsync", "Evolve", "EvolveAsync", "ShouldDelete", "ShouldDeleteAsync"];

    /// <summary>
    ///     GH-6728 (jasperfx#1445). The event types a DCB boundary model folds, which are the events the code reads
    ///     through its boundary: the event parameter types of its public <c>Apply</c>, <c>Create</c>, <c>Evolve</c> and
    ///     <c>ShouldDelete</c> methods (and their <c>Async</c> forms), instance or static, declared or inherited, with
    ///     <c>IEvent&lt;T&gt;</c> unwrapped to <c>T</c>. The event parameter is the first one that is neither the model
    ///     itself nor a <see cref="CancellationToken" />.
    /// </summary>
    /// <returns>
    ///     The event types, in the order the methods declare them, or <c>Unknown</c> when they cannot be listed: a fold
    ///     over <c>object</c> or a bare <see cref="IEvent" /> (<c>Evolve(object)</c>), over a batch of events (a collection
    ///     parameter), over an interface or abstract event type that stands for events it does not name, or a model with
    ///     none of the methods at all, which something else (a registered projection, a hand-written evolver) folds.
    /// </returns>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Boundary model types come from handler discovery, which already roots them. Diagnostic surface only.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Boundary model types come from handler discovery, which already roots them; Closes() only reads interfaces. Diagnostic surface only.")]
    public static (IReadOnlyList<TypeDescriptor> EventTypes, bool Unknown) BoundaryFoldOf(Type modelType)
    {
        ArgumentNullException.ThrowIfNull(modelType);

        var (types, unknown) = boundaryFold(modelType);
        return unknown ? (Array.Empty<TypeDescriptor>(), true) : (types.Select(TypeDescriptor.For).ToList(), false);
    }

    // GH-6741. The folded event types themselves, empty when they cannot be listed
    private static IReadOnlyList<Type> boundaryFoldTypesOf(Type modelType)
    {
        var (types, unknown) = boundaryFold(modelType);
        return unknown ? Array.Empty<Type>() : types;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Boundary model types come from handler discovery, which already roots them. Diagnostic surface only.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Boundary model types come from handler discovery, which already roots them; Closes() only reads interfaces. Diagnostic surface only.")]
    private static (IReadOnlyList<Type> EventTypes, bool Unknown) boundaryFold(Type modelType)
    {

        var types = new List<Type>();
        var folds = 0;

        foreach (var method in modelType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
        {
            if (!_boundaryFoldMethodNames.Contains(method.Name) || method.DeclaringType == typeof(object)) continue;

            var parameter = method.GetParameters()
                .FirstOrDefault(x => x.ParameterType != modelType && x.ParameterType != typeof(CancellationToken));
            if (parameter is null) continue;

            folds++;
            var eventType = parameter.ParameterType;
            if (eventType.IsGenericType && eventType.GetGenericTypeDefinition() == typeof(IEvent<>))
            {
                eventType = eventType.GetGenericArguments()[0];
            }

            // Evolve(object), Evolve(IEvent), a fold over the whole batch, or an interface standing for many events
            if (eventType == typeof(object) || eventType == typeof(IEvent) || eventType.IsGenericParameter ||
                (eventType != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(eventType)) ||
                eventType.IsInterface || eventType.IsAbstract)
            {
                return (Array.Empty<Type>(), true);
            }

            if (!types.Contains(eventType)) types.Add(eventType);
        }

        return folds == 0 ? (Array.Empty<Type>(), true) : (types, false);
    }

    /// <summary>
    ///     GH-6005 (jasperfx#1297). The tags each emitted event carries. Read whenever the store has a tag
    ///     registry, and for a DCB slice described without one (a host built with no store), where the
    ///     strong-typed identifiers stand in, as they do for <c>scaffold</c>.
    /// </summary>
    private static IReadOnlyList<EmittedEventTags> eventTagsOf(RoleSet roles, EventModelDerivation derivation, bool loadsByTags)
    {
        var dcb = loadsByTags || roles.AggregateKinds.Values.Any(x => x == AggregateKind.BoundaryModel);

        // GH-6189: an event's [DcbTag] members are tags the store writes in any case, registry or not
        var inferred = derivation.TagTypes.Count > 0 || dcb;

        return roles.EmittedEvents
            .Select(e => new EmittedEventTags(TypeDescriptor.For(e),
                inferred ? EventModelTags.TagsOf(e, derivation) : EventModelTags.DeclaredTagsOf(e)))
            .Where(x => x.Tags.Count > 0)
            .ToList();
    }

    /// <summary>
    ///     GH-6005 (jasperfx#1298). The slice's description is its handler type's <c>&lt;summary&gt;</c>, else its
    ///     handler method's; each element's is its own type's. Prose the author wrote, read from the XML
    ///     documentation file; nothing is composed.
    /// </summary>
    private static (string? Description, IReadOnlyList<ElementDescription> Elements) descriptionsOf(
        EventModelSliceSeed seed, RoleSet roles, EventModelDerivation derivation)
    {
        if (!derivation.ReadDocComments) return (null, Array.Empty<ElementDescription>());

        var description = seed.HandlerType is { } handler ? XmlDocComments.SummaryOf(handler) : null;
        description ??= seed.HandlerMethod is { } method ? XmlDocComments.SummaryOf(method) : null;

        var elements = new List<ElementDescription>();
        var described = new HashSet<Type>();
        foreach (var type in new[] { seed.CommandType }.OfType<Type>().Concat(roles.AllTypes()))
        {
            if (!described.Add(type)) continue;
            if (XmlDocComments.SummaryOf(type) is { } text) elements.Add(new ElementDescription(TypeDescriptor.For(type), text));
        }

        return (description, elements);
    }

    /// <summary>The type argument of <paramref name="openType" /> as <paramref name="type" /> or one of its base types closes it, else null.</summary>
    private static Type? genericArgumentOf(Type type, Type openType)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == openType) return current.GetGenericArguments()[0];
        }

        return null;
    }

    /// <summary>
    ///     The aggregate <em>elements</em> behind a chain's <see cref="EventModelSliceDescriptor.AggregateTypes" />
    ///     — one per aggregate type, with the kind the chain uses it as and the events the type applies
    ///     (read off its conventional <c>Apply</c> / <c>Create</c> / <c>ShouldDelete</c> methods).
    /// </summary>
    public static IReadOnlyList<AggregateDescriptor> AggregatesFor(IChain chain)
    {
        var roles = new RoleSet();
        readTags(chain, roles);
        foreach (var call in chain.HandlerCalls())
        {
            readSignature(chain, call, roles);
        }

        return roles.AggregateKinds
            .Select(pair => new AggregateDescriptor(TypeDescriptor.For(pair.Key), pair.Value, AppliedEventsOf(pair.Key)))
            .ToList();
    }

    /// <summary>
    ///     The event types an aggregate applies, read off its conventional <c>Apply</c> / <c>Create</c> /
    ///     <c>ShouldDelete</c> methods (instance or static, <c>IEvent&lt;T&gt;</c> unwrapped). Empty when
    ///     the type uses none of the conventions — a hand-written <c>Evolve(IEvent)</c>, for one.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Aggregate types come from handler discovery, which already roots them. Diagnostic surface only.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Aggregate types come from handler discovery, which already roots them; Closes() only reads interfaces. Diagnostic surface only.")]
    public static IReadOnlyList<TypeDescriptor> AppliedEventsOf(Type aggregateType)
        => AppliedEventTypesOf(aggregateType).Select(TypeDescriptor.For).ToList();

    /// <summary>
    ///     jasperfx#1371. The event types an aggregate applies, as types: the events its stream holds, so their
    ///     fields can be reflected beside the aggregate's. The rules are <see cref="AppliedEventsOf" />'s.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Aggregate types come from handler discovery, which already roots them. Diagnostic surface only.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Aggregate types come from handler discovery, which already roots them; Closes() only reads interfaces. Diagnostic surface only.")]
    public static IReadOnlyList<Type> AppliedEventTypesOf(Type aggregateType)
    {
        var names = new[] { "Apply", "Create", "ShouldDelete" };
        var list = new List<Type>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var method in aggregateType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            if (!names.Contains(method.Name)) continue;
            var parameters = method.GetParameters();
            if (parameters.Length == 0) continue;

            var eventType = parameters[0].ParameterType;
            if (eventType.Closes(typeof(IEvent<>)))
            {
                eventType = eventType.GetGenericArguments()[0];
            }

            if (eventType == typeof(IEvent) || eventType == typeof(object)) continue;

            if (seen.Add(eventType.FullName ?? eventType.Name)) list.Add(eventType);
        }

        return list;
    }

    private static void readTags(IChain chain, RoleSet roles)
    {
        if (chain.Tags.TryGetValue(nameof(AggregateHandling), out var raw))
        {
            switch (raw)
            {
                case AggregateHandling handling:
                    roles.AddWrite(handling.AggregateType, handling.AlwaysEnforceConsistency);
                    break;
                case List<AggregateHandling> list:
                    foreach (var handling in list) roles.AddWrite(handling.AggregateType, handling.AlwaysEnforceConsistency);
                    break;
            }
        }

        if (chain.Tags.TryGetValue("BoundaryHandling", out var boundary) && boundary is BoundaryHandlingTag tag)
        {
            roles.AddBoundary(tag.AggregateType);
        }
    }

    /// <summary>
    ///     GH-6903 (jasperfx#1429). The keyed reads of the slice: for each <c>[Entity]</c> parameter (or an attribute
    ///     deriving from it, such as <c>[Document]</c> or <c>[FromMarten]</c>), the read model it loads, keyed by the
    ///     member of the command that supplies its identity. That member is found by the names <c>[Entity]</c> tries:
    ///     the attribute's argument, then <c>{Type}Id</c>, then <c>Id</c>. A declared keyed read,
    ///     <c>Reads&lt;Inventories, AddItem&gt;(x =&gt; x.ProductId)</c>, that the code keys by another member is then a
    ///     <see cref="HotspotOrigin.SourceDisagreement" /> on <see cref="EventModelRole.ReadKeys" /> in the merged model.
    /// </summary>
    /// <remarks>
    ///     Read off the signature like everything else here, so it matches what <c>[Entity]</c> does at code generation
    ///     by name only: the store's identity type is not known when a model is described, so a member of the right name
    ///     but the wrong type still counts. No key is recorded when the identity does not come from the command: a
    ///     route value, a query string, a header, a claim or a method; a slice with no command type; or an entity the
    ///     store finds by the member it maps as the identity (GH-6552), which only the store knows.
    /// </remarks>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Diagnostic only: reads the public members of the chain's own command type, which handler discovery already roots. Should the trimmer drop one, the slice records no key for that read; nothing fails.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "Diagnostic only: reads the public members of the chain's own command type, which handler discovery already roots. Should the trimmer drop one, the slice records no key for that read; nothing fails.")]
    private static IReadOnlyList<ReadKeyDescriptor> readKeysOf(IChain chain, EventModelSliceSeed seed)
    {
        if (seed.CommandType is not { } command) return Array.Empty<ReadKeyDescriptor>();

        var keys = new List<ReadKeyDescriptor>();
        foreach (var call in chain.HandlerCalls())
        {
            var parameters = call.Method.GetParameters();
            foreach (var parameter in parameters)
            {
                if (parameter.GetCustomAttribute<EntityAttribute>(true) is not { } entity) continue;

                var readModel = TypeDescriptor.For(parameter.ParameterType);
                if (keys.Any(x => EventModelSliceDescriptor.SameType(x.ReadModel, readModel))) continue;

                if (keyMemberOf(entity, parameter, parameters, command, seed) is { } member)
                {
                    keys.Add(new ReadKeyDescriptor(readModel, member) { Message = TypeDescriptor.For(command) });
                }
            }
        }

        return keys;

        static string? keyMemberOf(EntityAttribute entity, ParameterInfo parameter, ParameterInfo[] parameters,
            Type command, EventModelSliceSeed seed)
        {
            if (entity.ValueSource is not (ValueSource.Anything or ValueSource.InputMember)) return null;

            // The names, in the order EntityAttribute.Modify() tries them
            var names = new List<string>();
            if (!string.IsNullOrEmpty(entity.ArgumentName)) names.Add(entity.ArgumentName);
            names.Add(parameter.ParameterType.Name + "Id");
            names.Add("Id");

            foreach (var name in names)
            {
                // An HTTP endpoint looks in the route, then the query string (another parameter of the endpoint method),
                // before the request body, so a name either one supplies is not keyed by the command
                if (seed.TriggerKind == TriggerKind.Http && entity.ValueSource == ValueSource.Anything &&
                    (seed.RouteParameters.Any(x => x.Equals(name, StringComparison.OrdinalIgnoreCase)) ||
                     parameters.Any(x => x != parameter && x.ParameterType != command &&
                                         string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))))
                {
                    return null;
                }

                var member = (MemberInfo?)command.GetProperties()
                                 .FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                             ?? command.GetFields()
                                 .FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (member is not null) return member.Name;
            }

            return null;
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "Handler types and their methods come from handler discovery, which already roots them. Diagnostic surface only.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Handler, message and return types come from handler discovery, which already roots them; Closes() only reads interfaces. Diagnostic surface only.")]
    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "Handler, message and return types come from handler discovery, which already roots them; Closes() only reads interfaces. Diagnostic surface only.")]
    private static void readSignature(IChain chain, MethodCall call, RoleSet roles)
    {
        // GH-4386. [Emits] is a *declaration* this reader honours (GH-6409: with [Sends] and [Schedules]), because the fact it
        // carries cannot be read any other way: the events a handler returns through EventsToAppend,
        // the store's Events collection or StartStream are constructed in the method body, so the
        // element types are erased before reflection ever sees them. Additive — the signature still
        // says everything it can — and read from the method and the handler type alike.
        foreach (var emits in call.Method.GetCustomAttributes<EmitsAttribute>(true)
                     .Concat(call.HandlerType.GetCustomAttributes<EmitsAttribute>(true)))
        {
            foreach (var eventType in emits.EventTypes)
            {
                if (eventType != null) roles.EmittedEvents.Add(eventType);
            }
        }

        // GH-6409. [Sends] and [Schedules]: the messages a handler sends or schedules through IMessageBus, or an
        // actor's ScheduleReminder(), which no signature can carry. Declarations like [Emits], additive, read from the
        // method and the handler type alike. A scheduled message is published too, as a returned ScheduledMessage<T> is
        foreach (var sends in call.Method.GetCustomAttributes<SendsAttribute>(true)
                     .Concat(call.HandlerType.GetCustomAttributes<SendsAttribute>(true)))
        {
            foreach (var messageType in sends.MessageTypes)
            {
                if (messageType != null) roles.PublishedMessages.Add(messageType);
            }
        }

        foreach (var schedules in call.Method.GetCustomAttributes<SchedulesAttribute>(true)
                     .Concat(call.HandlerType.GetCustomAttributes<SchedulesAttribute>(true)))
        {
            foreach (var messageType in schedules.MessageTypes)
            {
                if (messageType == null) continue;
                roles.PublishedMessages.Add(messageType);
                roles.ScheduledMessages.Add(messageType);
            }
        }

        // GH-4914. What JasperFx.Events.SourceGenerator read from the handler's BODY (jasperfx#990): the
        // events appended to an IEventStream<T>, passed to StartStream or put in an EventsToAppend --
        // exactly the shapes whose types the signature erases. Additive like [Emits], which stays the
        // override for an event the generator cannot see (built in a helper, or held as object).
        foreach (var eventType in emittedFromSource(call)) roles.EmittedEvents.Add(eventType);

        // [DeciderFunction] / [AggregateHandler] on the method or the handler type: the aggregate
        // is the one the attribute names, else the one the workflow would infer from the signature
        var decider = call.Method.GetAttribute<DeciderFunctionAttribute>()
                      ?? call.HandlerType.GetAttribute<DeciderFunctionAttribute>();
        if (decider != null)
        {
            var aggregateType = decider.AggregateType ?? tryDetermineAggregateType(chain);
            if (aggregateType != null) roles.AddWrite(aggregateType, decider.AlwaysEnforceConsistency);
        }

        // GH-6648. Storage.AppendEvents<T>() names the aggregate whose stream it appends to, which is what a
        // [WriteModel] T parameter told the model before -- without loading T. Read here with the signature, so
        // AggregatesFor() sees it too. Credited as a write of T, but through AddStreamAppend rather than AddWrite:
        // like the untyped side effect, it must not turn the chain's OTHER return values (a cascaded message beside
        // the append) into emitted events.
        foreach (var created in call.Creates)
        {
            if (aggregateOfTypedAppend(created.VariableType) is { } appendedTo)
            {
                roles.AddStreamAppend(appendedTo);
            }
        }

        foreach (var parameter in call.Method.GetParameters())
        {
            var parameterType = parameter.ParameterType;

            if (parameterType.Closes(typeof(IEventStream<>)))
            {
                // GH-4204: remember that the appends go through the STREAM. Without this the chain is
                // only known to be event sourced, and everything it returns reads as an emitted event --
                // including the reply DTO of an InvokeAsync<T>, which is not an event at all.
                roles.AppendsThroughStream = true;
                roles.AddWrite(parameterType.GetGenericArguments()[0], false);
                continue;
            }

            if (parameter.GetAttribute<WriteModelAttribute>() is { } write)
            {
                roles.AddWrite(parameterType, write.AlwaysEnforceConsistency);
            }
            else if (parameter.HasAttribute<DcbModelAttribute>())
            {
                // GH-6372. [DcbModel] IEventBoundary<T> folds T exactly as [DcbModel] T does (DcbModelAttribute
                // unwraps it the same way), so the model is T, whose Apply methods are the events the boundary
                // reads. Reported as the interface, the model applied no events, and the boundary query fell back
                // to the slice's own emitted events.
                roles.AddBoundary(boundaryModelOf(parameterType));
            }
            else if (parameter.HasAttribute<ReadModelAttribute>())
            {
                roles.AddRead(parameterType);
            }
            else if (parameter.HasAttribute<ReadDcbModelAttribute>())
            {
                // GH-6587. [ReadDcbModel] folds its model from the events the tag query matches, for reading only:
                // no boundary is opened, so it is a read like [ReadModel], never a BoundaryModel. A parameter taking
                // the matched IReadOnlyList<IEvent> reads events rather than a model, so it names nothing here.
                if (parameterType != typeof(IReadOnlyList<IEvent>))
                {
                    roles.AddRead(Nullable.GetUnderlyingType(parameterType) ?? parameterType);
                }
            }
            else if (parameter.HasAttribute<EntityAttribute>())
            {
                // A loaded entity is a read model the slice reads FROM. GH-4419 routes it to ReadsFrom
                // rather than ReadModelTypes: the slice did not produce this document, it read it, and
                // only the read side can be the To end of a ReadModelRead link.
                roles.ReadsFrom.Add(parameterType);
            }
        }
    }

    /// <summary>
    ///     GH-6372. The model a <c>[DcbModel]</c> parameter folds: <c>T</c> for an <see cref="IEventBoundary{T}" />,
    ///     else the parameter's own type, as <see cref="DcbModelAttribute" /> resolves it.
    /// </summary>
    private static Type boundaryModelOf(Type parameterType)
    {
        var type = Nullable.GetUnderlyingType(parameterType) ?? parameterType;
        return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEventBoundary<>)
            ? type.GetGenericArguments()[0]
            : type;
    }

    /// <summary>
    ///     GH-6373. The element type of a returned collection that names one concrete message or event type --
    ///     <c>IEnumerable&lt;T&gt;</c>, <c>T[]</c>, <c>List&lt;T&gt;</c>, <c>IAsyncEnumerable&lt;T&gt;</c> -- else null. An
    ///     element of <c>object</c>, an interface or an abstract type says nothing about what is in the collection, so
    ///     the store's <c>Events</c>, <c>EventsToAppend</c> and <c>IEnumerable&lt;object&gt;</c> stay untyped.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Return types come from handler discovery, which already roots them; only the interface list is read. Diagnostic surface only.")]
    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "Return types come from handler discovery, which already roots them; Closes() only reads interfaces. Diagnostic surface only.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Return types come from handler discovery, which already roots them; Closes() only reads interfaces. Diagnostic surface only.")]
    private static Type? typedElementOf(Type type)
    {
        if (type == typeof(string) || type.CanBeCastTo<OutgoingMessages>()) return null;
        if (type.Closes(typeof(IDictionary<,>)) || type.Closes(typeof(IReadOnlyDictionary<,>))) return null;

        Type? element = null;
        if (type.IsArray)
        {
            element = type.GetElementType();
        }
        else if (type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(IEnumerable<>) ||
                                        type.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>)))
        {
            element = type.GetGenericArguments()[0];
        }
        else
        {
            // Exactly one closed IEnumerable<T> or IAsyncEnumerable<T>, or nothing
            var closed = type.GetInterfaces()
                .Where(x => x.IsGenericType && (x.GetGenericTypeDefinition() == typeof(IEnumerable<>) ||
                                                x.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>)))
                .Select(x => x.GetGenericArguments()[0])
                .Distinct()
                .ToArray();
            if (closed.Length == 1) element = closed[0];
        }

        if (element is null || element == typeof(object) || element.IsInterface || element.IsAbstract ||
            element.IsGenericParameter || isScalar(element))
        {
            return null;
        }

        return isEventOrMessageCandidate(element) ? element : null;
    }

    private static bool isScalar(Type type)
        => type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || type == typeof(Guid) ||
           type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan) ||
           type == typeof(DateOnly) || type == typeof(TimeOnly);

    // Per handler assembly, read once: diagnostic surface only, never per message
    private static readonly ConcurrentDictionary<Assembly, ILookup<(Type HandlerType, string MethodName), EmittedEventsAttribute>> _emittedFromSource = new();

    /// <summary>
    ///     The events the source generator's <see cref="EmittedEventsAttribute" /> manifest lists for this
    ///     handler method (jasperfx#990). Empty for an assembly the generator never ran on.
    /// </summary>
    /// <remarks>
    ///     GH-5089 / jasperfx#1021: the generator writes one entry per overload, told apart by
    ///     <see cref="EmittedEventsAttribute.ParameterTypes" />, so a handler class with a <c>Handle</c> per
    ///     command no longer credits every command with every overload's events. The entries whose parameter
    ///     types are this method's win; only when there are none do the entries without parameter types apply
    ///     -- an older manifest, or an overload the generator could not name from assembly scope.
    /// </remarks>
    private static IEnumerable<Type> emittedFromSource(MethodCall call)
    {
        var manifest = _emittedFromSource.GetOrAdd(call.HandlerType.Assembly, static assembly => assembly
            .GetCustomAttributes<EmittedEventsAttribute>()
            .ToLookup(x => (x.HandlerType, x.MethodName)));

        var entries = manifest[(call.HandlerType, call.Method.Name)].ToArray();
        if (entries.Length == 0) return [];

        var parameterTypes = call.Method.GetParameters().Select(x => x.ParameterType).ToArray();
        var exact = entries.Where(x => x.ParameterTypes != null && x.ParameterTypes.SequenceEqual(parameterTypes))
            .ToArray();

        return (exact.Length > 0 ? exact : entries.Where(x => x.ParameterTypes == null))
            .SelectMany(x => x.EventTypes);
    }

    /// <summary>
    ///     The pattern a <see cref="SlicePatternAttribute" /> declares on the chain's handler method, else on
    ///     its handler type; null when neither does. GH-4395.
    /// </summary>
    /// <summary>
    ///     GH-6553. The <see cref="SlicePattern" /> a chain declares with <see cref="SlicePatternAttribute" />, on a
    ///     handler or endpoint method, else on its type; null when nothing declares one. A declared pattern always
    ///     wins over the one the trigger would derive.
    /// </summary>
    public static SlicePattern? DeclaredPatternOf(IChain chain)
    {
        foreach (var call in chain.HandlerCalls())
        {
            var declared = call.Method.GetAttribute<SlicePatternAttribute>()
                           ?? call.HandlerType.GetAttribute<SlicePatternAttribute>();
            if (declared != null) return declared.Pattern;
        }

        return null;
    }

    private static Type? tryDetermineAggregateType(IChain chain)
    {
        try
        {
            return AggregateHandling.DetermineAggregateType(chain);
        }
        catch (Exception)
        {
            // Diagnostic read — a signature the workflow cannot make sense of is the workflow's
            // exception to throw at codegen time, not this reader's
            return null;
        }
    }

    /// <summary>
    ///     The read model behind a <see cref="SlicePattern.Query" /> slice's response. A response that is a
    ///     <em>collection</em> of a type is a view over that type -- "a list of Account" reads the same
    ///     Account read model the sibling single-document routes name -- so the element type is what the
    ///     slice reports, and the slice folds onto the canvas node that already exists rather than minting
    ///     an unreadable one out of the closed generic's assembly-qualified name (GH-4182).
    /// </summary>
    /// <remarks>
    ///     Only a <em>composite</em> element unwraps. A <c>byte[]</c> download is not a view over
    ///     <c>byte</c>, and folding every list-of-string route onto one <c>String</c> node would be a
    ///     worse canvas than the one this fixes, so a scalar element leaves the response type exactly as
    ///     it was before this method existed.
    /// </remarks>
    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "Response types come from handler discovery, which already roots them; Closes() only reads interfaces. Diagnostic surface only.")]
    private static Type readModelOf(Type responseType)
    {
        var type = responseType;

        // Wolverine.HTTP hands over an already-unwrapped resource type and a gRPC response is bare, but
        // the seed only promises "the response", so the wrapper is unwrapped rather than assumed away
        if (type.Closes(typeof(Task<>)) || type.Closes(typeof(ValueTask<>)))
        {
            type = type.GetGenericArguments()[0];
        }

        var element = elementTypeOf(type);
        if (element is null) return type;

        if (element.IsPrimitive || element.IsEnum || element == typeof(string) || element == typeof(decimal) ||
            element == typeof(object) || element == typeof(Guid) || element == typeof(DateTime) ||
            element == typeof(DateTimeOffset) || element == typeof(TimeSpan))
        {
            return type;
        }

        return element;
    }

    /// <summary>
    ///     The single element type a response enumerates, or null when it is not a collection of one thing.
    /// </summary>
    /// <remarks>
    ///     The interface walk is deliberate rather than a whitelist of collection types: Marten hands a
    ///     query endpoint back an <c>IPagedList&lt;T&gt;</c>, and a page of Order is every bit as much a
    ///     view over Order as a list of Order is.
    /// </remarks>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Response types come from handler discovery, which already roots them; only the interface list is read. Diagnostic surface only.")]
    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "Response types come from handler discovery, which already roots them; Closes() only reads interfaces. Diagnostic surface only.")]
    private static Type? elementTypeOf(Type type)
    {
        // string is IEnumerable<char> and is never a collection of read models
        if (type == typeof(string)) return null;

        if (type.IsArray) return type.GetElementType();

        // A map enumerates as KeyValuePair<TKey, TValue>, which would unwrap to a type nobody drew. It is
        // not a collection of one read model, so it does not unwrap at all
        if (type.Closes(typeof(IDictionary<,>)) || type.Closes(typeof(IReadOnlyDictionary<,>))) return null;

        // A streaming endpoint's response
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>))
        {
            return type.GetGenericArguments()[0];
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        {
            return type.GetGenericArguments()[0];
        }

        // Exactly one closed IEnumerable<T>, or nothing: a type that enumerates as two different things
        // has no single element type, and guessing one would be worse than leaving the response alone
        var closed = type.GetInterfaces()
            .Where(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            .ToArray();

        return closed.Length == 1 ? closed[0].GetGenericArguments()[0] : null;
    }

    /// <summary>
    ///     GH-7025. The types only the <c>NotFound</c> methods of a saga chain return. On an event-sourced saga those are
    ///     sent (there is no stream to append them to), while what its other methods return is appended to its stream.
    /// </summary>
    private static HashSet<Type> returnedOnlyByNotFound(IChain chain)
    {
        static bool isNotFound(MethodCall call) => call.Method.Name is SagaChain.NotFound or SagaChain.NotFound + "Async";

        var calls = chain.HandlerCalls();
        var returned = calls.Where(isNotFound).SelectMany(x => x.Creates).Select(x => x.VariableType).ToHashSet();
        returned.ExceptWith(calls.Where(x => !isNotFound(x)).SelectMany(x => x.Creates).Select(x => x.VariableType));
        return returned;
    }

    private static IEnumerable<Type> returnedTypes(IChain chain, EventModelSliceSeed seed)
    {
        var calls = chain.HandlerCalls();
        for (var i = 0; i < calls.Length; i++)
        {
            var creates = calls[i].Creates.ToArray();
            for (var j = 0; j < creates.Length; j++)
            {
                if (i == 0 && j == 0 && seed.FirstReturnValueIsResponse) continue;

                var type = creates[j].VariableType;
                if (seed.ResponseType != null && type == seed.ResponseType) continue;

                yield return type;
            }
        }
    }

    /// <summary>
    ///     A return value that appends events as a <em>side effect</em> — the store-agnostic
    ///     <see cref="StartStream" /> and <see cref="AppendEvents" />. The events ride inside the object and
    ///     are constructed in the handler body, so they cannot be read here; <c>[Emits]</c> is how a handler
    ///     names them. GH-4386.
    /// </summary>
    private static bool isEventAppendingSideEffect(Type type)
        => type.CanBeCastTo<StartStream>() || type.CanBeCastTo<AppendEvents>();

    /// <summary>
    ///     The <c>T</c> of an <see cref="AppendEvents{T}" /> return value, else null. GH-6648.
    /// </summary>
    private static Type? aggregateOfTypedAppend(Type type)
    {
        for (var candidate = type; candidate != null && candidate != typeof(object); candidate = candidate.BaseType)
        {
            if (candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(AppendEvents<>))
            {
                return candidate.GetGenericArguments()[0];
            }
        }

        return null;
    }

    private static bool isUntypedEventCollection(Type type)
    {
        if (type == typeof(IAsyncEnumerable<object>)) return true;
        if (!type.CanBeCastTo<IEnumerable<object>>()) return false;

        // OutgoingMessages is the one collection-of-objects that is explicitly NOT events
        if (type.CanBeCastTo<OutgoingMessages>()) return false;

        return true;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Handler, message and return types come from handler discovery, which already roots them; Closes() only reads interfaces. Diagnostic surface only.")]
    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "Handler, message and return types come from handler discovery, which already roots them; Closes() only reads interfaces. Diagnostic surface only.")]
    private static bool isEventOrMessageCandidate(Type type)
    {
        if (type == typeof(void) || type == typeof(object) || type == typeof(object[])) return false;
        if (type == typeof(Task) || type == typeof(ValueTask)) return false;
        if (type == typeof(HandlerContinuation)) return false;
        if (type.CanBeCastTo<IWolverineReturnType>()) return false; // side effects, responses, Events, OutgoingMessages
        if (typeof(ISideEffectAware).IsAssignableFrom(type)) return false;
        if (type.CanBeCastTo<Saga>()) return false; // a saga returned from its own handler is state, not a message
        if (type.CanBeCastTo<IEnumerable<object>>()) return false;
        if (type.Closes(typeof(IAsyncEnumerable<>))) return false;

        return true;
    }

    private sealed class RoleSet
    {
        public bool IsEventSourced { get; set; }

        /// <summary>
        /// The chain appends through an <see cref="IEventStream{T}" /> parameter, so its events go into
        /// the stream and never appear as return values. GH-4204.
        /// </summary>
        public bool AppendsThroughStream { get; set; }

        /// <summary>
        /// The chain returns a <see cref="StartStream" /> / <see cref="AppendEvents" /> side effect, so it
        /// appends events even though nothing on the signature is an event. GH-4386.
        /// </summary>
        public bool AppendsThroughSideEffect { get; set; }

        /// <summary>
        /// Does this chain append events at all, however it does it? <see cref="IsEventSourced" /> answers
        /// the narrower question the return-value classification asks — "is the chain event sourced in a way
        /// that makes its other returns events?" — and is deliberately not the same thing.
        /// </summary>
        public bool AppendsEvents => IsEventSourced || AppendsThroughSideEffect;
        public List<Type> Aggregates { get; } = new();
        public Dictionary<Type, AggregateKind> AggregateKinds { get; } = new();
        public OrderedTypeSet EmittedEvents { get; } = new();
        public OrderedTypeSet PublishedMessages { get; } = new();
        public OrderedTypeSet ReadModels { get; } = new();

        /// <summary>
        /// GH-4419: the types this chain READS — <c>[ReadModel]</c> and <c>[Entity]</c> parameters — kept
        /// apart from <see cref="ReadModels" />, which is what the chain <em>produces</em> (an
        /// <c>IStorageAction&lt;T&gt;</c> return). A query's response body is READ (GH-4975). Upstream models the two as
        /// different roles, and the Automation input edge — Event → Read Model → ⚙ Command — can only be
        /// drawn from the read side, because a link needs a producer at one end and a reader at the other.
        /// </summary>
        public OrderedTypeSet ReadsFrom { get; } = new();

        /// <summary>
        /// GH-6005: the published messages the chain schedules rather than sends -- the T of a returned
        /// <see cref="ScheduledMessage{T}" />, a returned <see cref="TimeoutMessage" /> -- so the slice handling
        /// one can say the scheduler fires it.
        /// </summary>
        public OrderedTypeSet ScheduledMessages { get; } = new();

        /// <summary>Every type the roles name, once each, for the shapes and the descriptions.</summary>
        public IEnumerable<Type> AllTypes()
            => Aggregates.Concat(EmittedEvents).Concat(PublishedMessages).Concat(ReadModels).Concat(ReadsFrom).Distinct();

        public void AddWrite(Type aggregateType, bool consistent)
        {
            IsEventSourced = true;
            add(aggregateType, consistent ? AggregateKind.ConsistentAggregate : AggregateKind.WriteAggregate);
        }

        /// <summary>
        ///     GH-6648. The chain appends to <paramref name="aggregateType" />'s stream through
        ///     <see cref="AppendEvents{T}" />: a write of that aggregate, but one that leaves
        ///     <see cref="IsEventSourced" /> alone, as the untyped side effect does.
        /// </summary>
        public void AddStreamAppend(Type aggregateType)
        {
            AppendsThroughSideEffect = true;
            add(aggregateType, AggregateKind.WriteAggregate);
        }

        public void AddBoundary(Type modelType)
        {
            IsEventSourced = true;
            add(modelType, AggregateKind.BoundaryModel);
        }

        public void AddRead(Type aggregateType)
        {
            // GH-4419: a [ReadModel] parameter is something the chain reads, so it lands on ReadsFrom.
            // The AggregateKind below is unchanged — AggregatesFor still reports it as a ReadAggregate.
            ReadsFrom.Add(aggregateType);
            if (!AggregateKinds.ContainsKey(aggregateType))
            {
                AggregateKinds[aggregateType] = AggregateKind.ReadAggregate;
            }
        }

        private void add(Type aggregateType, AggregateKind kind)
        {
            if (!Aggregates.Contains(aggregateType)) Aggregates.Add(aggregateType);

            // A write wins over a read of the same type; consistent wins over plain write
            if (!AggregateKinds.TryGetValue(aggregateType, out var existing) ||
                existing == AggregateKind.ReadAggregate ||
                (existing == AggregateKind.WriteAggregate && kind == AggregateKind.ConsistentAggregate))
            {
                AggregateKinds[aggregateType] = kind;
            }
        }
    }

    private sealed class OrderedTypeSet : IEnumerable<Type>
    {
        private readonly List<Type> _types = new();

        public int Count => _types.Count;

        public void Clear() => _types.Clear();

        public void Add(Type type)
        {
            if (!_types.Contains(type)) _types.Add(type);
        }

        public IEnumerator<Type> GetEnumerator() => _types.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
