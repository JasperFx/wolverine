using System.Diagnostics.CodeAnalysis;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.Core;
using JasperFx.Descriptors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Wolverine.Configuration;
using Wolverine.Http.CodeGen;
using Wolverine.Http.ContentNegotiation;
using Wolverine.Http.Resources;
using Wolverine.Http.Runtime;
using Wolverine.Runtime;
using Endpoint = Microsoft.AspNetCore.Http.Endpoint;

using Wolverine.Persistence;

namespace Wolverine.Http;

public partial class HttpGraph : EndpointDataSource, ICodeFileCollectionWithServices, IChangeToken, IDescribeMyself
{
    public static readonly string Context = "httpContext";

    private readonly List<IResourceWriterPolicy> _builtInWriterPolicies =
    [
        new StreamedResponseWriterPolicy(),
        new UnionResponseWriterPolicy(),
        new EmptyBody204Policy(),
        new StatusCodePolicy(),
        new ResultWriterPolicy(),
        new StringResourceWriterPolicy(),
        // GH-6281: a PageRequest parameter plus an IPagedList<T> return
        new PagedListWriterPolicy(),
        new ContentNegotiationWriterPolicy(),
        new JsonResourceWriterPolicy()
    ];

    private readonly List<HttpChain> _chains = [];
    private readonly List<RouteEndpoint> _endpoints = [];
    private readonly WolverineOptions _options;

    private readonly List<IResourceWriterPolicy> _optionsWriterPolicies = [];

    public HttpGraph(WolverineOptions options, IServiceContainer container)
    {
        _options = options;
        Container = container;
        Rules = _options.CodeGeneration;

        // Added here rather than in the _strategies initializer because it needs Rules, which is only assigned
        // above. Positioned relative to RouteParameterStrategy instead of at a fixed index so that inserting
        // anything else into the list later cannot silently change which strategy wins for a `now` parameter.
        var afterRouteArguments = _strategies.FindIndex(x => x is RouteParameterStrategy) + 1;
        _strategies.Insert(afterRouteArguments, new CurrentTimeParameterStrategy(Rules));
    }

    internal IServiceContainer Container { get; }

    /// <summary>
    ///     GH-6281. From <see cref="WolverineHttpOptions.Paging" />, set when the endpoints are discovered
    /// </summary>
    internal Paging.PagingOptions Paging { get; private set; } = new();

    // CritterWatch #396 Phase 4 item 5: HTTP chains need the WolverineOptions to read
    // Tracking.EnableMessageCausationTracking when deciding whether to emit the endpoint-causation frame.
    internal WolverineOptions Options => _options;

    // Types registered via WolverineHttpOptions.SourceServiceFromHttpContext<T>().
    // Stored on the HTTP graph so the RequestServicesVariableSource is only added to
    // HTTP chains' per-method sources, never to the shared WolverineOptions.CodeGeneration.Sources
    // that non-HTTP message-handler chains also read from.
    internal HashSet<Type> HttpContextSourcedTypes { get; } = new();

    /// <summary>
    /// When true, automatically apply antiforgery metadata to form data and file upload endpoints.
    /// Defaults to true on .NET 11 and false on .NET 10 (GH-5147). See
    /// <see cref="WolverineHttpOptions.AutoAntiforgeryOnFormEndpoints"/> and
    /// <see cref="WolverineHttpOptions.DisableAutoAntiforgeryOnFormEndpoints"/>.
    /// </summary>
    internal bool AutoAntiforgeryOnFormEndpoints { get; set; } = WolverineHttpOptions.AutoAntiforgeryOnFormEndpointsByDefault;

    /// <summary>
    /// Mirrors <see cref="WolverineHttpOptions.RequireAntiforgeryOnAll"/>: every endpoint requires antiforgery
    /// validation unless it carries <see cref="DisableAntiforgeryAttribute"/>.
    /// </summary>
    internal bool RequireAntiforgeryOnAll { get; set; }

    /// <summary>
    /// When true, generated query string binding emits a 400 + ProblemDetails short circuit
    /// for query string values that are present but unparseable. Mirrors
    /// <see cref="WolverineHttpOptions.RejectUnparseableQueryValues"/>; transferred before
    /// endpoint discovery so chain construction sees the final value. GH-3372.
    /// </summary>
    internal bool RejectUnparseableQueryValues { get; set; }

    /// <summary>
    /// Mirrors <see cref="WolverineHttpOptions.RejectUnparseableHeaderValues"/>, transferred before endpoint
    /// discovery like <see cref="RejectUnparseableQueryValues"/>
    /// </summary>
    internal bool RejectUnparseableHeaderValues { get; set; }

    /// <summary>
    /// GH-6861. Mirrors <see cref="WolverineHttpOptions.ParseDateOnlyAsIsoOnly"/>, transferred before endpoint
    /// discovery like <see cref="RejectUnparseableQueryValues"/>
    /// </summary>
    internal bool ParseDateOnlyAsIsoOnly { get; set; }

    /// <summary>
    /// Mirrors <see cref="WolverineHttpOptions.RejectNullRequestBodies"/>, transferred before endpoint
    /// discovery like <see cref="RejectUnparseableQueryValues"/>
    /// </summary>
    internal bool RejectNullRequestBodies { get; set; }

    /// <summary>
    /// GH-6619. Mirrors <see cref="WolverineHttpOptions.InvalidRequestBodyStatusCode"/>, transferred before endpoint
    /// discovery like <see cref="RejectUnparseableQueryValues"/>, for the OpenAPI description of a JSON body endpoint
    /// </summary>
    internal int InvalidRequestBodyStatusCode { get; set; } = 422;

    /// <summary>
    /// GH-6619. The options a concurrency failure from any endpoint is answered with a 409 under, or null when
    /// <see cref="WolverineHttpOptions.AnswerConcurrencyFailuresOnEveryEndpoint"/> or the whole mapping is off
    /// </summary>
    internal WolverineHttpOptions? AnswersConflictsOnEveryEndpoint { get; set; }

    /// <summary>
    ///     GH-6406. The OpenAPI generators registered in this application that cannot describe several union cases on
    ///     one status code (Swashbuckle, NSwag), or null when there are none. A union with such cases is refused while
    ///     one of them is registered. Set by <c>MapWolverineEndpoints()</c>
    /// </summary>
    internal string? UnionSharedStatusCodesRefusedBy { get; set; }

    /// <summary>
    /// GH-6275. Mirrors <see cref="WolverineHttpOptions.MissingResourceBody"/>, transferred before endpoint
    /// discovery like <see cref="RejectUnparseableQueryValues"/>, because entity loads decide their stop frames
    /// while the chain is being built
    /// </summary>
    internal MissingResourceBody MissingResourceBody { get; set; }

    /// <summary>
    /// GH-6276. Mirrors <see cref="WolverineHttpOptions.UseBindAsyncForParameters"/>, transferred before endpoint
    /// discovery like <see cref="RejectUnparseableQueryValues"/>
    /// </summary>
    internal bool UseBindAsyncForParameters { get; set; }

    /// <summary>
    /// GH-6278. Mirrors <see cref="WolverineHttpOptions.NegotiateMediaTypes"/>, transferred before endpoint
    /// discovery like <see cref="RejectUnparseableQueryValues"/>
    /// </summary>
    internal bool NegotiateMediaTypes { get; set; }

    /// <summary>
    /// GH-4939. Mirrors <see cref="WolverineHttpOptions.ApplyCorrelationIdHeaderToAllEndpoints"/>; transferred
    /// before endpoint discovery, like <see cref="RejectUnparseableQueryValues"/>.
    /// </summary>
    internal bool ApplyCorrelationIdHeaderToAllEndpoints { get; set; }

    /// <summary>
    /// GH-5520. Mirrors <see cref="WolverineHttpOptions.UserNameClaimType"/>; transferred before endpoint discovery,
    /// like <see cref="ApplyCorrelationIdHeaderToAllEndpoints"/>.
    /// </summary>
    internal string? UserNameClaimType { get; set; }

    /// <summary>
    /// GH-6291. Mirrors <see cref="WolverineHttpOptions.OpenApiNaming"/>; transferred before endpoint discovery,
    /// like <see cref="ApplyCorrelationIdHeaderToAllEndpoints"/>.
    /// </summary>
    internal OpenApiNamingStyle OpenApiNaming { get; set; } = OpenApiNamingStyle.HandlerNames;

    private int _warnedAboutLenientQueryBinding;

    /// <summary>
    /// GH-4529. Called from <see cref="HttpChain"/> the first time an endpoint binds a <b>parsed</b>
    /// (non-string) query string parameter while <see cref="RejectUnparseableQueryValues"/> is off -- that is,
    /// the first time this application actually acquires the surprising behaviour rather than merely being
    /// configured for it.
    ///
    /// <para>
    /// Under the default, a query string value that is present but unparseable binds the parameter's default
    /// and the request proceeds: <c>?page=abc</c> on an <c>int page</c> runs with <c>page = 0</c>. Nothing is
    /// logged, the server sees a valid request, and every "the API returned the wrong page" investigation
    /// starts from a clean access log. MVC and minimal APIs both reject it.
    /// </para>
    ///
    /// <para>
    /// Warned exactly once per graph, not once per endpoint, and only when a parsed parameter exists --
    /// an application with only string query parameters has nothing to act on. Raised from the binding site
    /// rather than after discovery because chain compilation is lazy under
    /// <see cref="RouteWarmup.Lazy"/>, so a scan at startup would not yet know.
    /// </para>
    /// </summary>
    internal void WarnOnceAboutLenientQueryBinding()
    {
        if (RejectUnparseableQueryValues) return;
        if (Interlocked.Exchange(ref _warnedAboutLenientQueryBinding, 1) == 1) return;

        // Chain compilation also runs in contexts with a bare container -- the query string
        // troubleshooting helpers, codegen -- where no logging has been registered at all. A diagnostic
        // must never be the thing that takes those down.
        ILogger logger;
        try
        {
            logger = Container.GetInstance<ILogger<HttpGraph>>();
        }
        catch (Exception)
        {
            return;
        }

        logger.LogWarning(
            "WolverineHttpOptions.RejectUnparseableQueryValues is false, so a query string value that is present but cannot be parsed binds the parameter's default value and the request proceeds -- '?page=abc' on an int parameter runs with page = 0, and nothing is logged. Set WolverineHttpOptions.RejectUnparseableQueryValues = true to answer 400 with ProblemDetails instead, which is what MVC and minimal APIs do. It defaults to true from Wolverine 7.0; this application set it to false explicitly or called WolverineOptions.RestoreV6Defaults().");
    }

    internal IEnumerable<IResourceWriterPolicy> WriterPolicies => _optionsWriterPolicies.Concat(_builtInWriterPolicies);

    public override IReadOnlyList<Endpoint> Endpoints => _endpoints;

    public IReadOnlyList<HttpChain> Chains => _chains;

    IDisposable IChangeToken.RegisterChangeCallback(Action<object?> callback, object? state)
    {
        return new StubDisposable();
    }

    bool IChangeToken.ActiveChangeCallbacks => false;

    bool IChangeToken.HasChanged => false;

    public IReadOnlyList<ICodeFile> BuildFiles()
    {
        // GH-4841. The rooting block below is only emitted under `codegen write`, and one of its inputs --
        // the IEndpointMetadataProvider types -- is RECORDED by HttpChain.BuildEndpoint rather than
        // recomputed here. That is deliberate (see HttpChain.EndpointMetadataProviderTypes), and it rests
        // on DiscoverEndpoints having built every endpoint before this runs. Nothing else enforces that
        // order, and the failure if it were ever broken is a rooting block that is silently short, which
        // a native image reports as a startup crash and nothing reports sooner. So: refuse, by name.
        if (DynamicCodeBuilder.WithinCodegenCommand)
        {
            assertEveryEndpointWasBuiltBeforeCodegen();
        }

        // Pre-generated endpoint registry for TypeLoadMode.Static cold-start (GH-2925, the Wolverine.Http
        // counterpart to the GH-2906 handler manifest): capture the discovered endpoint types so startup
        // can skip the HttpChainSource.FindActions ExportedTypes scan. The types come from the already-built
        // chains (chain.EndpointType), so no scan is needed to produce the manifest.
        // GH-4778. The response-aware return types, for the rooting block: HttpChain's own
        // tryApplyResponseAware closes Applier<T> over each of them at startup -- which is the reported
        // crash, since an [WriteAggregate] endpoint returning Marten's UpdatedAggregate lands here.
        var responseAwareTypes = _chains
            .SelectMany(x => x.ReturnVariablesOfType(typeof(IResponseAware)))
            .Select(x => x.VariableType);

        // GH-4778. The GENERATED endpoint types, which are what AssertPreBuiltTypesExist looks up by name
        // and what Static mode actually executes. They were unrooted too: the first native image built for
        // this threw MissingPreBuiltTypesException naming POST_aot_response_aware, before it ever reached
        // the Applier<T> close. The handler registry has always rooted its generated handler types; this
        // is the counterpart it never had.
        var generatedEndpointTypeNames = _chains.Select(x => ((ICodeFile)x).FileName);

        // GH-4765. The counterpart collection to the handler graph's: closed types named by the frames
        // themselves, which is the only way a frame belonging to a persistence package can be rooted at
        // all. EF Core's CreateTenantedDbContext<T> on an endpoint that takes a multi-tenanted DbContext is
        // the live case.
        //
        // NOT the Wolverine.Http.Marten compiled-query postprocessors, despite the obvious resemblance --
        // CompiledQueryWriterPolicy closes those from HttpChain.DetermineFrames, which only
        // ICodeFile.AssembleTypes calls, and BuildFiles materializes this whole list (and with it the
        // registry's captured roots) BEFORE any AssembleTypes runs. They are also unreachable in a native
        // image for the same reason: StaticTypeLoader attaches the pre-generated type and never assembles.
        // A frame has to be placed by a POLICY, at startup, to need rooting and to be collectable here.
        var contributedRootTypes = _chains
            .SelectMany(x => x.Middleware.Concat(x.Postprocessors).Concat(x.PostCommitPostprocessors))
            .OfType<IAotRootSource>()
            .SelectMany(x => x.AotRoots());

        // GH-4825. The two shapes a Marten-backed HTTP app reaches that nothing had rooted:
        //
        //   - The ISideEffect return types, whose public Execute/ExecuteAsync SideEffectPolicy looks up
        //     reflectively while the chains are built. An endpoint returning MartenOps.StartStream threw
        //     InvalidSideEffectException naming IStartStream before the host started.
        //   - The IEndpointMetadataProvider types HttpChain closed its OWN Applier<T> over. That is a
        //     different Applier<T> from the Wolverine.Configuration one GH-4778 roots, and
        //     Results<Ok<T>, ProblemHttpResult> -- a plain minimal-API return type -- lands on it.
        //     Recorded by BuildEndpoint as the closes happen, which is what the guard at the top of this
        //     method protects.
        var sideEffectTypes = _chains.SelectMany(SideEffectAotRoots.Of);
        var metadataProviderTypes = _chains.SelectMany(x => x.EndpointMetadataProviderTypes);

        var files = new List<ICodeFile>(_chains)
        {
            new HttpEndpointRegistryCodeFile(_chains.Select(x => x.EndpointType), responseAwareTypes,
                generatedEndpointTypeNames, contributedRootTypes, sideEffectTypes, metadataProviderTypes)
        };

        return files;
    }

    /// <summary>
    ///     GH-4841. <c>codegen write</c> must not emit the HTTP rooting block for a chain whose endpoint was
    ///     never built, because the <see cref="IEndpointMetadataProvider" /> roots in that block are
    ///     recorded by <see cref="HttpChain.BuildEndpoint" /> and would be missing without a trace.
    /// </summary>
    /// <remarks>
    ///     Only under <see cref="DynamicCodeBuilder.WithinCodegenCommand" />: <see cref="BuildFiles" /> is
    ///     also enumerated by <c>AssertPreBuiltTypesExist</c> during <see cref="TypeLoadMode.Static" />
    ///     attach, which emits nothing. (That attach ran before the endpoints were built until GH-6419 moved it
    ///     to Wolverine's startup.)
    /// </remarks>
    private void assertEveryEndpointWasBuiltBeforeCodegen()
    {
        var unbuilt = _chains.Where(x => x.Endpoint == null).ToArray();
        if (unbuilt.Length == 0) return;

        throw new InvalidWolverineHttpConfigurationException(
            $"Code generation reached {nameof(HttpGraph)}.{nameof(BuildFiles)} before {nameof(DiscoverEndpoints)} had built the endpoint for {unbuilt.Length} of {_chains.Count} HTTP chain(s): {string.Join(", ", unbuilt.Select(x => x.ToString()))}. " +
            "The IEndpointMetadataProvider roots in the generated HttpAotRoots block are recorded while each endpoint is built, so generating now would emit a rooting block that is silently missing them and a Native AOT image that fails at startup. " +
            "Call MapWolverineEndpoints() on the application before handing it to RunJasperFxCommands().");
    }

    public string ChildNamespace => "WolverineHandlers";
    
    [IgnoreDescription]
    public GenerationRules Rules { get; }

    public OptionsDescription ToDescription()
    {
        var description = new OptionsDescription(this);

        var list = description.AddChildSet("Endpoints");
        list.SummaryColumns = ["Route", "Endpoint", "HttpMethods"];

        foreach (var chain in _chains)
        {
            var chainDescription = OptionsDescription.For(chain);
            chainDescription.Title = (chain.RoutePattern?.RawText)!;
            list.Rows.Add(chainDescription);
        }

        return description;
    }

    /// <summary>
    ///     The application-wide default duplicate status code, read by each HttpChain while it is being
    ///     constructed. It has to be available that early: registerDeduplicationMetadata() runs inside the
    ///     chain constructor, well before IHttpPolicy instances get a look, so a policy-applied default
    ///     would set the runtime status while OpenAPI still advertised 409.
    /// </summary>
    internal int DefaultDuplicateStatusCode { get; private set; } =
        DeduplicationRequirement.DefaultDuplicateStatusCode;

    /// <summary>
    ///     GH-5160. The application-wide default for <c>[DeduplicatedWithResponse(ClaimInTransaction)]</c>, read by each
    ///     chain when it is woven. See <see cref="WolverineHttpOptions.DefaultClaimInTransaction" />.
    /// </summary>
    internal bool DefaultClaimInTransaction { get; private set; }

    internal bool ThrowWhenClaimInTransactionFallsBack { get; private set; }

    /// <summary>GH-6575. The error policies declared in <c>MapWolverineEndpoints()</c></summary>
    internal Wolverine.ErrorHandling.FailureRuleCollection? HttpFailures { get; private set; }

    /// <summary>GH-6575. See <see cref="WolverineHttpOptions.RetryBudget" /></summary>
    internal TimeSpan RetryBudget { get; private set; } = WolverineHttpOptions.DefaultRetryBudget;

    /// <summary>GH-6575. See <see cref="WolverineHttpOptions.ApplyGlobalErrorPolicies" /></summary>
    internal bool ApplyGlobalErrorPolicies { get; private set; } = true;

    /// <summary>
    ///     GH-6575. At startup, once the message handlers are known, check every endpoint's error policy continuations
    /// </summary>
    internal void AssertErrorPolicyContinuations(IWolverineRuntime runtime)
    {
        if (DynamicCodeBuilder.WithinCodegenCommand) return;

        foreach (var chain in _chains) chain.AssertErrorPolicyContinuations(runtime);
    }

    public void DiscoverEndpoints(WolverineHttpOptions wolverineHttpOptions)
    {
        // GH-6575. Before the chains are built, so the endpoints' own rules can be read against them
        HttpFailures = wolverineHttpOptions.Failures;
        RetryBudget = wolverineHttpOptions.RetryBudget;
        ApplyGlobalErrorPolicies = wolverineHttpOptions.ApplyGlobalErrorPolicies;
        HttpErrorPolicies.AssertNoDeferral(wolverineHttpOptions.Failures, "MapWolverineEndpoints()");
        if (ApplyGlobalErrorPolicies)
        {
            HttpErrorPolicies.AssertNoDeferral(_options.HandlerGraph.Failures, "opts.Policies");
        }

        Paging = wolverineHttpOptions.Paging;

        // GH-6619. Settled by ResolveVersionDefaults(), which MapWolverineEndpoints() has run by now
        AnswersConflictsOnEveryEndpoint =
            wolverineHttpOptions.ConcurrencyFailuresMapped && wolverineHttpOptions.AnswerConcurrencyFailuresOnEveryEndpoint
                ? wolverineHttpOptions
                : null;

        DefaultDuplicateStatusCode = wolverineHttpOptions.DefaultDuplicateStatusCode;
        DefaultClaimInTransaction = wolverineHttpOptions.DefaultClaimInTransaction;
        ThrowWhenClaimInTransactionFallsBack = wolverineHttpOptions.ThrowWhenClaimInTransactionFallsBack;

        var source = new HttpChainSource(_options.Assemblies, wolverineHttpOptions.EndpointDiscovery);
        var logger = Container.GetInstance<ILogger<HttpGraph>>();

        // Cold-start fast path (GH-2925): in TypeLoadMode.Static, consume the pre-generated
        // HttpEndpointRegistry instead of scanning assemblies. Never applies during `codegen write`
        // itself — that must run a fresh scan to regenerate the registry accurately.
        MethodCall[] calls;
        if (!DynamicCodeBuilder.WithinCodegenCommand && Rules.TypeLoadMode == TypeLoadMode.Static &&
            HttpEndpointRegistry.TryLoad(_options.ApplicationAssembly, out var endpointTypes))
        {
            logger.LogInformation(
                "Using pre-generated Wolverine HTTP endpoint registry ({Count} endpoint types); skipping assembly scan",
                endpointTypes.Count);
            calls = source.FindActions(endpointTypes);
        }
        else
        {
            calls = source.FindActions();
        }

        logger.LogInformation("Found {Count} Wolverine HTTP endpoints in assemblies {Assemblies}", calls.Length,
            _options.Assemblies.Select(x => x.GetName().Name!).Join(", "));
        if (calls.Length == 0)
        {
            logger.LogWarning(
                "Found no Wolverine HTTP endpoints. If this is not expected, check the assemblies being scanned. See https://wolverine.netlify.app/guide/http/integration.html#discovery for more information");
        }

        _chains.AddRange(calls.Select(x => new HttpChain(x, this){ServiceProviderSource = wolverineHttpOptions.ServiceProviderSource}));

        // Two different routes can sanitize to the same generated C# type name (e.g. "/a$b" and "/a-b"
        // both -> "a_b"). Append a deterministic suffix to any that actually collide so codegen stays
        // valid. See GH-3282.
        ResolveDuplicateTypeNames(_chains);

        // Expand multi-version handlers before any policy runs, so middleware, route prefix,
        // and other policies are applied uniformly to every per-version clone. Without this,
        // clones would miss whatever the policies subsequently mutate.
        if (wolverineHttpOptions.ApiVersioning is not null)
        {
            ApiVersioning.MultiVersionExpansion.ExpandInPlace(_chains);
        }

        wolverineHttpOptions.Middleware.Apply(_chains, Rules, Container);
        _optionsWriterPolicies.AddRange(wolverineHttpOptions.ResourceWriterPolicies);

        // After the API versioning expansion above so the per-version clones are covered too, and before
        // BuildEndpoint() below, which bakes the resolved status code into the endpoint's OpenAPI metadata.
        foreach (var chain in _chains)
        {
            chain.ResolveMissingResponseBody(wolverineHttpOptions);
            chain.ResolveMissingResponseBodyProblem();

            // GH-6273
            chain.ResolveConditionalRequests(wolverineHttpOptions);
        }

        // Apply route prefix policy before other policies so that
        // downstream policies see the final route patterns
        var routePrefixPolicy = new RoutePrefixPolicy(wolverineHttpOptions);
        routePrefixPolicy.Apply(_chains, Rules, Container);

        // GH-6886: in registration order, except that an IRunsAfterOtherPolicies policy goes last
        var policies = _options.Policies.OfType<IChainPolicy>().OrderBy(x => x is IRunsAfterOtherPolicies ? 1 : 0);
        foreach (var policy in policies) policy.Apply(_chains, Rules, Container);

        foreach (var policy in wolverineHttpOptions.Policies)
        {
            // GH-6547. With the header applied to every endpoint, the message-context frame already writes the
            // RequestIdMiddleware.Apply() call (MessageBusSource), so the policy would only emit it a second time
            if (policy is RequestIdPolicy && ApplyCorrelationIdHeaderToAllEndpoints) continue;

            policy.Apply(_chains, Rules, Container);
        }

        // GH-6886. Once every policy has had its say
        foreach (var chain in _chains) chain.ApplyFinalizers();

        // GH-6575. Once every policy has had its say, and before the OpenAPI metadata is built
        foreach (var chain in _chains) chain.ResolveErrorPolicies(logger);

        // GH-6551
        foreach (var chain in _chains) chain.ResolveCommitFailures();

        // GH-6284. The generated status endpoints, once the starting routes are final
        addOperationStatusEndpoints(wolverineHttpOptions, routePrefixPolicy);

        // GH-4156 / GH-6419. The pre-built types are NOT asserted here: MapWolverineEndpoints() runs in Program.cs,
        // before RunJasperFxCommands() hands over to the command, and most commands (help, describe-routing,
        // openapi, ...) never need the generated code. MapWolverineEndpoints() hands
        // AssertPreBuiltTypesAndBuildHandlers() to Wolverine's startup instead, and BuildEndpoint below leaves the
        // TypeLoadMode.Static handler build to it.

        // GH-4742. A requirement a policy set is validated here, at startup, and its refusal codes described.
        foreach (var chain in _chains) chain.FinalizeDeduplicatedWithResponse();

        // GH-6283. After the policies and the deduplication requirements, before the OpenAPI metadata is built
        foreach (var chain in _chains)
        {
            chain.ResolveValidateOnly(wolverineHttpOptions);
            if (chain.ValidateOnlyRequests?.Refusal is { } refusal)
            {
                logger.LogInformation(
                    "HTTP endpoint {Route} refuses validate-only requests (?validateOnly=true) because {Reason}",
                    chain.RoutePattern?.RawText, refusal);
            }
        }

        warnAboutDeduplicatedResponsesWithoutStorage(logger);

        _endpoints.AddRange(_chains.Select(x => x.BuildEndpoint(wolverineHttpOptions.WarmUpRoutes)));

        // GH-6291. After BuildEndpoint: WithName() and [EndpointName] are only visible on the built endpoint
        if (OpenApiNaming == OpenApiNamingStyle.HandlerNames)
        {
            OpenApiOperationIds.Assign(_chains);
        }

        // After BuildEndpoint: the authorization metadata this reads only exists on the built endpoint.
        warnAboutAnonymousUserScopedDeduplication(logger);
    }

    /// <summary>
    /// GH-4742. <see cref="DeduplicationScope.None" /> is refused outright, because a stored response that is
    /// scoped by nothing can be replayed to any caller who presents the same key and request bytes. An
    /// UNAUTHENTICATED caller resolves the user component of the key to <c>string.Empty</c>, so
    /// <see cref="DeduplicationScope.User" /> on an anonymous endpoint produces exactly the key
    /// <c>None</c> would -- the same hole, reached by a route the refusal does not cover.
    /// <para>A warning rather than a refusal: an endpoint fronted by a gateway that has already
    /// authenticated the caller, or authorized by a convention applied outside this graph, is legitimate and
    /// must still start.</para>
    /// </summary>
    private void warnAboutAnonymousUserScopedDeduplication(ILogger logger)
    {
        var hasFallbackPolicy = hasFallbackAuthorizationPolicy();

        foreach (var chain in _chains)
        {
            if (chain.DeduplicatedWithResponse is not { } requirement) continue;
            if (!requirement.Scope.HasFlag(DeduplicationScope.User)) continue;

            var metadata = chain.Endpoint?.Metadata;
            if (metadata == null) continue;

            // [AllowAnonymous] wins over [Authorize] in ASP.NET Core, so an endpoint carrying both is
            // anonymous and belongs in this warning. It wins over a fallback policy too.
            var allowsAnonymous = metadata.OfType<IAllowAnonymous>().Any();
            var authorized = (metadata.OfType<IAuthorizeData>().Any() || hasFallbackPolicy) && !allowsAnonymous;
            if (authorized) continue;

            var route = chain.RoutePattern?.RawText ?? chain.Description;

            // Two reasons reach this point and they want different advice, so they get their own messages:
            // an endpoint nothing authorizes wants authorization added, while one that opted out of a
            // fallback policy with [AllowAnonymous] is already configured the way its author intended and
            // wants the attribute or the scope reconsidered instead. Saying "there is no fallback
            // authorization policy" in both cases was false in the second one, where there is one.
            if (allowsAnonymous)
            {
                logger.LogWarning(
                    "[DeduplicatedWithResponse] on {Route} scopes by DeduplicationScope.User, but the endpoint is marked [AllowAnonymous], so no authorization applies to it -- a fallback policy included. An unauthenticated caller scopes by nothing, so the stored response could be replayed to any caller presenting the same idempotency key and request bytes. Remove [AllowAnonymous], change the scope, or ignore this if the caller is already authenticated upstream. See GH-4742",
                    route);
            }
            else
            {
                logger.LogWarning(
                    "[DeduplicatedWithResponse] on {Route} scopes by DeduplicationScope.User, but the endpoint carries no authorization metadata and no fallback authorization policy is configured. An unauthenticated caller scopes by nothing, so the stored response could be replayed to any caller presenting the same idempotency key and request bytes. Require authorization on the endpoint, configure AuthorizationOptions.FallbackPolicy, or ignore this if the caller is already authenticated upstream. See GH-4742",
                    route);
            }
        }
    }

    // ASP.NET Core authorizes every endpoint with no authorization metadata of its own by
    // AuthorizationOptions.FallbackPolicy, so an application that authorizes that way declares nothing per endpoint.
    private bool hasFallbackAuthorizationPolicy()
    {
        try
        {
            return Container.GetInstance<IOptions<AuthorizationOptions>>().Value.FallbackPolicy != null;
        }
        catch (Exception)
        {
            // A diagnostic must never be what takes startup down.
            return false;
        }
    }

    /// <summary>
    /// GH-4742. Warn rather than fail, as [Deduplicated] does: the endpoint may live in an assembly shared with
    /// a host that never serves it. The endpoint itself throws at its first claim.
    /// </summary>
    private void warnAboutDeduplicatedResponsesWithoutStorage(ILogger logger)
    {
        // By the store each chain claims in: the main one, or its ancillary store.
        var byStore = _chains.Where(x => x.DeduplicatedWithResponse != null)
            .GroupBy(x => x.AncillaryStoreType)
            .ToArray();

        if (byStore.Length == 0) return;

        IWolverineRuntime runtime;
        try
        {
            runtime = Container.GetInstance<IWolverineRuntime>();
        }
        catch (Exception)
        {
            // A diagnostic must never be what takes startup down.
            return;
        }

        foreach (var chains in byStore)
        {
            string? reason;
            try
            {
                reason = DeduplicatedResponses.WhyUnsupported(runtime, chains.Key);
            }
            catch (Exception)
            {
                continue;
            }

            if (reason == null) continue;

            logger.LogWarning(
                "[DeduplicatedWithResponse] is used by {Routes}, but {Reason}, so those endpoints will fail at their first request. See GH-4742",
                chains.Select(x => x.RoutePattern?.RawText ?? x.Description).Join(", "), reason);
        }
    }

    internal static void ResolveDuplicateTypeNames(IReadOnlyList<HttpChain> chains)
    {
        foreach (var group in chains.GroupBy(x => x.Description).Where(g => g.Count() > 1))
        {
            foreach (var chain in group)
            {
                chain.DisambiguateTypeName(deterministicSuffix(chain));
            }
        }
    }

    // A stable (process-independent) FNV-1a hash of what actually distinguishes two colliding chains,
    // so the generated type names stay deterministic across builds — important for TypeLoadMode.Static
    // where the codegen-time names must match what was written to disk.
    private static string deterministicSuffix(HttpChain chain)
    {
        var key = $"{chain.Method.HandlerType.FullName}.{chain.Method.Method.Name}|{chain.HttpMethods.Join(",")}|{chain.RoutePattern?.RawText}";

        uint hash = 2166136261u;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(key))
        {
            hash ^= b;
            hash *= 16777619u;
        }

        return hash.ToString("x8");
    }

    public override IChangeToken GetChangeToken()
    {
        return this;
    }

    public HttpChain? ChainFor(string httpMethod, [StringSyntax("Route")] string urlPattern)
    {
        return _chains.FirstOrDefault(x => x.HttpMethods.Contains(httpMethod) && x.RoutePattern!.RawText == urlPattern);
    }

    public HttpChain Add(MethodCall method, HttpMethod httpMethod, string url)
    {
        // GH-3646: the route goes through the constructor rather than being mapped onto the finished chain,
        // so the parameter strategies run before applyMetadata() reads what they assign.
        var chain = new HttpChain(method, this, httpMethod.ToString(), url);
        _chains.Add(chain);
        return chain;
    }

    internal INewtonsoftHttpCodeGen? NewtonsoftCodeGen { get; private set; }

    /// <summary>
    ///     Wire the Newtonsoft.Json HTTP codegen path. Called by the WolverineFx.Http.Newtonsoft
    ///     extension package's <c>UseNewtonsoftJsonForSerialization()</c> extension method;
    ///     core <see cref="JsonResourceWriterPolicy"/> / <see cref="JsonBodyParameterStrategy"/>
    ///     dispatch through the supplied hook when <see cref="JsonUsage.NewtonsoftJson"/>
    ///     is selected.
    /// </summary>
    internal void UseNewtonsoftJson(INewtonsoftHttpCodeGen codeGen)
    {
        NewtonsoftCodeGen = codeGen ?? throw new ArgumentNullException(nameof(codeGen));

        var writerPolicy = _builtInWriterPolicies.OfType<JsonResourceWriterPolicy>().Single();
        writerPolicy.Usage = JsonUsage.NewtonsoftJson;
        _builtInWriterPolicies.OfType<UnionResponseWriterPolicy>().Single().UsesNewtonsoft = true;
        writerPolicy.NewtonsoftCodeGen = codeGen;

        var bodyStrategy = _strategies.OfType<JsonBodyParameterStrategy>().Single();
        bodyStrategy.Usage = JsonUsage.NewtonsoftJson;
        bodyStrategy.NewtonsoftCodeGen = codeGen;
    }
}