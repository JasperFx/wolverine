using Asp.Versioning;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.CodeGeneration.Services;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wolverine.Configuration;
using Wolverine.Http.Antiforgery;
using Wolverine.Http.CodeGen;
using Wolverine.Http.ContentNegotiation;
using Wolverine.Http.Metadata;
using Wolverine.Http.Policies;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;
using ServiceContainer = JasperFx.ServiceContainer;

namespace Wolverine.Http;

public partial class HttpChain : Chain<HttpChain, ModifyHttpChainAttribute>, ICodeFile, IEndpointNameMetadata, IEndpointSummaryMetadata, IEndpointDescriptionMetadata, IDescribeMyself, IRoutedChain, IHasEntryPointMethods
{
    /// <summary>
    ///     Can a value of this type be written out as an HTTP endpoint's response body? False for Wolverine's
    ///     non-body return types (see <see cref="IsNonBodyReturnType" />): an endpoint whose first return value is
    ///     one of them answers 204 No Content with no body, exactly as if it were marked
    ///     <see cref="EmptyResponseAttribute" />.
    /// </summary>
    public static bool IsValidResponseType(Type type) => !IsNonBodyReturnType(type);

    /// <summary>
    ///     GH-6647. Wolverine's own return types that are never an HTTP response body, because the return value
    ///     pipeline handles them as cascading messages, events to append or side effects:
    ///     <list type="bullet">
    ///         <item>
    ///             anything marked <see cref="IWolverineReturnType" />: <see cref="Wolverine.Persistence.EventSourcing.EventsToAppend" />, the stores'
    ///             <c>Events</c>, <see cref="OutgoingMessages" />, every <see cref="ISideEffect" /> (which covers every
    ///             <c>IStorageAction&lt;T&gt;</c>, <c>UnitOfWork&lt;T&gt;</c> and <c>IMartenOp</c>/<c>IPolecatOp</c>/
    ///             <c>IFisherOp</c>), <see cref="ISendMyself" /> and the rest
    ///         </item>
    ///         <item>a collection of side effects (GH-5684): <c>IEnumerable&lt;IMartenOp&gt;</c>, <c>List&lt;IPolecatOp&gt;</c>, ...</item>
    ///         <item>an untyped collection of cascading messages: <c>IEnumerable&lt;object&gt;</c>, <c>object[]</c></item>
    ///         <item>
    ///             an <c>IAsyncEnumerable&lt;T&gt;</c>, which cascades messages unless the endpoint is marked
    ///             <c>[StreamResponse]</c> (GH-6272)
    ///         </item>
    ///     </list>
    ///     One marker interface rather than a list of types is deliberate: a new non-body return type only has to
    ///     be an <see cref="IWolverineReturnType" /> (or an <see cref="ISideEffect" />) to be inferred as no body here
    ///     too. <see cref="IResponseAware" /> types such as <c>UpdatedAggregate</c> are also
    ///     <see cref="IWolverineReturnType" />s, but a later policy rewrites them into the response they stand for.
    /// </summary>
    internal static bool IsNonBodyReturnType(Type type)
    {
        return type == typeof(IEnumerable<object>)
               || type == typeof(object[])
               || type.CanBeCastTo<IWolverineReturnType>()
               || type.CanBeCastTo<IEnumerable<ISideEffect>>()
               || type.CanBeCastTo<IAsyncEnumerable<object>>();
    }

    public static readonly Variable[] HttpContextVariables =
        Variable.VariablesForProperties<HttpContext>(HttpGraph.Context);

    // GH-4171: HttpContext.RequestServices is one of the properties above, and derived variables win
    // over every variable source during arrangement -- so an endpoint (or middleware) asking for
    // IServiceProvider silently got httpContext.RequestServices no matter what ServiceProviderSource
    // said, and never registered as a service location at all. Leave IServiceProvider out of the
    // derived set and let the normal service-variable machinery answer it: IsolatedAndScoped gets
    // Wolverine's own child scope, FromHttpContextRequestServices gets httpContext.RequestServices
    // through TryReplaceServiceProvider, and both are reported to ServiceLocationPolicy.
    internal static readonly Variable[] DerivedHttpContextVariables =
        HttpContextVariables.Where(x => x.VariableType != typeof(IServiceProvider)).ToArray();

    // Used by CloneForVersion to sanitize ApiVersion text (e.g. "2024-01-01") into a legal
    // identifier suffix for OperationId. Compiled once; only ASCII alphanumerics survive.
    private static readonly Regex NonAlphanumeric = new(@"[^A-Za-z0-9]", RegexOptions.Compiled);

    internal Variable? RequestBodyVariable { get; set; }

    /// <summary>
    /// True when the request body is optional — i.e. a nullable [FromBody] member inside an
    /// [AsParameters] type. Drives both the runtime read (an empty body binds null instead of 400)
    /// and the generated OpenAPI (requestBody.required = false). See GH-3135.
    /// </summary>
    internal bool RequestBodyIsOptional { get; set; }

    // GH-5973. An optional body may be null, and a null body has nothing to validate
    internal Frame[] NullGuardOptionalBody(MethodCall validation, Frame next)
    {
        var index = Array.FindIndex(validation.Method.GetParameters(), x => x.ParameterType == RequestType);
        var body = index < 0 ? null : validation.Arguments[index] ?? RequestBodyVariable;

        return RequestBodyIsOptional && body != null
            ? [new IfElseNullGuardFrame.IfNullGuardFrame(body, validation, next)]
            : [validation, next];
    }

    // GH-5976. Only a body the compiler knows is non-nullable refuses JSON null. An oblivious one, under
    // #nullable disable, says nothing either way, so it binds null as it always has
    internal bool RequestBodyIsNonNullable { get; set; }

    internal bool RequestBodyRejectsNull => RequestBodyIsNonNullable && _parent.RejectNullRequestBodies;

    /// <summary>
    ///     GH-6276. Mirrors <see cref="WolverineHttpOptions.UseBindAsyncForParameters" />
    /// </summary>
    internal bool UsesBindAsyncForParameters => _parent.UseBindAsyncForParameters;

    /// <summary>GH-6406. See <see cref="HttpGraph.UnionSharedStatusCodesRefusedBy" /></summary>
    internal string? UnionSharedStatusCodesRefusedBy => _parent.UnionSharedStatusCodesRefusedBy;

    /// <summary>
    ///     GH-6413. For an endpoint that returns a union, the status codes that two or more cases share, each with the
    ///     case types written on it. Empty for any other endpoint. This is what an OpenAPI filter needs to describe those
    ///     cases as <c>oneOf</c>; see <see cref="WolverineHttpOptions.UnionOneOfFiltersRegistered" />
    /// </summary>
    public IReadOnlyDictionary<int, Type[]> UnionCasesSharingAStatusCode()
    {
        if (!Resources.UnionResponse.TryRead(ResourceType, out var cases)) return new Dictionary<int, Type[]>();

        return Resources.UnionResponse.SharedStatusCodes(cases)
            .ToDictionary(x => x.Key, x => x.Select(c => c.CaseType).ToArray());
    }

    /// <summary>
    ///     GH-6278. True when this endpoint negotiates media types per RFC 9110:
    ///     <see cref="NegotiateMediaTypesAttribute" /> on the method or class, or
    ///     <see cref="WolverineHttpOptions.NegotiateMediaTypes" />
    /// </summary>
    public bool NegotiatesMediaTypes => Method.Method.HasAttribute<NegotiateMediaTypesAttribute>() ||
                                        Method.HandlerType.HasAttribute<NegotiateMediaTypesAttribute>() ||
                                        _parent.NegotiateMediaTypes;

    private List<ContentTypeReader>? _contentTypeReaders;

    /// <summary>
    ///     GH-6278. The [Reads] methods that read this endpoint's request body when it negotiates media types. Empty
    ///     otherwise, so [Reads] keeps being ignored for every other endpoint
    /// </summary>
    internal IReadOnlyList<ContentTypeReader> ContentTypeReaders(Type requestType)
    {
        if (!NegotiatesMediaTypes) return [];
        return _contentTypeReaders ??= ContentTypeReader.Discover(Method.HandlerType, requestType);
    }

    private string? _fileName;
    private string? _typeNameOverride;
    private readonly List<string> _httpMethods = [];

    private readonly List<Variable> _routeVariables = [];

    private readonly HttpGraph _parent;

    private readonly List<HttpElementVariable> _querystringVariables = [];

    private readonly List<HttpElementVariable> _formValueVariables = [];

    public string OperationId { get; set; }
    public bool HasExplicitOperationId { get; private set; }

    /// <summary>
    ///     GH-6291. The <c>operationId</c> this endpoint has in an OpenAPI document. Assigned when the endpoints are
    ///     mapped, and unique across the application: a name the endpoint chose (<c>OperationId</c> on the route
    ///     attribute, <see cref="OperationId" /> changed by a policy, <c>WithName()</c> or <c>[EndpointName]</c>), or one
    ///     derived from the endpoint method, as <see cref="WolverineHttpOptions.OpenApiNaming" /> describes. Null under
    ///     <see cref="OpenApiNamingStyle.GeneratedFileNames" />, where the generated code file name is used as in 6.x.
    ///     Only the OpenAPI document reads it; the endpoint name <c>LinkGenerator</c> looks the endpoint up by is not
    ///     changed.
    /// </summary>
    public string? OpenApiOperationId { get; internal set; }

    /// <summary>
    ///     GH-6291. The OpenAPI name of a chain whose handler method says nothing about it, such as the shared method of
    ///     every <c>PublishMessage&lt;T&gt;()</c> endpoint
    /// </summary>
    internal OpenApiNameHint? OpenApiNameHint { get; set; }

    // GH-6291. The OperationId Wolverine assigned itself, so a policy that changes OperationId reads as a chosen name
    private string _defaultOperationId = null!;

    // GH-6291. True when the route attribute named the operation; ApiVersioningPolicy also makes an OperationId
    // explicit, but only to keep the endpoint names unique, so that one is still a generated name
    private bool _operationIdFromAttribute;

    // GH-6291. The EndpointNameMetadata BuildEndpoint() adds for an explicit OperationId, told apart from WithName()
    private EndpointNameMetadata? _explicitOperationIdName;
    public string? EndpointSummary { get; set; }
    public string? EndpointDescription { get; set; }

    /// <summary>
    /// This may be overridden by some IResponseAware policies in place of the first
    /// create variable of the method call
    /// </summary>
    [IgnoreDescription]
    public Variable? ResourceVariable { get; set; }

    /// <summary>
    /// Controls how content negotiation behaves when no matching content type writer is found.
    /// Default is Loose (falls back to JSON). Set to Strict to return 406 Not Acceptable.
    /// </summary>
    public ConnegMode ConnegMode { get; set; } = ConnegMode.Loose;

    /// <summary>
    /// GH-5042. System.Text.Json options for this endpoint alone, in place of the application's
    /// (<see cref="WolverineHttpOptions" />, which default to ASP.NET Core's <c>JsonOptions</c>). Null, the
    /// default, uses the application's. Lets a library's endpoints keep their own wire format whatever the
    /// host application configures
    /// </summary>
    [IgnoreDescription]
    public JsonSerializerOptions? JsonSerializerOptions { get; set; }

    // Make the assumption that the route argument has to match the parameter name
    private GeneratedType? _generatedType;

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    private Type? _handlerType;
    private string _description;
    private Type? _requestType;

    public HttpChain(MethodCall method, HttpGraph parent) : this(method, parent, null, null)
    {
    }

    /// <summary>
    ///     GH-3646: routes supplied explicitly rather than by a <see cref="WolverineHttpMethodAttribute" /> —
    ///     <see cref="HttpGraph.Add" />, and through it <c>PublishMessage&lt;T&gt;</c> / <c>SendMessage&lt;T&gt;</c> —
    ///     have to be mapped from INSIDE the constructor, not bolted on after it. <see cref="MapToRoute" /> is what
    ///     runs the parameter strategies that assign <see cref="RequestType" />, <see cref="IsFormData" /> and the
    ///     HTTP methods, and <see cref="applyMetadata" /> is the constructor's last statement. Mapping the route
    ///     afterwards left metadata built from an unassigned request type: the endpoint advertised no
    ///     <c>IAcceptsMetadata</c> at all and carried an empty <c>HttpMethodMetadata</c>, even though the chain
    ///     itself knew the request type perfectly well.
    /// </summary>
    internal HttpChain(MethodCall method, HttpGraph parent, string? httpMethod, string? url)
    {
        _description = method.ToString();
        _parent = parent ?? throw new ArgumentNullException(nameof(parent));
        Method = method ?? throw new ArgumentNullException(nameof(method));
        Method.CommentText = "The actual HTTP request handler execution";

        DisplayName = Method.ToString();

        if (tryFindResourceType(method, out var responseType))
        {
            NoContent = false;
            ResourceType = responseType;
        }
        else
        {
            NoContent = true;
            ResourceType = typeof(void);
        }

        Metadata = new RouteHandlerBuilder(new[] { this });

        if (method.Method.TryGetAttribute<WolverineHttpMethodAttribute>(out var att))
        {
            _typeNameOverride = att.TypeName;
            MapToRoute(att.HttpMethod, att.Template, att.Order);
            if (att.Name.IsNotEmpty())
            {
                DisplayName = att.Name;
            }

            if (att.RouteName.IsNotEmpty())
            {
                RouteName = att.RouteName;
            }

            if (att.OperationId.IsNotEmpty())
            {
                OperationId = att.OperationId;
                HasExplicitOperationId = true;
                _operationIdFromAttribute = true;
            }

            if (att.Summary.IsNotEmpty())
            {
                EndpointSummary = att.Summary;
            }

            if (att.Description.IsNotEmpty())
            {
                EndpointDescription = att.Description;
            }
        }

        // Applied after the attribute so an explicit route still wins, exactly as it did when HttpGraph.Add
        // called MapToRoute() on the constructed chain. See GH-3646.
        if (httpMethod != null && url != null)
        {
            MapToRoute(httpMethod, url);
        }

        OperationId ??= $"{Method.HandlerType.FullNameInCode()}.{Method.Method.Name}";
        _defaultOperationId = OperationId;

        // Apply attributes and the Configure() method if that exists too
        applyAttributesAndConfigureMethods(_parent.Rules, _parent.Container);

        // GH-6575. [RetryNow], [MaximumAttempts] and the other error policy attributes
        applyFailurePolicyAttributes();

        // Add Before/After methods from the current handler
        ApplyImpliedMiddlewareFromHandlers(_parent.Rules);

        foreach (var call in Middleware.OfType<MethodCall>().ToArray())
        {
            parent.ApplyParameterMatching(this, call);
        }

        // GH-4180. Register the deduplication refusal codes BEFORE applyMetadata() runs.
        //
        // The frames themselves cannot do this. They are woven in AssembleTypes, which is lazy and runs
        // long after the endpoint metadata has been built -- so a Produces() call from there lands on an
        // object nobody reads again, and the 409 a client can actually receive never appears in the
        // generated OpenAPI document. The status codes are known from the requirement alone, so they do
        // not need to wait for weaving.
        registerDeduplicationMetadata();
        validateDeduplicatedWithResponse();

        applyMetadata();
    }

    /// <summary>
    ///     The duplicate status code this endpoint actually answers with: whatever
    ///     <c>[Deduplicated]</c> asked for, or the application-wide
    ///     <see cref="WolverineHttpOptions.DefaultDuplicateStatusCode" /> when it asked for nothing.
    ///     Deliberately keyed off whether a code was stated rather than off its value, so an endpoint
    ///     that explicitly wants 409 keeps 409 even under an application default of something else.
    /// </summary>
    private int effectiveDuplicateStatusCode(DeduplicationRequirement requirement)
        => requirement.ExplicitDuplicateStatusCode ?? _parent.DefaultDuplicateStatusCode;

    private void registerDeduplicationMetadata()
    {
        if (Deduplication is not { } requirement) return;

        if (requirement.Required)
        {
            // Produces<ProblemDetails>, not Produces(..., contentType:). Without a response TYPE the
            // content type never reaches the generated OpenAPI document -- Swashbuckle emits the status
            // with no content at all, so a client generating from the spec cannot see that a refusal
            // carries a problem document. Covered by deduplication_openapi_document.
            Metadata.Produces<ProblemDetails>(400, "application/problem+json");
        }

        var status = effectiveDuplicateStatusCode(requirement);

        if (status is >= 200 and < 300)
        {
            Metadata.Produces(status);
        }
        else
        {
            Metadata.Produces<ProblemDetails>(status, "application/problem+json");
        }
    }

    private bool tryFindResourceType(MethodCall method, out Type resourceType)
    {
        resourceType = typeof(void);

        if (!method.Creates.Any())
        {
            return false;
        }

        if (method.Method.HasAttribute<EmptyResponseAttribute>() ||
            method.HandlerType.HasAttribute<EmptyResponseAttribute>())
        {
            return false;
        }

        var responseBody = method.Creates.First();

        resourceType = responseBody.VariableType;

        // GH-6272. An IAsyncEnumerable<T> is otherwise refused as a response (it cascades messages instead), so
        // only [StreamResponse] makes it one
        StreamedResponse = Resources.StreamedResponse.TryRead(method.Method, resourceType);
        if (StreamedResponse != null) return true;

        return IsValidResponseType(resourceType);
    }

    /// <summary>
    ///     GH-6272. Set when the endpoint is marked <see cref="StreamResponseAttribute" /> and streams its
    ///     <c>IAsyncEnumerable&lt;T&gt;</c> response
    /// </summary>
    internal Resources.StreamedResponse? StreamedResponse { get; private set; }

    public bool NoContent { get; }

    [IgnoreDescription]
    public MethodCall Method { get; }

    public Type EndpointType => Method.HandlerType;

    public string? RouteName { get; set; }

    [IgnoreDescription]
    public string? DisplayName { get; set; }
    
    public int Order { get; set; }

    [IgnoreDescription]
    public IEnumerable<string> HttpMethods => _httpMethods;

    public Type? ResourceType { get; private set; }

    internal void MapToRoute(string method, string url, int? order = null, string? displayName = null)
    {
        RoutePattern = RoutePatternFactory.Parse(url);
        _httpMethods.Fill(method);
        if (order != null)
        {
            Order = order.Value;
        }

        if (displayName.IsNotEmpty())
        {
            DisplayName = displayName;
        }

        _fileName = determineFileName();

        _description = _fileName;

        _parent.ApplyParameterMatching(this);

        // Doing this prevents middleware policies
        // from doing something stupid
        RequestType ??= typeof(void);
    }

    /// <summary>
    /// Append a deterministic suffix to the generated C# type name so two routes that would otherwise
    /// derive the same identifier (e.g. "/a$b" and "/a-b" both sanitizing to "a_b") stay unique. Called
    /// by <see cref="HttpGraph"/> only for chains whose generated name actually collides.
    /// </summary>
    internal void DisambiguateTypeName(string suffix)
    {
        _fileName = $"{_fileName}_{suffix}";
        _description = _fileName;
    }

    [IgnoreDescription]
    public RoutePattern? RoutePattern { get; internal set; }

    public Type? RequestType
    {
        get => _requestType;
        internal set
        {
            _requestType = value;
            if (_requestType != null)
            {
                applyAuditAttributes(_requestType);
            }
        }
    }

    public override string Description => _description;

    internal RouteEndpoint? Endpoint { get; private set; }

    /// <summary>
    /// Required TenancyMode for this http chain
    /// </summary>
    public TenancyMode? TenancyMode { get; set; }

    /// <summary>
    /// GH-6874. Set by the unknown tenant mapping: the endpoint answers an <c>UnknownTenantIdException</c>
    /// that escapes its generated code with the mapped 404.
    /// </summary>
    internal bool AnswersUnknownTenant { get; set; }

    /// <summary>API version declared for this endpoint via [ApiVersion] or fluent configuration. Null when the endpoint is version-neutral.</summary>
    public ApiVersion? ApiVersion { get; set; }

    /// <summary>
    /// True when this endpoint has been explicitly marked version-neutral via
    /// <see cref="Asp.Versioning.ApiVersionNeutralAttribute"/>. Neutral chains keep their declared
    /// route, are skipped by version-aware route rewriting, duplicate detection on the version axis,
    /// and response-header emission, and satisfy <see cref="ApiVersioning.UnversionedPolicy.RequireExplicit"/>.
    /// </summary>
    public bool IsApiVersionNeutral { get; set; }

    /// <summary>Sunset policy for this endpoint's API version. Populated by configuration during app startup.</summary>
    public SunsetPolicy? SunsetPolicy { get; set; }

    /// <summary>Deprecation policy for this endpoint's API version. Populated by configuration during app startup.</summary>
    public DeprecationPolicy? DeprecationPolicy { get; set; }

    /// <summary>Fluent helper to declare an API version on this chain. Returns this chain.</summary>
    public HttpChain HasApiVersion(ApiVersion version)
    {
        ApiVersion = version;
        return this;
    }

    /// <summary>
    /// Builds a fresh <see cref="HttpChain"/> from the same handler method so it can serve a
    /// distinct API version. The clone re-runs the standard ctor pipeline (attributes, configure
    /// methods, parameter matching, implied middleware), so attribute-driven policies — auth,
    /// fluent validation, before/after middleware, cascading messages — are reapplied per version.
    /// The clone's <see cref="ApiVersion"/> is set to <paramref name="version"/> and its
    /// <see cref="DeprecationPolicy"/> is set when <paramref name="isDeprecated"/> is true.
    /// </summary>
    /// <remarks>
    /// Used by multi-version expansion at bootstrap. Expansion runs before any policy in the
    /// HTTP pipeline so middleware, route prefix, and downstream policies are applied to clones
    /// uniformly with the source chain.
    /// </remarks>
    internal HttpChain CloneForVersion(ApiVersion version, bool isDeprecated)
    {
        // Each clone needs its own MethodCall so JasperFx codegen can wire each handler frame
        // independently. Re-using the source MethodCall makes the second clone's codegen throw
        // "Frame chain is being re-arranged" when JasperFx tries to set Next on a frame that's
        // already chained from the first clone.
        var clonedMethodCall = new MethodCall(Method.HandlerType, Method.Method);
        var clone = new HttpChain(clonedMethodCall, _parent)
        {
            ServiceProviderSource = ServiceProviderSource,
            ApiVersion = version
        };

        // Multi-version expansion produces N chains sharing the same handler method, so the
        // ctor-derived OperationId collides across clones. Suffix it with the version to keep
        // ASP.NET Core's "endpoint names must be globally unique" invariant intact.
        // Sanitize by replacing every non-alphanumeric character so date-based versions like
        // 2024-01-01 still produce a legal identifier (2024_01_01) instead of leaking hyphens.
        var versionSuffix = NonAlphanumeric.Replace(version.ToString(), "_");
        clone.OperationId = $"{clone.OperationId}_v{versionSuffix}";
        clone._defaultOperationId = clone.OperationId;
        clone.OpenApiNameHint = OpenApiNameHint;

        if (isDeprecated)
        {
            clone.DeprecationPolicy ??= new DeprecationPolicy();
        }

        // Strip [ApiVersion] / [MapToApiVersion] attributes that don't match this clone's version.
        // applyMetadata() copied every class- and method-level attribute onto the clone, so without
        // this pass each clone's ASP.NET Core endpoint metadata reports ALL of the multi-version
        // declarations and OpenAPI tooling reports each clone as implementing every sibling version.
        clone.Metadata.Add(builder =>
        {
            for (var i = builder.Metadata.Count - 1; i >= 0; i--)
            {
                var m = builder.Metadata[i];
                if (m is ApiVersionAttribute a && !a.Versions.Contains(version))
                    builder.Metadata.RemoveAt(i);
                else if (m is MapToApiVersionAttribute mp && !mp.Versions.Contains(version))
                    builder.Metadata.RemoveAt(i);
            }
        });

        return clone;
    }

    public static HttpChain ChainFor<T>(Expression<Action<T>> expression, HttpGraph? parent = null)
    {
        var method = ReflectionHelper.GetMethod(expression);
        var call = new MethodCall(typeof(T), method!);

        var registry = new ServiceCollection();
        registry.AddSingleton<JsonSerializerOptions>();
        registry.AddTransient<IServiceVariableSource, ServiceCollectionServerVariableSource>();

        registry.AddSingleton<IServiceContainer, ServiceContainer>();
        registry.AddSingleton<IServiceCollection>(registry);

        var serviceContainer = registry.BuildServiceProvider();
        return new HttpChain(call, parent ?? new HttpGraph(new WolverineOptions(), serviceContainer.GetRequiredService<IServiceContainer>()));
    }

    public static HttpChain ChainFor(Type handlerType, string methodName, HttpGraph? parent = null)
    {
        var call = new MethodCall(handlerType, methodName);

        var registry = new ServiceCollection();
        registry.AddSingleton<JsonSerializerOptions>();
        registry.AddTransient<IServiceVariableSource, ServiceCollectionServerVariableSource>();
        registry.AddSingleton<IServiceContainer, ServiceContainer>();
        registry.AddSingleton<IServiceCollection>(registry);

        var provider = registry.BuildServiceProvider();
        
        var serviceContainer = provider.GetRequiredService<IServiceContainer>();
        
        return new HttpChain(call, parent ?? new HttpGraph(new WolverineOptions(), serviceContainer));
    }

    public bool HasResourceType()
    {
        return ResourceType != null && ResourceType != typeof(void) && ResourceType.FullName != "Microsoft.FSharp.Core.Unit";
    }

    public override bool TryInferMessageIdentity(out PropertyInfo? property)
    {
        var atts = Method.HandlerType.GetCustomAttributes()
            .Concat(Method.Method.GetCustomAttributes())
            .Concat(Method.Method.GetParameters().SelectMany(x => x.GetCustomAttributes()))
            .OfType<IMayInferMessageIdentity>().ToArray();

        foreach (var att in atts)
        {
            if (att.TryInferMessageIdentity(this, out property)) return true;
        }
        
        property = default;
        return false;
    }

    public override bool ShouldFlushOutgoingMessages()
    {
        return true;
    }

    public override MethodCall[] HandlerCalls()
    {
        return [Method];
    }

    public override bool HasAttribute<T>()
    {
        return Method.HandlerType.HasAttribute<T>() || Method.Method.HasAttribute<T>();
    }

    public override Type? InputType()
    {
        return HasRequestType ? RequestType : ComplexQueryStringType;
    }

    public override Frame? CreateSimpleValidationFrame(Variable variable)
    {
        // Typed for the same reason as the problem-details branches of AddStopConditionIfNull below.
        Metadata.Produces<ProblemDetails>(400, "application/problem+json");
        return new SimpleValidationHttpFrame(variable, NextContinuationVariableIndex());
    }

    public override Frame? CreateRequirementResultFrame(Variable variable)
    {
        Metadata.Produces<ProblemDetails>(400, "application/problem+json");
        return new RequirementResultHttpFrame(variable, NextContinuationVariableIndex());
    }

    public override Frame[] AddStopConditionIfNull(Variable variable)
    {
        // GH-6275
        if (WritesProblemDetailsForMissingResources())
        {
            Metadata.Produces<ProblemDetails>(404, "application/problem+json");
            return
            [
                new WriteProblemDetailsIfNull(variable, null, $"Required {variable.VariableType.NameInCode()} was not found", 404)
                {
                    InPlaceOfEmpty404 = true
                }
            ];
        }

        return [new SetStatusCodeAndReturnIfEntityIsNullFrame(variable)];
    }

    /// <summary>
    ///     GH-6275. Does a 404 for a missing resource on this endpoint carry a <c>ProblemDetails</c> body? Read off
    ///     <see cref="ProblemDetailsIfMissingAttribute" /> / <see cref="NotFoundIfMissingAttribute" /> on the method,
    ///     then on the class, then <see cref="WolverineHttpOptions.MissingResourceBody" />. Off unless one of them
    ///     says so, so nothing changes for an existing endpoint.
    /// </summary>
    internal bool WritesProblemDetailsForMissingResources()
    {
        if (Method.Method.HasAttribute<ProblemDetailsIfMissingAttribute>()) return true;
        if (Method.Method.HasAttribute<NotFoundIfMissingAttribute>()) return false;
        if (Method.HandlerType.HasAttribute<ProblemDetailsIfMissingAttribute>()) return true;
        if (Method.HandlerType.HasAttribute<NotFoundIfMissingAttribute>()) return false;

        return _parent.MissingResourceBody == MissingResourceBody.ProblemDetails;
    }

    /// <summary>
    ///     GH-6275. True when a null response body is answered with a 404 that carries a <c>ProblemDetails</c> body.
    ///     Resolved with <see cref="MissingResponseBodyStatusCode" />; never true for an endpoint that answers 204.
    /// </summary>
    public bool MissingResponseBodyWritesProblemDetails { get; private set; }

    internal string MissingResponseBodyMessage =>
        $"Required {(HasResourceType() ? ResourceType!.NameInCode() : "resource")} was not found";

    /// <inheritdoc />
    /// <remarks>
    ///     GH-5947. A write that names no aggregate is the caller's mistake, so it's a 400 rather than the 500 the
    ///     load's exception used to become. A read keeps its 404: nothing is found by a missing identity.
    /// </remarks>
    public override Frame[] BuildMissingIdentityStopCondition(Variable isMissing, string detail)
    {
        Metadata.Produces<ProblemDetails>(400, "application/problem+json");
        return
        [
            new DeduplicationProblemDetailsFrame(isMissing, 400, detail,
                comment: "GH-5947: 400 for a write with no aggregate identity")
        ];
    }

    /// <inheritdoc />
    /// <remarks>
    ///     GH-4180. An HTTP endpoint owes its caller an answer, so a refused request gets a status code
    ///     rather than the silent discard a message handler gets. Both codes are registered as endpoint
    ///     metadata so they show up in OpenAPI — a 409 a client can receive but cannot discover from the
    ///     generated spec is a contract change hidden from exactly the people who need it.
    /// </remarks>
    public override Frame[] BuildDeduplicationStopCondition(Variable condition, DeduplicationOutcome outcome,
        DeduplicationRequirement requirement)
    {
        var key = requirement.Key ?? DeduplicationRequirement.DefaultHeaderName;

        if (outcome == DeduplicationOutcome.MissingId)
        {
            // Metadata is registered in registerDeduplicationMetadata() during construction, not here --
            // this runs during the lazy AssembleTypes pass, too late for the endpoint metadata build.
            return
            [
                new DeduplicationProblemDetailsFrame(condition, 400,
                    $"This endpoint requires a logical deduplication id in the '{key}' header")
            ];
        }

        var status = effectiveDuplicateStatusCode(requirement);
        var recordDuplicate = BuildDeduplicationOutcomeFrame(DeduplicatedExecutionOutcome.Duplicate);

        // A success code means the application has declared a replayed request benign, so there is
        // nothing to explain and a problem document would be actively wrong. Anything else is a
        // refusal, and a refusal without a reason is a status code the caller has to guess at.
        if (status is >= 200 and < 300)
        {
            return [new DeduplicationStatusCodeFrame(condition, status, recordDuplicate)];
        }

        return
        [
            new DeduplicationProblemDetailsFrame(condition, status,
                $"A request with this '{key}' has already been handled", recordDuplicate)
        ];
    }

    /// <inheritdoc />
    public override Frame? BuildDeduplicationOutcomeFrame(DeduplicatedExecutionOutcome outcome)
        => new RecordHttpDeduplicationOutcomeFrame(outcome);

    /// <summary>
    ///     GH-5206. When the <c>[Deduplicated]</c> claim rides the endpoint's own transaction, a concurrent repeat can miss
    ///     the up-front check, read the first request's committed work and fail over it before its commit. Hold the
    ///     response back until the commit, so such a failure is answered as the duplicate it is. Idempotent.
    /// </summary>
    private void watchForDuplicateRefusals(GenerationRules rules, IServiceContainer container)
    {
        if (Deduplication is not { } requirement) return;
        if (!Tags.TryGetValue(TransactionalDeduplicationTag.Key, out var raw) ||
            raw is not TransactionalDeduplicationTag tag) return;
        if (Middleware.OfType<WatchForDuplicateRefusalFrame>().Any()) return;

        // Without the provider naming its commit there is no telling a failure before it from one in it
        if (tag.Deduplication.Commit is not { } commit || !Postprocessors.Contains(commit)) return;

        var claim = Middleware.IndexOf(tag.Deduplication.Claim);
        if (claim < 0) return;

        var status = effectiveDuplicateStatusCode(requirement);
        var key = requirement.Key ?? DeduplicationRequirement.DefaultHeaderName;

        // The same answer BuildDeduplicationStopCondition gives a duplicate
        var detail = status is >= 200 and < 300 ? null : $"A request with this '{key}' has already been handled";

        Middleware.Insert(claim + 1,
            new WatchForDuplicateRefusalFrame(tag.DeduplicationId, this.DetermineAncillaryStoreType(), status, detail));
        Postprocessors.Insert(Postprocessors.IndexOf(commit), new MarkDeduplicationCommitStartedFrame());

        // GH-5835: an endpoint that commits the session itself commits this request's claim with it, ahead of the commit
        // above. A failure after that is the endpoint's own, not a refusal over a concurrent request's work
        if (rules.GetPersistenceProviders(this, container) is IDatabaseCommitHookProvider commits &&
            commits.TryBuildDatabaseCommitHook(this, MarkDeduplicationClaimCommittedMethod, out var hook))
        {
            Middleware.Insert(claim + 2, hook);
        }
    }

    private static readonly MethodInfo MarkDeduplicationClaimCommittedMethod =
        typeof(HttpHandler).GetMethod(nameof(HttpHandler.MarkDeduplicationClaimCommitted))!;

    /// <inheritdoc />
    /// <remarks>
    ///     GH-4501. An HTTP chain has a second failure mode the shared frame cannot see: a refusal that is
    ///     a status code rather than an exception. Give the claim back on either.
    /// </remarks>
    public override Frame BuildDeduplicationReleaseFrame(Variable deduplicationId)
    {
        return new ReleaseDeduplicationIdOnHttpFailureFrame(deduplicationId, AncillaryStoreType)
        {
            RecordClaimKept = BuildDeduplicationOutcomeFrame(DeduplicatedExecutionOutcome.Claimed)
        };
    }

    public override Frame[] AddStopConditionIfNull(Variable data, Variable? identity, IDataRequirement requirement)
    {
        // AddStopConditionIfNull declares the identity nullable, so an entity addressed by
        // something other than a single identity variable has none for the stock message to name.
        var message = requirement.MissingMessage ?? (identity == null
            ? $"Required {data.VariableType.NameInCode()} was not found"
            : $"Unknown {data.VariableType.NameInCode()} with identity {{Id}}");
        
        switch (requirement.OnMissing)
        {
            case OnMissing.Simple404:
                // GH-6275. The endpoint or the application asked for a problem body with every missing resource
                if (WritesProblemDetailsForMissingResources())
                {
                    Metadata.Produces<ProblemDetails>(404, "application/problem+json");
                    return [new WriteProblemDetailsIfNull(data, identity, message, 404) { InPlaceOfEmpty404 = true }];
                }

                Metadata.Produces(404);
                return [new SetStatusCodeAndReturnIfEntityIsNullFrame(data)];
                
            // Produces<ProblemDetails>, not Produces(..., contentType:). Without a response TYPE the content
            // never reaches the generated OpenAPI document -- Swashbuckle emits the status with no content and
            // Microsoft.AspNetCore.OpenApi an empty schema -- so a client generating from the spec cannot see
            // that the miss carries a problem document. Covered by openapi_shape_tests and
            // entity_miss_swashbuckle_document.
            case OnMissing.ProblemDetailsWith400:
                Metadata.Produces<ProblemDetails>(400, "application/problem+json");
                return [new WriteProblemDetailsIfNull(data, identity, message, 400)];
            case OnMissing.ProblemDetailsWith404:
                Metadata.Produces<ProblemDetails>(404, "application/problem+json");
                return [new WriteProblemDetailsIfNull(data, identity, message, 404)];

            case OnMissing.EmptyContentWith204:
                Metadata.Produces(204);
                return [new SetStatusCodeAndReturnIfEntityIsNullFrame(data, 204)];

            default:
                return [new ThrowRequiredDataMissingExceptionFrame(data, identity, message)];
        }
    }

    // GET and QUERY (RFC 10008) are the safe, side effect free reads where "there is nothing here" is a
    // benign answer rather than a failure. Anywhere else, a 204 in place of a resource would quietly turn
    // a failed command into an apparent success.
    private static readonly string[] ReadOnlyHttpMethods = ["GET", "QUERY"];

    internal bool IsReadOnlyEndpoint()
    {
        return _httpMethods.Count > 0 && _httpMethods.All(x => ReadOnlyHttpMethods.Contains(x));
    }

    /// <summary>
    ///     The status code written when this endpoint's response body is null. 404 unless
    ///     <see cref="NoContentIfMissingAttribute" /> or <c>WolverineHttpOptions.OnMissingResponseBody</c> says
    ///     otherwise. Resolved once at bootstrapping time by <see cref="ResolveMissingResponseBody" />.
    /// </summary>
    public int MissingResponseBodyStatusCode { get; private set; } = 404;

    private bool _missingResponseBodyIsExplicit;

    /// <summary>
    ///     Read <see cref="NoContentIfMissingAttribute" /> / <see cref="NotFoundIfMissingAttribute" /> off the
    ///     endpoint method, then the endpoint class. Done at construction time rather than in
    ///     <see cref="ResolveMissingResponseBody" /> so that a chain built outside of <see cref="HttpGraph" /> --
    ///     <see cref="ChainFor{T}" /> in tests, most notably -- still honors the attributes.
    /// </summary>
    private void readMissingResponseBodyAttributes()
    {
        if (tryReadMissingResponseBodyAttribute(Method.Method, out var fromMethod))
        {
            MissingResponseBodyStatusCode = fromMethod;
            _missingResponseBodyIsExplicit = true;
        }
        else if (tryReadMissingResponseBodyAttribute(Method.HandlerType, out var fromClass))
        {
            MissingResponseBodyStatusCode = fromClass;
            _missingResponseBodyIsExplicit = true;
        }
    }

    /// <summary>
    ///     Apply the application wide <c>WolverineHttpOptions.OnMissingResponseBody</c> to any endpoint that did
    ///     not declare its own answer.
    /// </summary>
    internal void ResolveMissingResponseBody(WolverineHttpOptions options)
    {
        if (_missingResponseBodyIsExplicit)
        {
            return;
        }

        // The global default deliberately does NOT reach non-read endpoints. Unlike the attribute -- where the
        // author is naming one endpoint and a mistake should be loud -- a single application wide setting would
        // otherwise silently reshape every POST/PUT/DELETE response in the system.
        MissingResponseBodyStatusCode =
            options.OnMissingResponseBody == OnMissingResponseBody.NoContent204 && IsReadOnlyEndpoint() ? 204 : 404;
    }

    /// <summary>
    ///     GH-6275. Called right after <see cref="ResolveMissingResponseBody" />, for every chain, explicit or not
    /// </summary>
    internal void ResolveMissingResponseBodyProblem()
    {
        MissingResponseBodyWritesProblemDetails =
            MissingResponseBodyStatusCode == 404 && WritesProblemDetailsForMissingResources();
    }

    private static bool tryReadMissingResponseBodyAttribute(MemberInfo member, out int statusCode)
    {
        if (member.HasAttribute<NoContentIfMissingAttribute>())
        {
            statusCode = 204;
            return true;
        }

        if (member.HasAttribute<NotFoundIfMissingAttribute>())
        {
            statusCode = 404;
            return true;
        }

        statusCode = 404;
        return false;
    }

    /// <summary>
    ///     Fail fast on a [NoContentIfMissing] that could never be honored. Both checks depend only on the
    ///     attributes and the HTTP method, so this runs at construction time -- the same place as the GH-3648
    ///     request body guard -- rather than waiting for the endpoint to be requested and answer wrongly.
    /// </summary>
    private void assertMissingResponseBodyAttributesAreLegal()
    {
        assertNotBothAttributes(Method.Method, "method");
        assertNotBothAttributes(Method.HandlerType, "class");

        if (Method.Method.HasAttribute<NoContentIfMissingAttribute>())
        {
            assertIsReadOnlyEndpointForNoContent(false);
        }
        // Only reached when the method itself said nothing -- a method level [NotFoundIfMissing] is the
        // documented way to keep one non-read endpoint inside a class that is otherwise all GETs.
        else if (Method.HandlerType.HasAttribute<NoContentIfMissingAttribute>() &&
                 !Method.Method.HasAttribute<NotFoundIfMissingAttribute>())
        {
            assertIsReadOnlyEndpointForNoContent(true);
        }
    }

    private void assertNotBothAttributes(MemberInfo member, string level)
    {
        // GH-6275
        if (member.HasAttribute<ProblemDetailsIfMissingAttribute>() && member.HasAttribute<NotFoundIfMissingAttribute>())
        {
            throw new InvalidHttpEndpointException(
                $"HTTP endpoint {Method.HandlerType.FullNameInCode()}.{Method.Method.Name} has both " +
                $"[ProblemDetailsIfMissing] and [NotFoundIfMissing] on the same {level}. These are mutually " +
                "exclusive -- keep whichever one you meant.");
        }

        if (member.HasAttribute<NoContentIfMissingAttribute>() && member.HasAttribute<NotFoundIfMissingAttribute>())
        {
            throw new InvalidHttpEndpointException(
                $"HTTP endpoint {Method.HandlerType.FullNameInCode()}.{Method.Method.Name} has both " +
                $"[NoContentIfMissing] and [NotFoundIfMissing] on the same {level}. These are mutually " +
                "exclusive -- keep whichever one you meant.");
        }
    }

    private void assertIsReadOnlyEndpointForNoContent(bool fromClass)
    {
        if (IsReadOnlyEndpoint())
        {
            return;
        }

        var placement = fromClass
            ? $"[NoContentIfMissing] is declared on {Method.HandlerType.FullNameInCode()}, which also holds this endpoint. Either move it onto the individual GET/QUERY methods in that class, or mark this one [NotFoundIfMissing]"
            : $"[NoContentIfMissing] is declared on {Method.HandlerType.FullNameInCode()}.{Method.Method.Name}. Remove it";

        throw new InvalidHttpEndpointException(
            $"HTTP endpoint {Method.HandlerType.FullNameInCode()}.{Method.Method.Name} is mapped to " +
            $"{(_httpMethods.Count == 0 ? "no HTTP method" : _httpMethods.Join("/"))} {RoutePattern?.RawText}, " +
            $"but {placement}. An empty 204 in place of a response body is only meaningful on the safe, side " +
            "effect free reads -- GET and QUERY. On any other HTTP method it would turn a failed request into " +
            "an apparent success for the caller.");
    }

    /// <summary>
    ///     <see cref="OnMissing.EmptyContentWith204" /> forces the entity to be treated as required on GET or QUERY
    ///     endpoints. Running the endpoint with a null entity so it can return an empty body anyway buys nothing,
    ///     and it is the one configuration where "not required" and "answer 204" contradict each other.
    /// </summary>
    public override bool IsDataRequired(IDataRequirement requirement)
    {
        if (requirement.OnMissing == OnMissing.EmptyContentWith204 && IsReadOnlyEndpoint())
        {
            return true;
        }

        return requirement.Required;
    }

    public override string ToString()
    {
        return _fileName!;
    }

    public OptionsDescription ToDescription()
    {
        var description = new OptionsDescription(this);
        description.AddValue(nameof(HttpMethods), HttpMethods.ToArray());

        description.AddValue("Route", RoutePattern?.RawText ?? string.Empty);

        if (Tags.Any())
        {
            description.AddValue("Tags", Tags.Select(pair => $"{pair.Key} = {pair.Value}").Join(", "));
        }

        description.AddValue("Endpoint", $"{Method.HandlerType.FullNameInCode()}.{Method.MethodSignature}");

        return description;
    }

    public override bool RequiresOutbox()
    {
        return ServiceDependencies(_parent.Container, Type.EmptyTypes).Contains(typeof(IMessageBus)) || ServiceDependencies(_parent.Container, Type.EmptyTypes).Contains(typeof(MessageContext));
    }

    private void applyMetadata()
    {
        if (RoutePattern != null)
        {
            foreach (var parameter in RoutePattern.Parameters)
            {
                Metadata.WithMetadata(new FromRouteMetadata(parameter.Name));
            }
        }

        Metadata
            .WithMetadata(this)
            .WithMetadata(new WolverineMarker())
            .WithMetadata(new HttpMethodMetadata(_httpMethods));
            //.WithMetadata(Method.Method);

        assertMissingResponseBodyAttributesAreLegal();
        readMissingResponseBodyAttributes();

        // Checked outside the HasRequestType branch below on purpose. On a GET a complex parameter binds
        // from the query string rather than the body, so no Accepts metadata is produced -- but the
        // attribute itself still reaches the endpoint metadata through the GetCustomAttributes() loop at
        // the end of this method, and ContentTypeEndpointSelectorPolicy filters candidates on the
        // attribute directly. The endpoint is just as unreachable, via the other policy. See GH-3648.
        if (Method.Method.TryGetAttribute<AcceptsContentTypeAttribute>(out var declaredAccepts))
        {
            assertCanReceiveARequestBody(
                $"it is decorated with [AcceptsContentType(\"{declaredAccepts.ContentTypes.Join("\", \"")}\")]");
        }

        if (StreamsMultipartBody)
        {
            assertNothingElseReadsTheMultipartBody();
            assertCanReceiveARequestBody("it takes a MultipartReader, which streams the request body");
            Metadata.Accepts(typeof(MultipartReader), false, "multipart/form-data");
        }
        else if (HasRequestType && ReadsRequestBody)
        {
            if (IsFormData)
            {
                assertCanReceiveARequestBody("its [AsParameters] or [FromForm] members bind from a form");
                Metadata.Accepts(RequestType, true, "application/x-www-form-urlencoded", "multipart/form-data");
            }
            else if (declaredAccepts != null)
            {
                Metadata.Accepts(RequestType, false, declaredAccepts.ContentTypes[0],
                    declaredAccepts.ContentTypes[1..]);
            }
            else if (MergePatchTypes.IsMergePatch(RequestType))
            {
                // GH-6277: a JSON Merge Patch body, under its own media type or plain JSON
                Metadata.Accepts(RequestType, false, "application/merge-patch+json", "application/json");
            }
            else if (ContentTypeReaders(RequestType) is { Count: > 0 } readers)
            {
                // GH-6278: every content type a [Reads] method reads, then JSON
                Metadata.Accepts(RequestType, false, readers[0].ContentType,
                    readers.Skip(1).Select(x => x.ContentType).Append("application/json").ToArray());
            }
            else
            {
                Metadata.Accepts(RequestType, false, "application/json");
            }

            // GH-6565. Described when the endpoint is built, see describeProblemDetailsContinuations()
            _readsJsonBody = !IsFormData;
        }
        else if (FileParameters.Any())
        {
            assertCanReceiveARequestBody(
                $"it takes the file parameter '{FileParameters[0].Name}', which is read from a form");
            Metadata.Accepts(typeof(IFormFile), true, "application/x-www-form-urlencoded", "multipart/form-data");
        }

        applyRawBodyMetadata(declaredAccepts);

        applyAntiforgeryMetadata();

        foreach (var attribute in Method.HandlerType.GetCustomAttributes()) Metadata.WithMetadata(attribute);
        foreach (var attribute in Method.Method.GetCustomAttributes()) Metadata.WithMetadata(attribute);
    }

    // GET and HEAD only. DELETE is deliberately NOT included: a request body on DELETE has no defined
    // semantics but is not forbidden, and some APIs do rely on it -- failing those at startup would be a
    // gratuitous break. See GH-3648.
    private static readonly string[] BodylessHttpMethods = ["GET", "HEAD"];

    /// <summary>
    ///     Fail fast when a chain would advertise a request body on an HTTP method that cannot carry one.
    ///     This is never a configuration anyone wants: ASP.NET Core's <c>AcceptsMatcherPolicy</c> compiles
    ///     <c>IAcceptsMetadata</c> into content-type edges in the route matcher, so such an endpoint is
    ///     silently dropped from candidate selection and every request to it returns a bare <b>404</b> --
    ///     not a 415, not an error, and nothing is logged. That is what made GH-3591/GH-3630 so hard to
    ///     diagnose, and the endpoint is unreachable either way. See GH-3648.
    /// </summary>
    private void assertCanReceiveARequestBody(string why)
    {
        if (_httpMethods.Count == 0 || !_httpMethods.All(x => BodylessHttpMethods.Contains(x)))
        {
            return;
        }

        throw new InvalidHttpBindingException(
            $"HTTP endpoint {Method.HandlerType.FullNameInCode()}.{Method.Method.Name} is mapped to " +
            $"{_httpMethods.Join("/")} {RoutePattern?.RawText}, but declares a request body because {why}. " +
            $"A {_httpMethods.Join("/")} request carries no body, so ASP.NET Core would drop this endpoint from " +
            "route matching entirely and every request to it would return 404. Either map it to a method that " +
            "takes a body (POST/PUT/PATCH), or bind from the query string, route, or headers instead.");
    }

    private void assertNothingElseReadsTheMultipartBody()
    {
        var other = FileParameters.Any() ? $"the file parameter '{FileParameters[0].Name}'"
            : IsFormData ? "a form binding"
            : HasRequestType && ReadsRequestBody ? $"the request body type {RequestType.FullNameInCode()}"
            : null;

        if (other == null) return;

        throw new InvalidHttpBindingException(
            $"HTTP endpoint {Method.HandlerType.FullNameInCode()}.{Method.Method.Name} takes a MultipartReader, " +
            $"which streams the request body, but also reads the body through {other}. The body can only be read " +
            "once: read every part from the MultipartReader instead.");
    }

    /// <summary>
    ///     GH-6274. Fail fast on a raw body that cannot be read the way the endpoint asks, and advertise the content
    ///     types an <see cref="AcceptsContentTypeAttribute" /> names. Without one, a raw body endpoint adds no
    ///     <c>Accepts</c> metadata at all, so routing lets every content type through (a webhook does not get to pick
    ///     its sender's Content-Type); the OpenAPI document still describes it as <c>text/plain</c> or
    ///     <c>application/octet-stream</c>. <c>[Consumes]</c> is <c>IAcceptsMetadata</c> itself and narrows routing
    ///     on its own, as it does for any endpoint.
    /// </summary>
    private void applyRawBodyMetadata(AcceptsContentTypeAttribute? declaredAccepts)
    {
        if (RawBodyVariable is not { } raw) return;

        var type = raw.VariableType;
        assertCanReceiveARequestBody($"it binds the raw request body to a {type.NameInCode()} parameter");

        var other = FileParameters.Any() ? $"the file parameter '{FileParameters[0].Name}'"
            : StreamsMultipartBody ? "a MultipartReader"
            : IsFormData ? "a form binding"
            : RawBodyStrategy.IsStreamed(type) && HasRequestType && ReadsRequestBody
                ? $"the JSON request body {RequestType.FullNameInCode()}"
                : null;

        if (other != null)
        {
            var advice = RawBodyStrategy.IsStreamed(type)
                ? "A Stream or PipeReader hands the endpoint the body itself, which can only be read once. Bind the raw body as a byte[], ReadOnlyMemory<byte> or string to read it beside a JSON body, or read everything from the stream."
                : "Only a JSON request body can be read beside a raw body.";

            throw new InvalidHttpBindingException(
                $"HTTP endpoint {Method.HandlerType.FullNameInCode()}.{Method.Method.Name} binds the raw request body to a " +
                $"{type.NameInCode()} parameter, but also reads the body through {other}. {advice}");
        }

        // A JSON body beside the raw one already declared its Accepts metadata above
        if (declaredAccepts != null && !(HasRequestType && ReadsRequestBody))
        {
            Metadata.Accepts(type, false, declaredAccepts.ContentTypes[0], declaredAccepts.ContentTypes[1..]);
        }
    }

    private void applyAntiforgeryMetadata()
    {
        var requirement = AntiforgeryRequirement();
        if (requirement == null) return;

        assertShortCircuitDoesNotSkipAntiforgery(requirement.Value);

        Metadata.WithMetadata(requirement.Value
            ? WolverineAntiforgeryMetadata.Required
            : WolverineAntiforgeryMetadata.NotRequired);
    }

    /// <summary>
    ///     What Wolverine decides about antiforgery (CSRF) validation for this endpoint: <c>true</c> when it
    ///     requires validation, <c>false</c> when it explicitly opted out with <see cref="DisableAntiforgeryAttribute" />,
    ///     and <c>null</c> when it has no say (no antiforgery metadata at all).
    /// </summary>
    internal bool? AntiforgeryRequirement()
    {
        // Check for explicit opt-out via [DisableAntiforgery] on method or class
        if (Method.Method.HasAttribute<DisableAntiforgeryAttribute>() ||
            Method.HandlerType.HasAttribute<DisableAntiforgeryAttribute>())
        {
            return false;
        }

        // Check for explicit opt-in via [ValidateAntiforgery] on method or class, or RequireAntiforgeryOnAll()
        if (_parent.RequireAntiforgeryOnAll ||
            Method.Method.HasAttribute<ValidateAntiforgeryAttribute>() ||
            Method.HandlerType.HasAttribute<ValidateAntiforgeryAttribute>())
        {
            return true;
        }

        // Form data and file upload endpoints, on by default on .NET 11 (GH-5147); see
        // WolverineHttpOptions.AutoAntiforgeryOnFormEndpoints()
        if (_parent.AutoAntiforgeryOnFormEndpoints && (IsFormData || FileParameters.Any() || StreamsMultipartBody))
        {
            return true;
        }

        return null;
    }

    /// <summary>
    ///     Is the endpoint marked with ASP.NET Core 11's <c>[ShortCircuit]</c> attribute on its method or class? The
    ///     attribute reaches the endpoint metadata with every other attribute, which is all routing needs to run it
    ///     short-circuited. Always false on .NET 10, which has no such attribute. GH-5147.
    /// </summary>
    internal bool IsShortCircuited()
    {
#if NET11_0_OR_GREATER
        return Method.Method.HasAttribute<ShortCircuitAttribute>() ||
               Method.HandlerType.HasAttribute<ShortCircuitAttribute>();
#else
        return false;
#endif
    }

    /// <summary>
    ///     A short-circuited endpoint ([ShortCircuit]) runs inside the routing middleware, so
    ///     no antiforgery middleware ever sees the request. ASP.NET Core refuses such an endpoint on every request
    ///     ("contains anti-forgery metadata, but this endpoint is marked with short circuit"); say so at startup
    ///     instead. GH-5147.
    /// </summary>
    private void assertShortCircuitDoesNotSkipAntiforgery(bool requiresValidation)
    {
        if (!requiresValidation || !IsShortCircuited()) return;

        throw new InvalidHttpEndpointException(
            $"HTTP endpoint {Method.HandlerType.FullNameInCode()}.{Method.Method.Name} ({_httpMethods.Join("/")} {RoutePattern?.RawText}) " +
            "is marked [ShortCircuit] but requires antiforgery (CSRF) validation" +
            (IsFormData || FileParameters.Any() || StreamsMultipartBody ? ", which form and file upload endpoints get by default" : "") +
            ". A short-circuited endpoint runs inside the routing middleware, before any antiforgery middleware, so " +
            "ASP.NET Core would refuse every request to it. Either remove [ShortCircuit], or add [DisableAntiforgery] " +
            "to accept the request without CSRF protection.");
    }

    public HttpElementVariable? TryFindOrCreateFormValue(ParameterInfo parameter)
    {
        var parameterName = parameter.Name;
        var key = parameterName;
        var parameterType = parameter.ParameterType;

        if (parameter.TryGetAttribute<FromFormAttribute>(out var att) && att.Name.IsNotEmpty())
        {
            key = att.Name;
        }

        var variable = TryFindOrCreateFormValue(parameterType, parameterName!, key);

        if (variable is not null)
        {
            variable.BoundParameter ??= parameter;
        }

        return UseDeclaredDefault(variable, parameter);
    }

    /// <summary>
    /// GH-5099: a parameter bound from the query string, form, a header or an optional route value keeps its
    /// declared C# default value (<c>int limit = 100</c>) when the request omits the value, as in ASP.NET Core
    /// Minimal APIs.
    /// </summary>
    internal static TVariable? UseDeclaredDefault<TVariable>(TVariable? variable, ParameterInfo parameter)
        where TVariable : Variable
    {
        if (variable?.Creator is ReadHttpFrame frame)
        {
            frame.UseDeclaredDefaultOf(parameter);
        }

        return variable;
    }
    
    // GH-6861: every single-value reading frame carries WolverineHttpOptions.ParseDateOnlyAsIsoOnly
    private ReadHttpFrame readHttpFrame(BindingSource source, Type parameterType, string parameterName,
        bool isOptional = false, bool rejectUnparseableValue = false)
    {
        return new ReadHttpFrame(source, parameterType, parameterName, isOptional, rejectUnparseableValue)
        {
            IsoDateOnly = _parent.ParseDateOnlyAsIsoOnly
        };
    }

 public HttpElementVariable? TryFindOrCreateFormValue(Type parameterType, string parameterName, string? key = null){
        key ??= parameterName;
        var variable = _formValueVariables.FirstOrDefault(x => x.Name == key);
        if (variable == null)
        {   
            if (parameterType == typeof(string))
            {
                variable = readHttpFrame(BindingSource.Form, parameterType,key).Variable;
                variable.Name = key;
                _formValueVariables.Add(variable);
            }
            if (parameterType == typeof(string[]))
            {
                variable = new ParsedArrayFormValue(parameterType, parameterName).Variable;
                variable.Name = key;
                _formValueVariables.Add(variable);
            }

            if (parameterType.IsNullable())
            {
                var inner = parameterType.GetInnerTypeFromNullable();
                if (RouteParameterStrategy.CanParse(inner))
                {
                    variable = readHttpFrame(BindingSource.Form, parameterType,key).Variable;
                    variable.Name = key;
                    _formValueVariables.Add(variable);
                }
            }
            
            if (parameterType.IsArray && RouteParameterStrategy.CanParse(parameterType.GetElementType()!))
            {
                variable = new ParsedArrayFormValue(parameterType, parameterName)
                {
                    IsoDateOnly = _parent.ParseDateOnlyAsIsoOnly
                }.Variable;
                variable.Name = key;
                _formValueVariables.Add(variable);
            }

            if (ParsedCollectionQueryStringValue.CanParse(parameterType))
            {
                variable = new ParsedCollectionFormValue(parameterType, parameterName)
                {
                    IsoDateOnly = _parent.ParseDateOnlyAsIsoOnly
                }.Variable;
                variable.Name = key;
                _formValueVariables.Add(variable);
            }

            if (RouteParameterStrategy.CanParse(parameterType))
            {
                variable = readHttpFrame(BindingSource.Form, parameterType,key).Variable;
                variable.Name = key;
                _formValueVariables.Add(variable);
            }
        }
        else if (variable.VariableType != parameterType)
        {
            throw new InvalidHttpBindingException(
                $"The form value parameter '{key}' cannot be used for multiple target types");
        }

        return variable;
    }
 
    public bool FindQuerystringVariable(Type variableType, string routeOrParameterName, [NotNullWhen(true)]out Variable? variable)
    {
        var matched = Method.Method.GetParameters()
            .FirstOrDefault(x => x.ParameterType == variableType && x.Name != null && x.Name.EqualsIgnoreCase(routeOrParameterName));
        if (matched is not null)
        {
            variable = TryFindOrCreateQuerystringValue(matched);
            if (variable is not null)
            {
                return true;
            }
        }

        variable = null;
        return false;
    }

    public HttpElementVariable? TryFindOrCreateQuerystringValue(ParameterInfo parameter)
    {
        var parameterName = parameter.Name;
        var key = parameterName;
        var parameterType = parameter.ParameterType;

        if (parameter.TryGetAttribute<FromQueryAttribute>(out var att) && att.Name.IsNotEmpty())
        {
            key = att.Name;
        }

        var variable = TryFindOrCreateQuerystringValue(parameterType, parameterName!, key);

        if (variable is not null)
        {
            variable.BoundParameter ??= parameter;
        }

        return UseDeclaredDefault(variable, parameter);
    }

    public HttpElementVariable? TryFindOrCreateQuerystringValue(Type parameterType, string parameterName, string? key = null)
    {
        key ??= parameterName;
        var variable = _querystringVariables.FirstOrDefault(x => x.Name == key);
        if (variable == null)
        {
            variable = createQuerystringValue(parameterType, parameterName, key);
            if (variable != null)
            {
                _querystringVariables.Add(variable);
            }
        }
        else if (variable.VariableType != parameterType)
        {
            throw new InvalidHttpBindingException(
                $"The query string parameter '{key}' cannot be used for multiple target types");
        }

        return variable;
    }

    /// <summary>
    /// Creates the reading frame + variable for a query string value WITHOUT registering it in
    /// <c>_querystringVariables</c>. GH-4314: the postprocessor binding pass in HttpChain.Codegen.cs
    /// needs exactly this creation logic, but that pass runs at codegen time, which is lazy — and
    /// <c>_querystringVariables</c> feeds the OpenAPI description (fillQuerystringParameters), so
    /// registering from codegen would make the rendered description depend on whether the chain
    /// happened to compile before or after the ApiDescription was read.
    /// </summary>
    private HttpElementVariable? createQuerystringValue(Type parameterType, string parameterName, string key)
    {
        HttpElementVariable? variable = null;

        if (parameterType == typeof(string))
        {
            variable = readHttpFrame(BindingSource.QueryString, parameterType, key).Variable;
            variable.Name = key;

            if (variable.Usage == "tenantId")
            {
                variable.OverrideName("tenantIdString");
            }
        }

        if (parameterType == typeof(string[]))
        {
            variable = new ParsedArrayQueryStringValue(parameterType, key).Variable;
            variable.Name = key;
        }

        if (parameterType.IsNullable())
        {
            var inner = parameterType.GetInnerTypeFromNullable();
            if (RouteParameterStrategy.CanParse(inner))
            {
                //variable = new ParsedNullableQueryStringValue(parameterType, parameterName).Variable;
                _parent.WarnOnceAboutLenientQueryBinding();
                variable = readHttpFrame(BindingSource.QueryString, parameterType, key,
                    rejectUnparseableValue: _parent.RejectUnparseableQueryValues).Variable;
                variable.Name = key;
            }
        }

        if (parameterType.IsArray && RouteParameterStrategy.CanParse(parameterType.GetElementType()!))
        {
            _parent.WarnOnceAboutLenientQueryBinding();
            variable = new ParsedArrayQueryStringValue(parameterType, key,
                rejectUnparseableValue: _parent.RejectUnparseableQueryValues)
            {
                IsoDateOnly = _parent.ParseDateOnlyAsIsoOnly
            }.Variable;
            variable.Name = key;
        }

        if (ParsedCollectionQueryStringValue.CanParse(parameterType))
        {
            _parent.WarnOnceAboutLenientQueryBinding();
            variable = new ParsedCollectionQueryStringValue(parameterType, key,
                rejectUnparseableValue: _parent.RejectUnparseableQueryValues)
            {
                IsoDateOnly = _parent.ParseDateOnlyAsIsoOnly
            }.Variable;
            variable.Name = key;
        }

        if (RouteParameterStrategy.CanParse(parameterType))
        {
            //variable = new ParsedQueryStringValue(parameterType, parameterName).Variable;
            _parent.WarnOnceAboutLenientQueryBinding();
            variable = readHttpFrame(BindingSource.QueryString, parameterType, parameterName,
                rejectUnparseableValue: _parent.RejectUnparseableQueryValues).Variable;
            variable.Name = key;
        }

        return variable;
    }

    // GH-6773. Another endpoint of the class is never its middleware, whatever its name, and neither is this chain's own
    // method, which has no HTTP method attribute when HttpGraph.Add routed it. Compared by metadata definition: the two
    // MethodInfos can be reflected off different types, the base class that declares the method and the endpoint type
    //
    // GH-6790. A sibling routed only through HttpGraph.Add has no attribute either, so any method another chain of the
    // graph already routes for this endpoint type is an entry point too. WolverineHttpOptions.PublishMessage(),
    // SendMessage() and an HttpGraph.Add() call in MapWolverineEndpoints(opts => ...) all run before discovery builds
    // the attributed endpoints, so those chains are in the graph by the time their siblings ask
    bool IHasEntryPointMethods.IsEntryPoint(MethodInfo method) =>
        method.HasAttribute<WolverineHttpMethodAttribute>() || method.HasSameMetadataDefinitionAs(Method.Method) ||
        _parent.Chains.Any(x => x != this && x.Method.HandlerType == Method.HandlerType &&
                                x.Method.Method.HasSameMetadataDefinitionAs(method));

    private readonly Dictionary<string, Type> _declaredRouteParameterTypes = new(StringComparer.OrdinalIgnoreCase);

    IReadOnlyList<string> IRoutedChain.RouteParameterNames =>
        RoutePattern?.Parameters.Select(x => x.Name).ToArray() ?? [];

    IReadOnlyList<string> IRoutedChain.RouteParameterConstraints(string routeParameterName) =>
        RoutePattern?.Parameters
            .FirstOrDefault(x => x.Name.EqualsIgnoreCase(routeParameterName))?
            .ParameterPolicies.Select(x => x.Content ?? string.Empty).Where(x => x.Length > 0).ToArray() ?? [];

    bool IRoutedChain.TryReadQueryStringValue(string name, Type valueType, out Variable? variable)
    {
        variable = TryFindOrCreateQuerystringValue(valueType, name);
        return variable != null;
    }

    void IRoutedChain.DeclareRouteParameterType(string routeParameterName, Type parameterType)
    {
        if (RoutePattern == null) return;
        if (!RoutePattern.Parameters.Any(x => x.Name.EqualsIgnoreCase(routeParameterName))) return;

        _declaredRouteParameterTypes[routeParameterName] = parameterType;
    }

    /// <summary>
    /// The CLR type declared for a route parameter by middleware that binds it outside of the endpoint
    /// method signature — see <see cref="IRoutedChain.DeclareRouteParameterType"/>. Only consulted when
    /// nothing else in the chain, and no route constraint, can type the parameter. See GH-3420.
    /// </summary>
    private Type? declaredRouteParameterType(string routeParameterName)
    {
        return _declaredRouteParameterTypes.TryGetValue(routeParameterName, out var type) ? type : null;
    }

    public bool FindRouteVariable(ParameterInfo parameter, [NotNullWhen(true)]out Variable? variable)
    {
        var existing = _routeVariables.FirstOrDefault(x =>
            x.VariableType == parameter.ParameterType && x.Usage.EqualsIgnoreCase(parameter.Name!));

        if (existing is not null)
        {
            variable = existing;
            return true;
        }

        var matchingRouteParameter = RoutePattern!.Parameters.FirstOrDefault(x => x.Name == parameter.Name);
        if (matchingRouteParameter != null)
        {
            var isOptional = matchingRouteParameter.IsOptional;
            
            if (parameter.ParameterType == typeof(string))
            {
                variable = readHttpFrame(BindingSource.RouteValue, typeof(string), parameter.Name!, isOptional).Variable;
                UseDeclaredDefault(variable, parameter);
                _routeVariables.Add(variable);
                return true;
            }
            
            if (parameter.ParameterType.IsNullable())
            {
                var inner = parameter.ParameterType.GetInnerTypeFromNullable();
                if (RouteParameterStrategy.CanParse(inner))
                {
                    variable = readHttpFrame(BindingSource.RouteValue, parameter.ParameterType, parameter.Name!, isOptional).Variable;
                    UseDeclaredDefault(variable, parameter);
                    _routeVariables.Add(variable);
                    return true;
                }
            }

            if (RouteParameterStrategy.CanParse(parameter.ParameterType))
            {
                variable = readHttpFrame(BindingSource.RouteValue, parameter.ParameterType, parameter.Name!, isOptional).Variable;
                UseDeclaredDefault(variable, parameter);
                _routeVariables.Add(variable);
                return true;
            }
        }

        variable = default;
        return false;
    }

    public bool FindRouteVariable(Type variableType, string routeOrParameterName, [NotNullWhen(true)]out Variable? variable)
    {
        var matched = _routeVariables.OfType<HttpElementVariable>()
            .FirstOrDefault(x => x.VariableType == variableType && x.Name.EqualsIgnoreCase(routeOrParameterName));
        if (matched is not null)
        {
            variable = matched;
            return true;
        }

        var matches = RoutePattern!.Parameters.Any(x => x.Name.EqualsIgnoreCase(routeOrParameterName));
        if (matches)
        {
            if (variableType == typeof(string) || RouteParameterStrategy.CanParse(variableType))
            {
                var frame = new ReadHttpFrame(BindingSource.RouteValue, variableType, routeOrParameterName)
                {
                    Key = routeOrParameterName,
                    IsoDateOnly = _parent.ParseDateOnlyAsIsoOnly
                };
                
                variable = frame.Variable;
                _routeVariables.Add(variable);
                return true;
            }
        }

        variable = default;
        return false;

    }

    private readonly List<HttpElementVariable> _headerVariables = [];

    public HttpElementVariable GetOrCreateHeaderVariable(IFromHeaderMetadata metadata, ParameterInfo parameter)
    {
        var existing =
            _headerVariables.FirstOrDefault(x => x.Name == metadata.Name && x.VariableType == parameter.ParameterType);

        if (existing != null)
        {
            existing.BoundParameter ??= parameter;
            return existing;
        }

        // GH-6276. A repeated or comma separated header bound to an array or list
        if (ReadHeaderValuesFrame.CanRead(parameter.ParameterType))
        {
            var many = new ReadHeaderValuesFrame(parameter.ParameterType, parameter.Name!, metadata.Name ?? parameter.Name!,
                _parent.RejectUnparseableHeaderValues)
            {
                IsoDateOnly = _parent.ParseDateOnlyAsIsoOnly
            };
            many.Variable.BoundParameter = parameter;
            _headerVariables.Add(many.Variable);
            return many.Variable;
        }

        var frame = new ReadHttpFrame(BindingSource.Header, parameter.ParameterType, parameter.Name!,
            rejectUnparseableValue: _parent.RejectUnparseableHeaderValues)
        {
            Key = metadata.Name ?? parameter.Name!,
            IsoDateOnly = _parent.ParseDateOnlyAsIsoOnly
        };
        
        frame.UseDeclaredDefaultOf(parameter);
        frame.Variable.BoundParameter = parameter;
        _headerVariables.Add(frame.Variable);
        
        return frame.Variable;
    }
    
    public HttpElementVariable GetOrCreateHeaderVariable(IFromHeaderMetadata metadata, PropertyInfo property)
    {
        var existing =
            _headerVariables.FirstOrDefault(x => x.Name == metadata.Name && x.VariableType == property.PropertyType);

        if (existing != null)
        {
            existing.BoundParameter ??= new PropertyAsParameterInfo(property);
            return existing;
        }

        // GH-6276. A repeated or comma separated header bound to an array or list
        if (ReadHeaderValuesFrame.CanRead(property.PropertyType))
        {
            var many = new ReadHeaderValuesFrame(property.PropertyType, property.Name, metadata.Name ?? property.Name,
                _parent.RejectUnparseableHeaderValues)
            {
                IsoDateOnly = _parent.ParseDateOnlyAsIsoOnly
            };
            many.Variable.BoundParameter = new PropertyAsParameterInfo(property);
            _headerVariables.Add(many.Variable);
            return many.Variable;
        }

        var frame = new ReadHttpFrame(BindingSource.Header, property.PropertyType, property.Name,
            rejectUnparseableValue: _parent.RejectUnparseableHeaderValues)
        {
            Key = metadata.Name ?? property.Name,
            IsoDateOnly = _parent.ParseDateOnlyAsIsoOnly
        };

        frame.Variable.BoundParameter = new PropertyAsParameterInfo(property);
        _headerVariables.Add(frame.Variable);

        return frame.Variable;
    }

    string IEndpointNameMetadata.EndpointName => HasExplicitOperationId ? OperationId : ToString();

    // GH-6291. Under the 7.0 OpenApiNamingStyle.HandlerNames an endpoint without a summary or description has none,
    // rather than repeating the generated file name. ASP.NET Core's OpenAPI generator and Swashbuckle both read a null
    // as "not set". A WithSummary() applied before this chain was added to its own metadata, as from a Configure()
    // method, is otherwise hidden behind it, so the chain answers with that one first.
    string IEndpointSummaryMetadata.Summary => EndpointSummary
                                               ?? otherMetadata<IEndpointSummaryMetadata>()?.Summary
                                               ?? (UsesGeneratedOpenApiNames ? ToString() : null!);

    string IEndpointDescriptionMetadata.Description => EndpointDescription
                                                       ?? otherMetadata<IEndpointDescriptionMetadata>()?.Description
                                                       ?? (UsesGeneratedOpenApiNames ? Description : null!);

    private T? otherMetadata<T>() where T : class
    {
        return Endpoint?.Metadata.OfType<T>().LastOrDefault(x => !ReferenceEquals(x, this));
    }

    internal bool UsesGeneratedOpenApiNames => _parent.OpenApiNaming == OpenApiNamingStyle.GeneratedFileNames;

    /// <summary>
    ///     GH-6291. Name this chain in OpenAPI as <paramref name="hint" /> says rather than by its handler method, for a
    ///     chain Wolverine builds itself around a shared method. <paramref name="operationId" /> becomes
    ///     <see cref="OperationId" /> without counting as a name somebody chose.
    /// </summary>
    internal void UseGeneratedOperationId(string operationId, OpenApiNameHint hint)
    {
        OperationId = operationId;
        _defaultOperationId = operationId;
        OpenApiNameHint = hint;
    }

    /// <summary>
    ///     GH-6291. The OpenAPI name somebody chose for this endpoint, or null when Wolverine should derive one. Read
    ///     once the endpoint is built, which is when <c>WithName()</c> and <c>[EndpointName]</c> are visible.
    /// </summary>
    internal string? ChosenOperationId()
    {
        if (_operationIdFromAttribute) return OperationId;

        // WithName(), [EndpointName] or any other endpoint name, other than this chain and the one BuildEndpoint()
        // adds for an explicit OperationId
        var named = Endpoint?.Metadata.OfType<IEndpointNameMetadata>()
            .LastOrDefault(x => !ReferenceEquals(x, this) && !ReferenceEquals(x, _explicitOperationIdName));
        if (named != null) return named.EndpointName;

        // A policy or Configure() method set OperationId
        return OperationId != _defaultOperationId ? OperationId : null;
    }

    /// <summary>
    /// Sets an explicit operation ID (endpoint name) and marks it as explicit so it is used
    /// as the endpoint name in the ASP.NET Core routing infrastructure. This is used by policies
    /// that need to disambiguate endpoints that share the same handler method name (e.g. 
    /// <see cref="ApiVersioning.ApiVersioningPolicy"/>).
    /// </summary>
    internal void SetExplicitOperationId(string operationId)
    {
        OperationId = operationId;
        HasExplicitOperationId = true;
    }

    public List<ParameterInfo> FileParameters { get; } = [];

    [MemberNotNullWhen(true, nameof(RequestType))]
    public bool HasRequestType => RequestType != null && RequestType != typeof(void);

    public bool IsFormData { get; internal set; }

    private ReadFormCollection? _readFormCollection;

    /// <summary>
    ///     The one asynchronous read of the request form. Every form binding reads its
    ///     <see cref="CodeGen.ReadFormCollection.Variable" /> rather than <c>Request.Form</c>, which parses an
    ///     unread body synchronously; the dependency also orders the read ahead of every binding, hoisted or not.
    /// </summary>
    internal ReadFormCollection ReadFormCollection => _readFormCollection ??= new ReadFormCollection();

    /// <summary>
    ///     True when the endpoint takes a <see cref="MultipartReader" /> and
    ///     streams the multipart body itself, so nothing else on the chain may read the body.
    /// </summary>
    public bool StreamsMultipartBody { get; internal set; }

    /// <summary>
    ///     GH-6274. The raw request body bound by a <see cref="RawBodyAttribute" /> parameter (or a <c>[FromBody]</c>
    ///     Stream or PipeReader), shared by the endpoint and its middleware. Null when nothing binds the raw body.
    /// </summary>
    internal Variable? RawBodyVariable { get; set; }

    /// <summary>
    ///     True when this chain actually reads a request body — a JSON body, a form, or uploaded files.
    ///     An <c>[AsParameters]</c> type whose members all bind from the query string, route, or headers
    ///     reads no body at all, so the chain must not advertise <c>Accepts</c> metadata for one: ASP.NET
    ///     Core's <c>AcceptsMatcherPolicy</c> builds content-type edges into the route matcher from that
    ///     metadata, and a request that carries no matching Content-Type is then dropped from candidate
    ///     selection entirely — a 404, not a 415. See GH-3630.
    /// </summary>
    internal bool ReadsRequestBody { get; set; } = true;

    public Type? ComplexQueryStringType { get; set; }

    /// <summary>
    /// When using [AsParameters], this tracks the original AsParameters type even when
    /// RequestType is overwritten by a [FromBody] property. This allows middleware like
    /// FluentValidation to also validate the AsParameters type itself.
    /// </summary>
    public Type? AsParametersType { get; internal set; }

    /// <summary>
    /// The codegen variable for the object bound from an <c>[AsParameters]</c> parameter, if any.
    /// Other middleware that searches for a value with <see cref="ValueSource.Anything"/> (notably the
    /// Marten <c>[ReadAggregate]</c>/<c>[WriteAggregate]</c> aggregate-id resolution) reads members off
    /// this object rather than re-using the route/query read frames that <c>AsParametersBindingFrame</c>
    /// owns and generates inline — sharing those owned frames produces a cyclic Next reference and a
    /// StackOverflow during code generation.
    /// </summary>
    public Variable? AsParametersVariable { get; internal set; }

    public ServiceProviderSource ServiceProviderSource { get; set; } = ServiceProviderSource.IsolatedAndScoped;

    internal Variable BuildJsonDeserializationVariable()
    {
        return _parent.BuildJsonDeserializationVariable(this);
    }

    public override void ApplyParameterMatching(MethodCall call)
    {
        _parent.ApplyParameterMatching(this, call);
    }

    public override IdempotencyStyle Idempotency
    {
        get => IdempotencyStyle.None;
        set
        {
            // Nothing, you can't actually override it
        }
    }

    public bool TryReplaceServiceProvider(out Variable serviceProvider)
    {
        serviceProvider = default!;
        if (ServiceProviderSource == ServiceProviderSource.IsolatedAndScoped) return false;

        serviceProvider = new Variable(typeof(IServiceProvider), $"httpContext.{nameof(HttpContext.RequestServices)}");
        return true;
    }
}

