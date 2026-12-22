using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Runtime;

namespace Wolverine.Persistence.EventSourcing;

/// <summary>
///     GH-6574. Marks a parameter to a Wolverine HTTP endpoint or message handler method as a <b>Dynamic Consistency
///     Boundary</b> model the handler only <b>reads</b>: the model is folded from every event the handler's tag query
///     matches through the store's <c>AggregateByTagsAsync&lt;T&gt;()</c>, with no boundary opened for writing, no
///     concurrency check and no transaction. The read side of <see cref="DcbModelAttribute" />.
/// </summary>
/// <remarks>
///     <para>
///     The handler must have a <c>Load()</c> / <c>LoadAsync()</c> / <c>Before()</c> / <c>BeforeAsync()</c> method
///     returning an <see cref="EventTagQuery" />, the same convention as <see cref="DcbModelAttribute" />, so the GET
///     endpoint or query handler itself can be a synchronous pure function of the model.
///     </para>
///     <para>
///     On a parameter of type <c>IReadOnlyList&lt;IEvent&gt;</c>, the handler is given the events the query matched,
///     through the store's <c>QueryByTagsAsync()</c>, rather than a model. A handler can take both; each is its own
///     read, so the two are not one snapshot.
///     </para>
///     <para>
///     A missing model, which is a query no event matches, follows <see cref="IDataRequirement" />: by default a
///     parameter that is not annotated nullable is required, so an HTTP endpoint answers 404 and a message handler
///     stops, and that 404 is described in the endpoint's OpenAPI metadata. A list of events is never missing, only
///     empty.
///     </para>
///     <para>
///     Store-agnostic: it works against whichever event store integration claims the model type, through
///     <see cref="IEventSourcingFrameProvider.BuildAggregateByTagsFrame" /> and
///     <see cref="IEventSourcingFrameProvider.BuildQueryByTagsFrame" />. Marten, Polecat and Fisher implement both.
///     </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Parameter)]
public class ReadDcbModelAttribute : WolverineParameterAttribute, IDataRequirement, IRefersToAggregate
{
    private OnMissing? _onMissing;
    private bool? _required;

    /// <summary>
    ///     Should Wolverine stop the handler when no event matches the tag query? Defaults to <b>the opposite of the
    ///     parameter's nullable annotation</b>, as <see cref="ReadModelAttribute.Required" /> does: <c>Roster roster</c>
    ///     is required, <c>Roster? roster</c> is not. Ignored on an <c>IReadOnlyList&lt;IEvent&gt;</c> parameter.
    /// </summary>
    public bool Required
    {
        get => _required ?? true;
        set => _required = value;
    }

    public string MissingMessage { get; set; } = null!;

    public OnMissing OnMissing
    {
        get => _onMissing ?? OnMissing.Simple404;
        set => _onMissing = value;
    }

    /// <summary>
    ///     Optionally name the model type, purely to identify the owning store for an <c>IReadOnlyList&lt;IEvent&gt;</c>
    ///     parameter in an application with more than one event store integration. Not needed when the handler also
    ///     takes the model, or when only one integration is registered.
    /// </summary>
    public Type? AggregateType { get; set; }

    public override Variable Modify(IChain chain, ParameterInfo parameter, IServiceContainer container,
        GenerationRules rules)
    {
        var parameterType = parameter.ParameterType;
        var handlerCall = chain.HandlerCalls().First();

        if (parameterType == typeof(IReadOnlyList<IEvent>))
        {
            var eventsProvider = resolveProviderForEvents(chain, handlerCall, rules, container);
            assertTagQueryLoadMethodExists(chain, parameter, handlerCall.HandlerType, "QueryByTagsAsync()");
            return readEvents(chain, parameter, eventsProvider);
        }

        var modelType = parameterType.IsNullable() ? parameterType.GetInnerTypeFromNullable() : parameterType;
        if (isBoundary(modelType))
        {
            throw new InvalidOperationException(
                $"[ReadDcbModel] on parameter '{parameter.Name}' in {chain} reads a model, so it cannot be an " +
                $"{modelType.NameInCode()}, which is a boundary opened for writing. Use [DcbModel] to write through the " +
                "boundary, or take the model type itself.");
        }

        // GH-6748: a model nothing can fold fails here, naming itself, rather than on the first read
        BoundaryModelCheck.AssertCanBeFolded(modelType, chain, "ReadDcbModel");

        _onMissing ??= container.GetInstance<WolverineOptions>().EntityDefaults.OnMissing;

        // Only when the call site said nothing, as [ReadModel] does (GH-3929)
        _required ??= !ParameterNullability.IsNullableAnnotated(parameter);

        var provider = ResolveEventSourcingProvider(rules, container, modelType);
        assertTagQueryLoadMethodExists(chain, parameter, handlerCall.HandlerType,
            $"AggregateByTagsAsync<{modelType.Name}>()");

        return readModel(chain, parameter, modelType, provider);
    }

    /// <summary>
    ///     The event store integration that owns <paramref name="modelType" />, out of the persistence strategies
    ///     registered on <see cref="GenerationRules" />, as <see cref="DcbModelAttribute" /> finds it.
    /// </summary>
    protected virtual IEventSourcingFrameProvider ResolveEventSourcingProvider(GenerationRules rules,
        IServiceContainer container, Type modelType)
    {
        return rules.FindEventSourcingFrameProvider(container, modelType);
    }

    private Variable readModel(IChain chain, ParameterInfo parameter, Type modelType,
        IEventSourcingFrameProvider provider)
    {
        // One read per (chain, model type): the same model taken by a Validate method and by the handler is one query,
        // and two reads would both declare the same variable
        var key = modelTagKey(modelType);
        if (chain.Tags.TryGetValue(key, out var existing) && existing is Variable already)
        {
            relayToMiddleware(chain, parameter, already);
            return already;
        }

        var frame = provider.BuildAggregateByTagsFrame(modelType);
        var model = frame.Creates.FirstOrDefault(x => x.VariableType == modelType)
                    ?? throw new InvalidOperationException(
                        $"The {provider.StoreName} integration's {frame.GetType().FullNameInCode()} did not create a variable of type " +
                        $"{modelType.FullNameInCode()}. {nameof(IEventSourcingFrameProvider)}.{nameof(IEventSourcingFrameProvider.BuildAggregateByTagsFrame)} " +
                        "must return a frame that creates exactly one variable of the model type.");

        model.OverrideName(parameter.Name!);

        Variable returnVariable;
        if (chain.IsDataRequired(this))
        {
            // On HTTP this is what describes the 404 (or the configured problem) in the endpoint's OpenAPI metadata
            var otherFrames = chain.AddStopConditionIfNull(model, null, this);
            var block = new LoadEntityFrameBlock(model, otherFrames);
            chain.Middleware.Add(block);
            returnVariable = block.Mirror;
        }
        else
        {
            chain.Middleware.Add(frame);
            returnVariable = model;
        }

        chain.Tags[key] = returnVariable;
        relayToMiddleware(chain, parameter, returnVariable);

        return returnVariable;
    }

    private static Variable readEvents(IChain chain, ParameterInfo parameter, IEventSourcingFrameProvider provider)
    {
        if (chain.Tags.TryGetValue(EventsTagKey, out var existing) && existing is Variable already)
        {
            relayToMiddleware(chain, parameter, already);
            return already;
        }

        var frame = provider.BuildQueryByTagsFrame();
        var events = frame.Creates.FirstOrDefault(x => x.VariableType == typeof(IReadOnlyList<IEvent>))
                     ?? throw new InvalidOperationException(
                         $"The {provider.StoreName} integration's {frame.GetType().FullNameInCode()} did not create a variable of type " +
                         $"IReadOnlyList<IEvent>. {nameof(IEventSourcingFrameProvider)}.{nameof(IEventSourcingFrameProvider.BuildQueryByTagsFrame)} " +
                         "must return a frame that creates exactly one.");

        events.OverrideName(parameter.Name!);
        chain.Middleware.Add(frame);

        chain.Tags[EventsTagKey] = events;
        relayToMiddleware(chain, parameter, events);

        return events;
    }

    // Before/After middleware added later gets the read through the deferred assignment, as [ReadModel]'s does
    private static void relayToMiddleware(IChain chain, ParameterInfo parameter, Variable variable)
    {
        AggregateHandling.StoreDeferredMiddlewareVariable(chain, parameter.Name!, variable);
    }

    // A plain generic definition test rather than Closes(), which needs the type's interfaces kept under trimming
    private static bool isBoundary(Type type)
        => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEventBoundary<>);

    private static string modelTagKey(Type modelType) => "ReadDcbModel:" + modelType.FullNameInCode();

    private const string EventsTagKey = "ReadDcbModel:Events";

    /// <summary>
    ///     A list of events carries no model type, so the store is found from <see cref="AggregateType" />, else from a
    ///     model the same handler reads or writes by tags, else as <see cref="StreamEventsAttribute" /> finds it.
    /// </summary>
    private IEventSourcingFrameProvider resolveProviderForEvents(IChain chain, MethodCall handlerCall,
        GenerationRules rules, IServiceContainer container)
    {
        if (AggregateType != null) return ResolveEventSourcingProvider(rules, container, AggregateType);

        var sibling = handlerCall.Method.GetParameters()
            .Where(x => x.ParameterType != typeof(IReadOnlyList<IEvent>) &&
                        (x.HasAttribute<ReadDcbModelAttribute>() || x.HasAttribute<DcbModelAttribute>()))
            .Select(x => x.ParameterType.IsNullable() ? x.ParameterType.GetInnerTypeFromNullable() : x.ParameterType)
            .Select(x => isBoundary(x) ? x.GetGenericArguments()[0] : x)
            .FirstOrDefault();

        if (sibling != null) return ResolveEventSourcingProvider(rules, container, sibling);

        return EventSourcingProviderResolution.ResolveWithoutAModelType(chain, rules, container, "ReadDcbModel");
    }

    private static void assertTagQueryLoadMethodExists(IChain chain, ParameterInfo parameter, Type handlerType,
        string read)
    {
        if (DcbModelAttribute.HasTagQueryLoadMethod(handlerType)) return;

        throw new InvalidOperationException(
            $"[ReadDcbModel] on parameter '{parameter.Name}' in {chain} requires a Load() or Before() method " +
            $"that returns an EventTagQuery to define the tag query for {read}.");
    }
}
