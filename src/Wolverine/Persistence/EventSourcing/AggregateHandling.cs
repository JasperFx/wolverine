using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using Wolverine.Configuration;
using Wolverine.Persistence.EventSourcing.Codegen;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Persistence.EventSourcing;

/// <summary>
///     The aggregate handler workflow's bookkeeping for one aggregate on one chain: what to load, how to
///     lock it, and how to relay it into the handler method.
/// </summary>
/// <remarks>
///     GH-3907: this was duplicated as <c>Wolverine.Marten.AggregateHandling</c> and
///     <c>Wolverine.Polecat.AggregateHandling</c> — two 398-line files that the drift reconciliation had
///     already brought to differing only by the store's name. Everything store-specific now arrives
///     through <see cref="IEventSourcingFrameProvider" />, so there is one copy.
/// </remarks>
internal record AggregateHandling(IDataRequirement Requirement)
{
    public required Type AggregateType { get; init; }
    public required Variable AggregateId { get; init; }

    /// <summary>
    ///     The store that owns this aggregate, resolved out of the registered persistence strategies by
    ///     the attribute that created this handling.
    /// </summary>
    public required IEventSourcingFrameProvider Provider { get; init; }

    public ModelConcurrencyStyle LoadStyle { get; init; }
    public Variable? Version { get; init; }
    public bool AlwaysEnforceConsistency { get; init; }
    public ParameterInfo? Parameter { get; set; }
    public bool IsNaturalKey { get; init; }

    /// <summary>
    ///     The type the store identifies the aggregate's stream by (or a strong typed identifier wrapping it), as
    ///     the attribute resolved it. With a natural key, <see cref="AggregateId" /> is the key, not this.
    /// </summary>
    public Type? StreamIdType { get; init; }

    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Handler/command/model types come from handler discovery, which already roots them; this is the dynamic codegen path. See docs/guide/aot.md.")]
    public Variable Apply(IChain chain, IServiceContainer container)
    {
        Store(chain);

        declareAggregateIdRouteParameter(chain);

        // GH-3893: the aggregate handler workflow applies transaction support on its own rather than
        // waiting for AutoApplyTransactions - the store's IPersistenceFrameProvider.CanApply deliberately
        // ignores [WriteModel]/[DeciderFunction] for exactly that reason. Mark the chain here too,
        // or IChain.IsTransactional reports false on a chain whose generated code ends in
        // SaveChangesAsync, and an IHttpPolicy/IChainPolicy keying on the flag gets a false negative.
        //
        // GH-3907: the provider is the store's IPersistenceFrameProvider - the seam is implemented on the
        // same class - so this reaches the right store's transaction middleware without core knowing which
        // store that is.
        ((IPersistenceFrameProvider)Provider).ApplyTransactionSupport(chain, container);
        chain.IsTransactional = true;

        refuseAMissingIdentity(chain);

        // GH-5947: the stream id isn't known before a load by natural key, so the key is tagged now and the stream id
        // once the aggregate is loaded
        if (IsNaturalKey)
        {
            chain.Middleware.Add(TagAggregateOtelFrame.ForNaturalKey(AggregateType, AggregateId));
        }

        var expectedVersion = LoadStyle == ModelConcurrencyStyle.Optimistic ? Version : null;

        // An HTTP endpoint loads the stream without the expected version and checks it after the missing aggregate
        // handling below: a store compares it inside FetchForWriting(id, version), and throws a concurrency failure for
        // a stream that does not exist before the endpoint can answer 404 (RFC 9110 §13.2.1). A message handler keeps
        // the check in the load, where a missing stream is a ConcurrencyException that a retry policy can wait out.
        var checkVersionAfterMissingAggregate = expectedVersion != null && chain is IRoutedChain;

        var loader = Provider.BuildLoadAggregateFrame(new AggregateLoadRequest(
            AggregateType,
            AggregateId,
            LoadStyle,
            checkVersionAfterMissingAggregate ? null : expectedVersion,
            AlwaysEnforceConsistency,
            IsNaturalKey));

        chain.Middleware.Add(loader);

        var eventStream = FindEventStreamVariable(loader, AggregateType, Provider);

        chain.Middleware.Add(IsNaturalKey
            ? new TagLoadedStreamIdOtelFrame(eventStream, AggregateType, Provider.DetermineStreamIdentity(chain, container))
            : new TagAggregateOtelFrame(AggregateType, AggregateId));

        var firstCall = chain.HandlerCalls().First();

        if (Parameter != null)
        {
            eventStream.OverrideName("stream_" + Parameter.Name);
        }

        if (AggregateType == firstCall.HandlerType)
        {
            chain.Middleware.Add(new MissingAggregateCheckFrame(AggregateType, AggregateId, eventStream,
                Provider.UnknownAggregateExceptionType));
        }

        Provider.DetermineEventCaptureHandling(chain, firstCall, AggregateType);

        ValidateMethodSignatureForEmittedEvents(chain, firstCall, chain, Provider);
        var aggregate = RelayAggregateToHandlerMethod(eventStream, chain, firstCall, AggregateType);

        if (chain is IRoutedChain)
        {
            // GH-5983. The version checks of the aggregates loaded before this one move after its missing aggregate
            // handling too, so on an endpoint with several aggregates a missing one answers 404 before a stale one
            // answers as a concurrency failure, whichever of them comes first
            var earlierChecks = chain.Middleware.OfType<ExpectedVersionCheckFrame>().ToArray();
            foreach (var check in earlierChecks) chain.Middleware.Remove(check);
            chain.Middleware.AddRange(earlierChecks);
        }

        if (checkVersionAfterMissingAggregate)
        {
            chain.Middleware.Add(new ExpectedVersionCheckFrame(eventStream, expectedVersion!));
        }

        if (Parameter != null && Parameter.ParameterType.Closes(typeof(IEventStream<>)))
        {
            return eventStream;
        }

        return aggregate;
    }

    /// <summary>
    ///     GH-5947. A write whose stream id or natural key is missing from its input has nothing to load and nothing for
    ///     a new stream to claim. A chain that answers that itself, an HTTP endpoint with a 400, does so before the load;
    ///     a message handler builds nothing here and the load throws, as it always has.
    /// </summary>
    private void refuseAMissingIdentity(IChain chain)
    {
        var name = Parameter?.Name ?? Variable.DefaultArgName(AggregateType);
        if (AggregateIdentityIsMissingFrame.For(AggregateId, name) is not { } check) return;

        var what = IsNaturalKey
            ? $"{NaturalKeyIdentity.KeyTypeOf(AggregateId).NameInCode()} natural key"
            : "identity";
        var stop = chain.BuildMissingIdentityStopCondition(check.IsMissing,
            $"The {what} of the {AggregateType.NameInCode()} to write to is missing from the request");
        if (stop.Length == 0) return;

        chain.Middleware.Add(check);
        chain.Middleware.AddRange(stop);
    }

    /// <summary>
    ///     Pull the <c>IEventStream&lt;TAggregate&gt;</c> the store's load frame created. Going through
    ///     <see cref="Frame.Creates" /> rather than a store-specific frame type is what lets each store keep
    ///     its own extras — Marten's batch-query enlistment, for one — entirely private to itself.
    /// </summary>
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "MakeGenericType closes IEventStream<TAggregate> at codegen time; AOT consumers pre-generate via TypeLoadMode.Static.")]
    internal static Variable FindEventStreamVariable(Frame loader, Type aggregateType,
        IEventSourcingFrameProvider provider)
    {
        var eventStreamType = typeof(IEventStream<>).MakeGenericType(aggregateType);
        var stream = loader.Creates.FirstOrDefault(x => x.VariableType == eventStreamType);

        if (stream == null)
        {
            throw new InvalidOperationException(
                $"The {provider.StoreName} integration's {loader.GetType().FullNameInCode()} did not create a variable of type " +
                $"{eventStreamType.FullNameInCode()}. {nameof(IEventSourcingFrameProvider)}.{nameof(IEventSourcingFrameProvider.BuildLoadAggregateFrame)} " +
                "must return a frame that creates exactly one event stream variable for the aggregate type.");
        }

        return stream;
    }

    /// <summary>
    /// Tell an HTTP chain the CLR type of the route parameter that names this aggregate, so that the
    /// generated OpenAPI parameter carries the identity's real schema.
    ///
    /// On the <c>[DeciderFunction]</c> shape the aggregate id is read off the command rather than off the
    /// route, so an unconstrained token — the <c>{id}</c> in <c>[WolverinePost("/orders/{id}/confirm")]</c>
    /// paired with <c>Handle(ConfirmOrder command, Order order)</c> — is bound by nothing in the endpoint
    /// signature and would otherwise be described as a plain <c>string</c>. The identity type is event store
    /// domain knowledge that Wolverine.Http cannot infer on its own. See GH-3420.
    /// </summary>
    private void declareAggregateIdRouteParameter(IChain chain)
    {
        if (chain is not IRoutedChain routed) return;

        var routeParameterNames = routed.RouteParameterNames;
        if (routeParameterNames.Count == 0) return;

        // Same precedence as WriteModelAttribute.FindIdentity()
        string?[] candidates =
        [
            (Requirement as WriteModelAttribute)?.RouteOrParameterName,
            $"{AggregateType.Name.ToCamelCase()}Id",
            "id"
        ];

        foreach (var candidate in candidates)
        {
            if (candidate.IsEmpty()) continue;

            var match = routeParameterNames.FirstOrDefault(x => x.EqualsIgnoreCase(candidate!));
            if (match != null)
            {
                routed.DeclareRouteParameterType(match, AggregateId.VariableType);
                return;
            }
        }
    }

    public void Store(IChain chain)
    {
        if (chain.Tags.TryGetValue(nameof(AggregateHandling), out var raw))
        {
            if (raw is AggregateHandling handling)
            {
                if (ReferenceEquals(handling, this)) return;

                chain.Tags[nameof(AggregateHandling)] = new List<AggregateHandling> { handling, this };
            }
            else if (raw is List<AggregateHandling> list)
            {
                list.Add(this);
            }
        }
        else
        {
            chain.Tags[nameof(AggregateHandling)] = this;
        }
    }

    public static bool TryLoad(IChain chain, [NotNullWhen(true)] out AggregateHandling? handling)
    {
        if (chain.Tags.TryGetValue(nameof(AggregateHandling), out var raw))
        {
            if (raw is AggregateHandling h)
            {
                handling = h;
                return true;
            }
        }

        handling = default;
        return false;
    }

    /// <summary>
    ///     The store whose transaction the aggregate handler workflow (<see cref="Apply" />) or a
    ///     <c>[DcbModel]</c>/<c>[BoundaryModel]</c> applied to this chain itself, or null when the chain has neither or
    ///     has them on more than one store. GH-5205.
    /// </summary>
    internal static IPersistenceFrameProvider? TransactionOwner(IChain chain)
    {
        var providers = new List<IEventSourcingFrameProvider>();

        if (chain.Tags.TryGetValue(nameof(AggregateHandling), out var raw))
        {
            switch (raw)
            {
                case AggregateHandling handling:
                    providers.Add(handling.Provider);
                    break;
                case List<AggregateHandling> list:
                    providers.AddRange(list.Select(x => x.Provider));
                    break;
            }
        }

        if (chain.Tags.TryGetValue("BoundaryHandling", out var boundary) && boundary is BoundaryHandlingTag tag)
        {
            providers.Add(tag.Provider);
        }

        // A store's own attribute names a new instance of its provider, so compare the stores, not the instances
        return providers.Count > 0 && providers.Select(x => x.GetType()).Distinct().Count() == 1
            ? providers[0] as IPersistenceFrameProvider
            : null;
    }

    public static bool TryLoad<T>(IChain chain, [NotNullWhen(true)] out AggregateHandling? handling)
    {
        if (chain.Tags.TryGetValue(nameof(AggregateHandling), out var raw))
        {
            if (raw is AggregateHandling h && h.AggregateType == typeof(T))
            {
                handling = h;
                return true;
            }

            if (raw is List<AggregateHandling> list)
            {
                handling = list.FirstOrDefault(x => x.AggregateType == typeof(T));
                return handling != null;
            }
        }

        handling = default;
        return false;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "Event<> is closed over the command's own event body type at codegen time; the command type comes from handler discovery. AOT consumers pre-generate via TypeLoadMode.Static. See docs/guide/aot.md.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Event<> is closed over the command's own event body type at codegen time; the command type comes from handler discovery. AOT consumers pre-generate via TypeLoadMode.Static. See docs/guide/aot.md.")]
    internal static (MemberInfo, MemberInfo?, bool IsNaturalKey) DetermineAggregateIdAndVersion(Type aggregateType,
        Type commandType, IChain chain, IServiceContainer container, IEventSourcingFrameProvider provider,
        string? versionSource = null)
    {
        if (commandType.Closes(typeof(IEvent<>)))
        {
            var concreteEventType = typeof(Event<>).MakeGenericType(commandType.GetGenericArguments()[0]);

            // This CANNOT work if you capture the version, because there's no way to know if the aggregate version
            // has advanced
            //VersionMember = concreteEventType.GetProperty(nameof(IEvent.Version));

            var flattenHierarchy = BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            var member = provider.DetermineStreamIdentity(chain, container) == StreamIdentity.AsGuid
                ? concreteEventType.GetProperty(nameof(IEvent.StreamId), flattenHierarchy)
                : concreteEventType.GetProperty(nameof(IEvent.StreamKey), flattenHierarchy);

            return (member!, null, false);
        }

        var (aggregateId, isNaturalKey) = determineAggregateIdOrNaturalKey(aggregateType, commandType, chain,
            container, provider);

        var version = versionSource != null
            ? DetermineVersionMemberByName(commandType, versionSource)
            : DetermineVersionMember(commandType);
        return (aggregateId, version, isNaturalKey);
    }

    /// <summary>
    ///     GH-5948. The member the decider workflow (<c>[AggregateHandler]</c>, <c>[ConsistentAggregateHandler]</c>,
    ///     <c>[DeciderFunction]</c>) loads the aggregate by, found the way <c>[WriteAggregate]</c> finds it: the stream
    ///     id first (<c>[Identity]</c>, then the naming conventions, then a strong typed id), then the aggregate's owned
    ///     natural key, then a key it maps. A stream id member of one of the aggregate's natural key types is the key,
    ///     loaded by <c>FetchForWriting&lt;T, TKey&gt;</c> rather than passed as a stream id.
    /// </summary>
    private static (MemberInfo Member, bool IsNaturalKey) determineAggregateIdOrNaturalKey(Type aggregateType,
        Type commandType, IChain chain, IServiceContainer container, IEventSourcingFrameProvider provider)
    {
        var keyTypes = NaturalKeyIdentity.KeyTypesOf(provider, aggregateType, chain, container);

        // A key of the stream id's own type is fetched as a stream id, so it is not one of these
        var streamIdType = provider is IPersistenceFrameProvider persistence
            ? persistence.DetermineSagaIdType(aggregateType, chain, container)
            : null;
        var naturalKeyTypes = keyTypes.Where(x => x != streamIdType).ToArray();

        // GH-6520: the stream id first, by [WriteModel]'s rule -- a member named {Aggregate}Id or Id counts only when
        // its type is the stream id's
        if (TryDetermineAggregateIdMember(aggregateType.Name, aggregateType, streamIdType, commandType) is { } member)
        {
            var keyType = memberTypeOf(member);
            return (member, keyType != null && naturalKeyTypes.Contains(keyType));
        }

        // Then the same two names carrying one of the aggregate's natural keys, as [WriteModel] tries the names again
        // with each key type
        if (naturalKeyTypes.Length > 0 &&
            tryFindNamedIdMember(aggregateType.Name, commandType, x => naturalKeyTypes.Contains(x)) is { } namedKey)
        {
            return (namedKey, true);
        }

        var ownedKeyType = provider.TryDetermineNaturalKeyType(aggregateType, chain, container);
        if (NaturalKeyIdentity.FindKeyMember(aggregateType, commandType, naturalKeyTypes, chain, ownedKeyType) is
            { } keyMember)
        {
            return (keyMember, true);
        }

        var conventionalMemberName = $"{aggregateType.Name}Id";
        var naturalKeys = naturalKeyTypes.Length == 0
            ? ""
            : $", or give it a single member of the aggregate's natural key type{(naturalKeyTypes.Length > 1 ? "s" : "")} {naturalKeyTypes.Select(x => x.NameInCode()).Join(", ")}";

        // GH-6520: a member with the right name and the wrong type is passed over, so say which type it needs
        var ofType = streamIdType == null ? "" : $" of type {streamIdType.NameInCode()}";

        throw new InvalidOperationException(
            $"Unable to determine the aggregate id for aggregate type {aggregateType.FullNameInCode()} on command type {commandType.FullNameInCode()}. Either make a property or field named '{conventionalMemberName}'{ofType}, or decorate a member with the {typeof(IdentityAttribute).FullNameInCode()} attribute{naturalKeys}");
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Handler/command/model types come from handler discovery, which already roots them; this is the dynamic codegen path. See docs/guide/aot.md.")]
    internal static MemberInfo? DetermineVersionMemberByName(Type commandType, string memberName)
    {
        var bindingFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        var prop = commandType.GetProperties(bindingFlags)
            .FirstOrDefault(x => x.Name.EqualsIgnoreCase(memberName)
                                 && (x.PropertyType == typeof(int) || x.PropertyType == typeof(long)));

        if (prop != null) return prop;

        var field = commandType.GetFields(bindingFlags)
            .FirstOrDefault(x => x.Name.EqualsIgnoreCase(memberName)
                                 && (x.FieldType == typeof(int) || x.FieldType == typeof(long)));

        return field;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Handler/command/model types come from handler discovery, which already roots them; this is the dynamic codegen path. See docs/guide/aot.md.")]
    internal static void ValidateMethodSignatureForEmittedEvents(IChain chain, MethodCall firstCall,
        IChain handlerChain, IEventSourcingFrameProvider provider)
    {
        if (firstCall.Method.ReturnType == typeof(Task) || firstCall.Method.ReturnType == typeof(void))
        {
            var parameters = chain.HandlerCalls().First().Method.GetParameters();
            var stream = parameters.FirstOrDefault(x => x.ParameterType.Closes(typeof(IEventStream<>)));
            if (stream == null)
            {
                throw new InvalidOperationException(
                    $"No events are emitted from handler {handlerChain} even though it is marked as an action that would emit {provider.StoreName} events. Either return the events from the handler, or use the IEventStream<T> service as an argument.");
            }
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Handler/command/model types come from handler discovery, which already roots them; this is the dynamic codegen path. See docs/guide/aot.md.")]
    internal static MemberInfo DetermineAggregateIdMember(Type aggregateType, Type commandType)
    {
        var member = TryDetermineAggregateIdMember(aggregateType, commandType);

        if (member == null)
        {
            throw new InvalidOperationException(
                $"Unable to determine the aggregate id for aggregate type {aggregateType.FullNameInCode()} on command type {commandType.FullNameInCode()}. Either make a property or field named '{aggregateType.Name}Id', or decorate a member with the {typeof(IdentityAttribute).FullNameInCode()} attribute");
        }

        return member;
    }

    /// <summary>
    ///     The command member carrying the aggregate's stream id, by the rule <c>[WriteModel]</c> applies
    ///     (<see cref="WriteModelAttribute.FindIdentity" />): <c>[Identity]</c>, then <c>{Aggregate}Id</c>, then
    ///     <c>Id</c>, then a single member of the aggregate's strong typed id. A member found by its name counts only
    ///     when its type is the stream id's (GH-6520). Null when there is none.
    /// </summary>
    /// <remarks>
    ///     Without a stream id type from the store, the aggregate's own says what the stream is keyed by: the
    ///     <c>IdentifiedBy&lt;T&gt;</c> it declares, and the type of its <c>Id</c>.
    /// </remarks>
    internal static MemberInfo? TryDetermineAggregateIdMember(Type aggregateType, Type commandType)
        => TryDetermineAggregateIdMember(aggregateType.Name, aggregateType, null, commandType);

    /// <summary>
    ///     The same rule by the aggregate's name, for the <c>scaffold</c> command, which writes code against a command
    ///     before the aggregate's class may exist (GH-6505). <paramref name="streamIdType" /> is the stream id's type
    ///     when it is known without the class: the store's, or the identity the Event Model declares with
    ///     <c>IdentifiedBy&lt;TId&gt;()</c> (GH-6521). A strong typed one is matched by its type, as the aggregate's own
    ///     would be. Without either, only <c>[Identity]</c> and the two names apply, whatever their type.
    /// </summary>
    /// <param name="aggregateName">The aggregate's name, for <c>{Aggregate}Id</c>.</param>
    /// <param name="aggregateType">The aggregate's class, when it exists.</param>
    /// <param name="streamIdType">The type the stream is keyed by, when it is known, strong typed or not.</param>
    /// <param name="commandType">The command, or other message, that carries the id.</param>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Handler/command/model types come from handler discovery, which already roots them; this is the dynamic codegen path. See docs/guide/aot.md.")]
    internal static MemberInfo? TryDetermineAggregateIdMember(string aggregateName, Type? aggregateType,
        Type? streamIdType, Type commandType)
    {
        if (commandType.GetMembers().FirstOrDefault(IsMarkedAsIdentity) is { } marked) return marked;

        // GH-6520: {Aggregate}Id ahead of Id, whatever order the command declares them in, and only of the stream id's
        // type (a strong typed id, or the value it wraps, counts as the stream id's), as [WriteModel] matches them
        var idTypes = StreamIdTypesOf(aggregateType, streamIdType);
        return tryFindNamedIdMember(aggregateName, commandType, x => idTypes.Count == 0 || idTypes.Contains(x))
               ?? TryFindStrongTypedIdMember(aggregateType, streamIdType, commandType);
    }

    /// <summary>
    ///     GH-6520. The member types a stream id member found by its name may have: the stream id type (the store's,
    ///     else the type of the aggregate's <c>Id</c>), the strong typed id the aggregate declares with
    ///     <c>IdentifiedBy&lt;T&gt;</c>, and the value each strong typed one wraps, which the workflow loads by. Empty
    ///     when nothing says, and then any type goes.
    /// </summary>
    internal static IReadOnlySet<Type> StreamIdTypesOf(Type? aggregateType, Type? streamIdType)
    {
        var types = new HashSet<Type>();

        void add(Type? type)
        {
            if (type == null) return;
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (!types.Add(type)) return;
            if (rawIdTypeOf(type) is { } raw && raw != type) types.Add(raw);
        }

        add(streamIdType ?? (aggregateType == null ? null : aggregateIdPropertyTypeOf(aggregateType)));
        if (aggregateType != null) add(WriteModelAttribute.FindIdentifiedByType(aggregateType));

        return types;
    }

    // {Aggregate}Id first, then Id, each a property or field whose type (without Nullable<T>) the predicate accepts
    private static MemberInfo? tryFindNamedIdMember(string aggregateName, Type commandType, Func<Type, bool> accepts)
    {
        MemberInfo? named(string name)
            => readableMembersOf(commandType).FirstOrDefault(x =>
                x.Name.EqualsIgnoreCase(name) && memberTypeOf(x) is { } type && accepts(type));

        return named($"{aggregateName}Id") ?? named("Id");
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Handler/command/model types come from handler discovery, which already roots them; this is the dynamic codegen path. See docs/guide/aot.md.")]
    private static IEnumerable<MemberInfo> readableMembersOf(Type commandType)
        => commandType.GetMembers().Where(x => x is PropertyInfo or FieldInfo);

    // A member's type without Nullable<T>, as a stream id or a natural key is matched
    private static Type? memberTypeOf(MemberInfo member)
    {
        var type = (member as PropertyInfo)?.PropertyType ?? (member as FieldInfo)?.FieldType;
        return type == null ? null : Nullable.GetUnderlyingType(type) ?? type;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Handler/command/model types come from handler discovery, which already roots them; this is the dynamic codegen path. See docs/guide/aot.md.")]
    private static Type? aggregateIdPropertyTypeOf(Type aggregateType)
        => aggregateType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance)?.PropertyType;

    // The Guid, string, int or long a strong typed id wraps; the type itself when it is one of those; else null
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Handler/command/model types come from handler discovery, which already roots them; this is the dynamic codegen path. See docs/guide/aot.md.")]
    private static Type? rawIdTypeOf(Type type)
    {
        if (WriteModelAttribute.IsPrimitiveIdType(type)) return type;
        var inner = type.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance)?.PropertyType;
        return inner != null && WriteModelAttribute.IsPrimitiveIdType(inner) ? inner : null;
    }

    /// <summary>
    ///     Is this command member marked as the model's stream identity?
    /// </summary>
    /// <remarks>
    ///     <see cref="IdentityAttribute" /> — <c>JasperFx.IdentityAttribute</c> — is the shared spelling
    ///     across the Critter Stack, but a store may ship its own <c>[Identity]</c> that shadows it in the
    ///     store's own namespace. <c>Polecat.IdentityAttribute</c> does, and does not derive from the shared
    ///     one, so handler code written against Polecat may carry either. Matching on the attribute's
    ///     <b>name</b> honors both — and a third store's spelling too — without Wolverine core enumerating
    ///     stores, and without the answer depending on whether a provider happened to be resolvable at the
    ///     call site. GH-3907; the Polecat integration used to hard-code exactly this pair.
    /// </remarks>
    internal static bool IsMarkedAsIdentity(MemberInfo member)
        => member.GetCustomAttributes().Any(x => x.GetType().Name == nameof(IdentityAttribute));

    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Handler/command/model types come from handler discovery, which already roots them; this is the dynamic codegen path. See docs/guide/aot.md.")]
    internal static MemberInfo? TryFindStrongTypedIdMember(Type aggregateType, Type commandType)
        => TryFindStrongTypedIdMember(aggregateType, null, commandType);

    /// <summary>
    ///     The one member of the stream's strong typed id: the one the aggregate declares with <c>IdentifiedBy&lt;T&gt;</c>
    ///     or carries as its <c>Id</c>, else <paramref name="streamIdType" /> when it is a strong typed id (GH-6521: the
    ///     identity an Event Model declares for an aggregate whose class does not exist yet).
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Handler/command/model types come from handler discovery, which already roots them; this is the dynamic codegen path. See docs/guide/aot.md.")]
    internal static MemberInfo? TryFindStrongTypedIdMember(Type? aggregateType, Type? streamIdType, Type commandType)
    {
        // Determine the strong typed ID type from the aggregate
        var strongTypedIdType = aggregateType == null ? null : WriteModelAttribute.FindIdentifiedByType(aggregateType);

        if (strongTypedIdType == null && aggregateType != null)
        {
            // Check the Id property on the aggregate itself
            var idProp = aggregateType.GetProperty("Id");
            if (idProp != null && !WriteModelAttribute.IsPrimitiveIdType(idProp.PropertyType))
            {
                strongTypedIdType = idProp.PropertyType;
            }
        }

        if (strongTypedIdType == null && streamIdType != null && !WriteModelAttribute.IsPrimitiveIdType(streamIdType) &&
            rawIdTypeOf(streamIdType) != null)
        {
            strongTypedIdType = streamIdType;
        }

        if (strongTypedIdType == null) return null;

        // Look for a single property of the strong typed ID type on the command
        var matchingProps = commandType.GetProperties()
            .Where(x => x.PropertyType == strongTypedIdType && x.CanRead)
            .ToArray();

        return matchingProps.Length == 1 ? matchingProps[0] : null;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Handler/command/model types come from handler discovery, which already roots them; this is the dynamic codegen path. See docs/guide/aot.md.")]
    [UnconditionalSuppressMessage("Trimming", "IL2065",
        Justification = "MakeGenericType closes IEventStream<TAggregate>; GetProperty(nameof(IEventStream.Aggregate)) is statically referenced via nameof and the closed-generic IEventStream<TAggregate> preserves the Aggregate property by virtue of being instantiated by codegen. AOT consumers pre-generate via TypeLoadMode.Static.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "MakeGenericType closes IEventStream<TAggregate> at codegen time; AOT consumers pre-generate via TypeLoadMode.Static.")]
    internal Variable RelayAggregateToHandlerMethod(Variable eventStream, IChain chain, MethodCall firstCall,
        Type aggregateType)
    {
        Variable aggregateVariable = new MemberAccessVariable(eventStream,
            typeof(IEventStream<>).MakeGenericType(aggregateType).GetProperty(nameof(IEventStream<string>.Aggregate))!);


        if (chain.IsDataRequired(Requirement))
        {
            var otherFrames = chain.AddStopConditionIfNull(aggregateVariable, AggregateId, Requirement);

            var block = new LoadEntityFrameBlock(aggregateVariable, otherFrames);
            block.AlsoMirrorAsTheCreator(eventStream);
            chain.Middleware.Add(block);

            aggregateVariable = block.Mirror;
        }

        if (firstCall.HandlerType == aggregateType)
        {
            // If the handle method is on the aggregate itself
            firstCall.Target = aggregateVariable;
        }
        else if (Parameter != null && Parameter.ParameterType.Closes(typeof(IEventStream<>)))
        {
            // When the handler parameter is IEventStream<T>, set the stream directly by name
            var index = Array.FindIndex(firstCall.Method.GetParameters(), x => x.Name == Parameter.Name);
            firstCall.Arguments[index] = eventStream;
        }
        else if (Parameter != null)
        {
            // Use name-based matching to avoid accidentally setting the wrong same-type parameter
            firstCall.TrySetArgument(Parameter.Name!, aggregateVariable);
        }
        else
        {
            firstCall.TrySetArgument(aggregateVariable);
        }

        // Store deferred assignment for middleware methods added later (Before/After)
        if (Parameter != null)
        {
            StoreDeferredMiddlewareVariable(chain, Parameter.Name!, aggregateVariable);
        }

        // Also do immediate relay for any middleware already present
        foreach (var methodCall in chain.Middleware.OfType<MethodCall>())
        {
            if (Parameter != null)
            {
                if (!methodCall.TrySetArgument(Parameter.Name!, aggregateVariable))
                {
                    methodCall.TrySetArgument(aggregateVariable);
                }
            }
            else
            {
                methodCall.TrySetArgument(aggregateVariable);
            }
        }

        return aggregateVariable;
    }

    /// <param name="provider">
    ///     Only used to name the store in the exception message, so it is optional — the
    ///     <see cref="IMayInferMessageIdentity" /> path has no GenerationRules to resolve one from, and the
    ///     model type has to be determined before a store can be resolved anyway.
    /// </param>
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Handler/command/model types come from handler discovery, which already roots them; this is the dynamic codegen path. See docs/guide/aot.md.")]
    internal static Type DetermineAggregateType(IChain chain, IEventSourcingFrameProvider? provider = null)
    {
        var firstCall = chain.HandlerCalls().First();
        var parameters = firstCall.Method.GetParameters();
        var stream = parameters.FirstOrDefault(x => x.ParameterType.Closes(typeof(IEventStream<>)));
        if (stream != null)
        {
            return stream.ParameterType.GetGenericArguments().Single();
        }

        if (parameters.Length >= 2 && (parameters[1].ParameterType.IsConcrete() ||
                                       parameters[1].ParameterType.Closes(typeof(IEvent<>))))
        {
            return parameters[1].ParameterType;
        }

        // Assume that the handler type itself is the aggregate
        if (firstCall.HandlerType.HasAttribute<DeciderFunctionAttribute>())
        {
            return firstCall.HandlerType;
        }

        var storeName = provider == null ? "" : provider.StoreName + " ";
        throw new InvalidOperationException(
            $"Unable to determine a {storeName}aggregate type for {chain}. You may need to explicitly specify the aggregate type in a {nameof(DeciderFunctionAttribute)} attribute");
    }


    /// <summary>
    ///     The member of <paramref name="commandType" /> that carries the expected aggregate version: the first
    ///     <c>int</c> or <c>long</c> member marked with an <see cref="IVersionAttribute" />, otherwise the first one
    ///     named <c>Version</c> (any case) that is not marked <see cref="JasperFxIgnoreAttribute" />. Writable
    ///     properties are considered before fields.
    /// </summary>
    /// <remarks>
    ///     GH-6478. This used to construct JasperFx's <see cref="AggregateVersioning{T}" /> over the command type
    ///     with <c>CloseAndBuildAs</c>, only to read <see cref="IAggregateVersioning.VersionMember" /> off it. It
    ///     runs while <c>[AggregateHandler]</c> / <c>[DeciderFunction]</c> is applied to a chain, which is startup
    ///     under <c>TypeLoadMode.Static</c> too, and in a Native AOT image the closed type's constructor was trimmed,
    ///     so every decider chain crashed the host with a <see cref="MissingMethodException" />. The version member
    ///     is metadata about the command type, so it is now found directly, by the rules
    ///     <see cref="AggregateVersioning{T}" />'s constructor applies, and nothing is constructed. CoreTests'
    ///     <c>finding_the_command_version_member</c> holds the two to the same answer for every shape, and
    ///     CIAotSmoke's Fisher lane runs a decider chain in a native image.
    /// </remarks>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Handler/command/model types come from handler discovery, which already roots them. GetProperties/GetFields over the command type, the same reflection TryDetermineAggregateIdMember does on it.")]
    internal static MemberInfo? DetermineVersionMember(Type commandType)
    {
        var bindingFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        var props = commandType.GetProperties(bindingFlags)
            .Where(x => x.CanWrite)
            .Where(x => x.PropertyType == typeof(int) || x.PropertyType == typeof(long))
            .OfType<MemberInfo>();

        var fields = commandType.GetFields(bindingFlags)
            .Where(x => x.FieldType == typeof(int) || x.FieldType == typeof(long))
            .OfType<MemberInfo>();

        var members = props.Concat(fields).ToArray();

        return members.FirstOrDefault(x => x.GetCustomAttributes().OfType<IVersionAttribute>().Any())
               ?? members.FirstOrDefault(x =>
                   x.Name.EqualsIgnoreCase("version") && !x.HasAttribute<JasperFxIgnoreAttribute>());
    }

    internal static void StoreDeferredMiddlewareVariable(IChain chain, string parameterName, Variable variable)
    {
        const string key = "DeferredMiddlewareVariables";
        if (!chain.Tags.TryGetValue(key, out var raw))
        {
            raw = new List<(string Name, Variable Variable)>();
            chain.Tags[key] = raw;
        }
        ((List<(string Name, Variable Variable)>)raw).Add((parameterName, variable));
    }
}
