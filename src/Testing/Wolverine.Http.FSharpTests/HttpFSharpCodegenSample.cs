using System.Runtime.CompilerServices;
using System.Text.Json;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.CodeGeneration.Services;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Marten;
using Wolverine.Http.CodeGen;
using Wolverine.Http.FSharpContracts;
using Wolverine.Http.Runtime;
using Wolverine.Http.Runtime.MultiTenancy;
using Wolverine.Middleware;
using Wolverine.Runtime;

namespace Wolverine.Http.FSharpTests;

/// <summary>
///     Renders the Phase C Wolverine.Http endpoints (issue GH-2969) as F#. Builds each endpoint's
///     real <see cref="HttpChain" /> via <see cref="HttpChain.ChainFor{T}" /> (no web host needed),
///     assembles them into one <see cref="GeneratedAssembly" />, and emits the generated
///     <c>HttpHandler</c> adapters as F# via <see cref="GeneratedAssembly.GenerateFSharpCode" /> —
///     mirroring the C# preview path but swapping <c>GenerateCode</c> for <c>GenerateFSharpCode</c>.
/// </summary>
public static class HttpFSharpCodegenSample
{
    public static string GenerateCode()
    {
        return generate(CodegenLanguage.fsharp);
    }

    /// <summary>
    ///     GH-5644. The same endpoints and registry rendered as C#, so a test can show the registry really was
    ///     assembled as <c>codegen write</c> assembles it: the C# output carries the rooting block that the F#
    ///     output leaves out.
    /// </summary>
    public static string GenerateCSharpCode()
    {
        return generate(CodegenLanguage.csharp);
    }

    private static string generate(CodegenLanguage language)
    {
        // No-host container setup mirroring Wolverine.Http.Tests.initializing_endpoints_from_method_call.
        var registry = new ServiceCollection();
        registry.AddSingleton<JsonSerializerOptions>();
        // IWolverineRuntime is needed as a constructor parameter for chains that use IMessageBus.
        // Register a placeholder so the ServiceCollectionServerVariableSource can resolve the type;
        // the F# fixture only compiles the generated code, it never executes it.
        registry.AddSingleton<IWolverineRuntime>(_ => null!);
        // GH-4742: [DeduplicatedWithResponse] resolves DeduplicatedResponses as an injected dependency of
        // the generated handler, so the container has to know the type. Same placeholder reasoning.
        registry.AddSingleton<DeduplicatedResponses>(_ => null!);
        // GH-6414: [Deduplicated] resolves the IMessageDeduplicator the same way.
        registry.AddSingleton<Wolverine.Persistence.IMessageDeduplicator>(_ => null!);

        var container = new ServiceContainer(registry, registry.BuildServiceProvider());
        // GH-4741: exercise the F# emit of the user relay.
        var wolverineOptions = new WolverineOptions
        {
            ApplicationAssembly = typeof(ThingEndpoints).Assembly,
            EnableRelayOfUserName = true
        };

        // GH-6753: what MapWolverineEndpoints() registers, so middleware returning ProblemDetails or IResult is woven
        // into these chains by its conventions rather than by hand
        wolverineOptions.CodeGeneration.AddContinuationStrategy<ProblemDetailsContinuationPolicy>();
        wolverineOptions.CodeGeneration.AddContinuationStrategy<ResultContinuationPolicy>();

        var httpGraph = new HttpGraph(wolverineOptions, container);

        // GET (static string response) + POST (JSON body bind + JSON response). The JSON path calls
        // the inherited instance HttpHandler methods ReadJsonAsync/WriteJsonAsync, now qualified with
        // the generated member's `this` self identifier (JasperFx 2.2.4 / jasperfx#393).
        var helloChain    = HttpChain.ChainFor<ThingEndpoints>(x => x.Hello(), httpGraph);
        var createChain   = HttpChain.ChainFor<ThingEndpoints>(x => x.Create(null!), httpGraph);
        var getByIdChain  = HttpChain.ChainFor<ThingEndpoints>(x => x.GetById(null!), httpGraph);
        var searchChain   = HttpChain.ChainFor<ThingEndpoints>(x => x.Search(null!), httpGraph);
        var getItemsChain = HttpChain.ChainFor<ThingEndpoints>(x => x.GetItems(null!, 0), httpGraph);
        var pagedChain    = HttpChain.ChainFor<ThingEndpoints>(x => x.Paged(0), httpGraph);
        var resultChain   = HttpChain.ChainFor<ThingEndpoints>(x => x.GetResult(null!), httpGraph);

        // WriteEmptyBodyStatusCode.GenerateFSharpCode — void-returning endpoint yields 204.
        var deleteChain  = HttpChain.ChainFor<ThingEndpoints>(x => x.Delete(null!), httpGraph);

        // UseMessageBusFrame + CreateMessageContextWithMaybeTenantFrame.GenerateFSharpCode —
        // the IMessageBus parameter causes a MessageContext to be constructed in the handler.
        var publishChain = HttpChain.ChainFor<ThingEndpoints>(x => x.Publish(null!, null!), httpGraph);

        // QueryStringBindingFrame.GenerateFSharpCode — [FromQuery] complex type is bound from
        // individual query-string variables and passed to the record constructor.
        var filterChain  = HttpChain.ChainFor<ThingEndpoints>(x => x.Filter(null!), httpGraph);

        // ReadMultipartBody.GenerateFSharpCode — a MultipartReader parameter streams the request
        // body instead of buffering the form. GH-4680.
        var uploadChain  = HttpChain.ChainFor<ThingEndpoints>(x => ThingEndpoints.Upload(null!), httpGraph);

        // GH-4742: all six DeduplicatedResponseFrames -- EnableRequestBufferingFrame,
        // ScopeDeduplicationIdFrame, DeduplicationFingerprintFrame, ClaimDeduplicatedResponseFrame,
        // ReleaseUnansweredDeduplicatedResponseFrame and RecordDeduplicatedResponseFrame.
        var dedupChain   = HttpChain.ChainFor<ThingEndpoints>(x => x.Deduplicated(null!), httpGraph);

        // The same frames with StoreBody off, which adds the storeBody argument to the record of the response
        var dedupWithoutBodyChain =
            HttpChain.ChainFor<ThingEndpoints>(x => x.DeduplicatedWithoutBody(null!), httpGraph);

        // GH-6414: [Deduplicated] without a transaction for the claim to ride -- the missing-key 400, the claim,
        // the 409 refusal and the try/with that releases the claim -- and with a bare 200 for a duplicate
        var onceChain        = HttpChain.ChainFor<ThingEndpoints>(x => x.Once(null!), httpGraph);
        var onceQuietlyChain = HttpChain.ChainFor<ThingEndpoints>(x => x.OnceQuietly(null!), httpGraph);

        // GH-4978: a single-value wrapper (record struct ThingId(Guid Value)) bound from a route value and
        // one around a string (ThingCode) bound from the query string
        var thingIdChain   = HttpChain.ChainFor<ThingEndpoints>(x => x.GetByThingId(default), httpGraph);
        var thingCodeChain = HttpChain.ChainFor<ThingEndpoints>(x => x.GetByThingCode(default), httpGraph);

        // MaybeEndWithResultFrame.GenerateFSharpCode — a static auth-check call whose IResult
        // return is wrapped in MaybeEndWithResultFrame to short-circuit when the check fails.
        var authedChain  = HttpChain.ChainFor<AuthedEndpoints>(x => x.Get(), httpGraph);
        var checkCall    = new MethodCall(typeof(AuthHelpers), nameof(AuthHelpers.CheckAuth));
        var maybeEnd     = new MaybeEndWithResultFrame(checkCall.ReturnVariable!);
        authedChain.Middleware.Add(checkCall);
        authedChain.Middleware.Add(maybeEnd);

        // ParsedArrayQueryStringValue + ParsedCollectionQueryStringValue.GenerateFSharpCode -- arrays and
        // collections bound from repeated query string values, as endpoint arguments and as the settable
        // properties of a [FromQuery] type, with lenient binding
        var queryCollectionChains = new[]
        {
            HttpChain.ChainFor<QueryCollectionEndpoints>(x => x.Tags(null!), httpGraph),
            HttpChain.ChainFor<QueryCollectionEndpoints>(x => x.Ids(null!), httpGraph),
            HttpChain.ChainFor<QueryCollectionEndpoints>(x => x.Colors(null!), httpGraph),
            HttpChain.ChainFor<QueryCollectionEndpoints>(x => x.ThingIds(null!), httpGraph),
            HttpChain.ChainFor<QueryCollectionEndpoints>(x => x.Labels(null!, default), httpGraph),
            HttpChain.ChainFor<QueryCollectionEndpoints>(x => x.Lists(null!, null!, null!), httpGraph),
            HttpChain.ChainFor<QueryCollectionEndpoints>(x => x.Bound(null!), httpGraph)
        };

        // The same frames with strict binding (RejectUnparseableQueryValues, the 7.0 default), which answers 400
        // for a present but unparseable value. The flag is read when a chain is built, so these come from a graph
        // of their own
        var strictGraph = new HttpGraph(new WolverineOptions
        {
            ApplicationAssembly = typeof(ThingEndpoints).Assembly,
            EnableRelayOfUserName = true
        }, container)
        {
            RejectUnparseableQueryValues = true,
            RejectUnparseableHeaderValues = true
        };

        var strictQueryCollectionChains = new[]
        {
            HttpChain.ChainFor<StrictQueryCollectionEndpoints>(x => x.Ids(null!), strictGraph),
            HttpChain.ChainFor<StrictQueryCollectionEndpoints>(x => x.Mixed(null!, null!, null!), strictGraph)
        };

        // GH-6843: scalar query string, header and route values under strict binding -- nullable, enum and optional
        // values, and the same as properties of [AsParameters] and [FromQuery] types, which bind nested
        var strictScalarChains = new[]
        {
            HttpChain.ChainFor<StrictScalarEndpoints>(x => x.Scalars(default, 0, null, default, 0, null), strictGraph),
            HttpChain.ChainFor<StrictScalarEndpoints>(x => x.Optional(null), strictGraph),
            HttpChain.ChainFor<StrictScalarEndpoints>(x => x.Parameters(null!), strictGraph),
            HttpChain.ChainFor<StrictScalarEndpoints>(x => x.Query(null!), strictGraph)
        };

        // GH-6861: DateOnly values read as yyyy-MM-dd only, in strict binding, from a graph of their own since the flag
        // is read when a chain is built
        var isoDateOnlyGraph = new HttpGraph(new WolverineOptions
        {
            ApplicationAssembly = typeof(ThingEndpoints).Assembly,
            EnableRelayOfUserName = true
        }, container)
        {
            RejectUnparseableQueryValues = true,
            RejectUnparseableHeaderValues = true,
            ParseDateOnlyAsIsoOnly = true
        };

        var isoDateOnlyChains = new[]
        {
            HttpChain.ChainFor<IsoDateOnlyEndpoints>(x => x.Route(default), isoDateOnlyGraph),
            HttpChain.ChainFor<IsoDateOnlyEndpoints>(x => x.Optional(null), isoDateOnlyGraph),
            HttpChain.ChainFor<IsoDateOnlyEndpoints>(x => x.Query(default, null, null!, null!, default), isoDateOnlyGraph),
            HttpChain.ChainFor<IsoDateOnlyEndpoints>(x => x.Header(default, null), isoDateOnlyGraph),
            HttpChain.ChainFor<IsoDateOnlyEndpoints>(x => x.Form(default), isoDateOnlyGraph),
            HttpChain.ChainFor<IsoDateOnlyEndpoints>(x => x.Wrapper(default), isoDateOnlyGraph),
            HttpChain.ChainFor<IsoDateOnlyEndpoints>(x => x.Range(null!), isoDateOnlyGraph)
        };

        // GH-6320: binding names that are not identifiers, or hold characters a string literal has to escape
        var bindingNameChains = new[]
        {
            HttpChain.ChainFor<BindingNameEndpoints>(x => x.Query(null), httpGraph),
            HttpChain.ChainFor<BindingNameEndpoints>(x => x.QueryArray(null!), httpGraph),
            HttpChain.ChainFor<BindingNameEndpoints>(x => x.QueryList(null!), strictGraph),
            HttpChain.ChainFor<BindingNameEndpoints>(x => x.Header(null), httpGraph),
            HttpChain.ChainFor<BindingNameEndpoints>(x => x.Form(null), httpGraph),
            HttpChain.ChainFor<BindingNameEndpoints>(x => x.Keyword(null, 0), httpGraph),
            HttpChain.ChainFor<BindingNameEndpoints>(x => x.KeywordList(null!), httpGraph),
            HttpChain.ChainFor<BindingNameEndpoints>(x => x.Collide(null, null), httpGraph)
        };

        // GH-6323: a route pattern holding a backtick and a regex constraint's backslash
        var routePatternChain = HttpChain.ChainFor<RoutePatternEndpoints>(x => x.Get(null!), httpGraph);

        // GH-6753: middleware conventions that stop the request -- Validate returning ProblemDetails,
        // IEnumerable<string> or RequirementResult, and Before returning IResult -- and an int status code return
        var middlewareChains = new[]
        {
            HttpChain.ChainFor(typeof(ProblemDetailsEndpoints), nameof(ProblemDetailsEndpoints.Post), httpGraph),
            HttpChain.ChainFor(typeof(SimpleValidationEndpoints), nameof(SimpleValidationEndpoints.Post), httpGraph),
            HttpChain.ChainFor(typeof(RequirementResultEndpoints), nameof(RequirementResultEndpoints.Put), httpGraph),
            HttpChain.ChainFor(typeof(IResultMiddlewareEndpoints), nameof(IResultMiddlewareEndpoints.Post), httpGraph),
            HttpChain.ChainFor(typeof(StatusCodeEndpoints), nameof(StatusCodeEndpoints.Post), httpGraph)
        };
        new ProblemDetailsFromMiddleware().Apply(middlewareChains, httpGraph.Rules, container);

        // GH-6753: [ResponseCache], as the policy MapWolverineEndpoints() registers applies it
        var responseCacheChains = new[]
        {
            HttpChain.ChainFor(typeof(ResponseCacheEndpoints), nameof(ResponseCacheEndpoints.GetOne), httpGraph),
            HttpChain.ChainFor(typeof(ResponseCacheEndpoints), nameof(ResponseCacheEndpoints.GetTwo), httpGraph)
        };
        new HttpChainResponseCacheHeaderPolicy().Apply(responseCacheChains, httpGraph.Rules, container);

        var chains = new[]
        {
            helloChain, createChain, getByIdChain, searchChain, getItemsChain,
            pagedChain, resultChain, deleteChain, publishChain, filterChain, uploadChain, dedupChain,
            dedupWithoutBodyChain, onceChain, onceQuietlyChain, thingIdChain, thingCodeChain, authedChain,
            routePatternChain
        }.Concat(queryCollectionChains).Concat(strictQueryCollectionChains).Concat(strictScalarChains)
            .Concat(isoDateOnlyChains).Concat(bindingNameChains)
            .Concat(middlewareChains).Concat(responseCacheChains).ToArray();

        // TagHttpHandlerFrame.GenerateFSharpCode — applied to all chains via TagHttpHandlerPolicy.
        // DetectTenantIdFrame.GenerateFSharpCode — applied to all chains when at least one
        // tenant-detection strategy is configured.
        var tagPolicy = new TagHttpHandlerPolicy();
        tagPolicy.Apply(chains, httpGraph.Rules, container);

        var tenantDetection = new TenantIdDetection();
        tenantDetection.IsRequestHeaderValue("x-tenant-id");
        ((IHttpPolicy)tenantDetection).Apply(chains, httpGraph.Rules, container);

        // GH-5644. The target language goes on the assembly BEFORE anything is assembled into it, exactly as
        // `codegen write --language fsharp` does it. AddAotRoots reads it to leave the C#-only Native AOT
        // rooting block out of F#; an assembly left on the C# default and then rendered as F# carries a block
        // that does not compile.
        var generatedAssembly = httpGraph.StartAssembly(httpGraph.Rules);
        generatedAssembly.TargetLanguage = language;

        foreach (var chain in chains)
        {
            ((ICodeFile)chain).AssembleTypes(generatedAssembly);
        }

        // WriteEndpointTypesFrame.GenerateFSharpCode — emitted by HttpEndpointRegistryCodeFile as
        // the body of GeneratedHttpEndpointRegistry.EndpointTypes(). Built the way HttpGraph.BuildFiles builds
        // it, generated endpoint type names included, and assembled as `codegen write` assembles it. That is
        // per instance (AsCodegenCommand) rather than through the process-wide
        // DynamicCodeBuilder.WithinCodegenCommand, which would leak into the tests running beside this one.
        var allEndpointTypes = new[]
        {
            typeof(ThingEndpoints), typeof(AuthedEndpoints), typeof(QueryCollectionEndpoints),
            typeof(StrictQueryCollectionEndpoints), typeof(StrictScalarEndpoints), typeof(IsoDateOnlyEndpoints),
            typeof(BindingNameEndpoints), typeof(RoutePatternEndpoints),
            typeof(ProblemDetailsEndpoints), typeof(SimpleValidationEndpoints), typeof(RequirementResultEndpoints),
            typeof(IResultMiddlewareEndpoints), typeof(StatusCodeEndpoints)
        };
        var registryFile = new HttpEndpointRegistryCodeFile(allEndpointTypes,
            generatedEndpointTypeNames: chains.Select(x => ((ICodeFile)x).FileName))
        {
            AsCodegenCommand = true
        };
        ((ICodeFile)registryFile).AssembleTypes(generatedAssembly);

        var serviceVariableSource = new ServiceCollectionServerVariableSource(container);
        return language == CodegenLanguage.fsharp
            ? generatedAssembly.GenerateFSharpCode(serviceVariableSource)
            : generatedAssembly.GenerateCode(serviceVariableSource);
    }

    // Codegen never opens a connection; the string only has to be well-formed for AddMarten bootstrap
    private const string MartenConnectionString =
        "Host=localhost;Port=5433;Database=postgres;Username=postgres;password=postgres";

    /// <summary>
    ///     GH-5401. Renders the <c>[WaitForProjection&lt;T&gt;]</c> endpoints in <see cref="ReadYourWritesEndpoints" />
    ///     as F#. The attribute needs a document store integrated with Wolverine, which the no-host container above
    ///     does not have, so these chains come from a host with Marten that is built but never started (no database,
    ///     no Roslyn). Exercises both read-your-writes frames in their HTTP form: the request token read before the
    ///     endpoint, and the wait after the commit that writes the response headers.
    /// </summary>
    public static string GenerateReadYourWritesCode()
    {
        // Deliberately NOT setting DynamicCodeBuilder.WithinCodegenCommand, as the Marten gates do. The flag is
        // process-wide and HttpFSharpFrameTests runs this in parallel with the compile gate's GenerateCode(), and
        // nothing here needs it: the host is never started and the chains come straight from the HttpGraph.
        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddMarten(m => m.Connection(MartenConnectionString)).IntegrateWithWolverine();
                opts.Services.AddWolverineHttp();

                opts.Discovery.DisableConventionalDiscovery();
            })
            .Build();

        // Applies the Marten integration to the options without starting the host
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

        var httpGraph = new HttpGraph(runtime.Options, host.Services.GetRequiredService<IServiceContainer>());

        var chains = new[]
        {
            HttpChain.ChainFor(typeof(ReadYourWritesEndpoints), nameof(ReadYourWritesEndpoints.Post), httpGraph),
            HttpChain.ChainFor(typeof(ReadYourWritesEndpoints), nameof(ReadYourWritesEndpoints.Get), httpGraph),

            // GH-6438: the missing-resource guards of required [Entity] and [ReadAggregate] loads
            HttpChain.ChainFor(typeof(RequiredEntityEndpoints), nameof(RequiredEntityEndpoints.Show), httpGraph),
            HttpChain.ChainFor(typeof(RequiredEntityEndpoints), nameof(RequiredEntityEndpoints.ShowWithProblem), httpGraph),
            HttpChain.ChainFor(typeof(RequiredEntityEndpoints), nameof(RequiredEntityEndpoints.Total), httpGraph)
        };

        var generatedAssembly = httpGraph.StartAssembly(httpGraph.Rules);
        generatedAssembly.TargetLanguage = CodegenLanguage.fsharp;

        foreach (var chain in chains)
        {
            ((ICodeFile)chain).AssembleTypes(generatedAssembly);
        }

        return generatedAssembly.GenerateFSharpCode(host.Services.GetService<IServiceVariableSource>());
    }

    /// <summary>
    ///     GH-6753. A MESSAGE handler whose Validate method returns ProblemDetails, in an application that uses
    ///     Wolverine.Http: the ProblemDetails continuation logs the problems and stops the handler. Rendered from a host
    ///     that is built but never started, as the Core gate does.
    /// </summary>
    public static string GenerateMessageHandlerCode()
    {
        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.Discovery.IncludeType(typeof(CheckedMessageHandler));

                // What MapWolverineEndpoints() registers
                opts.CodeGeneration.AddContinuationStrategy<ProblemDetailsContinuationPolicy>();
            })
            .Build();

        // Resolving the code file collections compiles the handler graph without starting the host
        _ = host.Services.GetServices<ICodeFileCollection>().ToArray();
        var handlerGraph = host.Services.GetRequiredService<Wolverine.Runtime.Handlers.HandlerGraph>();

        var chain = handlerGraph.ChainFor<CheckedMessage>()!;
        var generatedAssembly = handlerGraph.StartAssembly(handlerGraph.Rules);
        generatedAssembly.TargetLanguage = CodegenLanguage.fsharp;
        ((ICodeFile)chain).AssembleTypes(generatedAssembly);

        return generatedAssembly.GenerateFSharpCode(host.Services.GetService<IServiceVariableSource>());
    }

    public static string MessageHandlerGeneratedFilePath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.Http.FSharpFixture", "MessageHandlerGenerated.fs");
    }

    public static string ReadYourWritesGeneratedFilePath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.Http.FSharpFixture", "ReadYourWritesGenerated.fs");
    }

    public static string DefaultGeneratedFilePath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.Http.FSharpFixture", "Generated.fs");
    }

    public static string FixtureProjectPath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.Http.FSharpFixture", "Wolverine.Http.FSharpFixture.fsproj");
    }
}
