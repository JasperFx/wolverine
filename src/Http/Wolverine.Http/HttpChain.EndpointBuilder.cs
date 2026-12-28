using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Routing;
using Wolverine.Http.Resources;
using Wolverine.Http.Runtime;

namespace Wolverine.Http;

public partial class HttpChain : IEndpointConventionBuilder
{
    private readonly List<Action<EndpointBuilder>> _builderConfigurations = new();
    private readonly List<Action<EndpointBuilder>> _finallyBuilderConfigurations = new();

    /// <summary>
    /// Configure ASP.Net Core endpoint metadata
    /// </summary>
    // ReSharper disable once InconsistentNaming
    public RouteHandlerBuilder Metadata { get; }

    /// <summary>
    /// Indicates whether the endpoint builder for this chain requires access to the application's
    /// service provider. Default value is <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// If <see langword="true"/>, the <c>RouteEndpointBuilder</c> used to build this chain's endpoint
    /// will be instantiated with the service provider exposed by the parent <see cref="HttpGraph"/>.
    /// </remarks>
    internal bool RequiresApplicationServices { get; set; }

    public void Add(Action<EndpointBuilder> convention)
    {
        _builderConfigurations.Add(convention);
    }

    /// <summary>
    /// Adds a convention that runs before every convention added so far, for metadata that those need to find.
    /// </summary>
    internal void AddFirst(Action<EndpointBuilder> convention)
    {
        _builderConfigurations.Insert(0, convention);
    }

    public void Finally(Action<EndpointBuilder> finallyConvention)
    {
        _finallyBuilderConfigurations.Add(finallyConvention);
    }

    private readonly List<Type> _endpointMetadataProviderTypes = [];

    /// <summary>
    ///     GH-4825. The types this chain actually closed <see cref="Applier{T}" /> over while its endpoint
    ///     was built, for the Native AOT rooting block.
    /// </summary>
    /// <remarks>
    ///     Recorded as the closes happen rather than recomputed later, so the rooting block cannot drift
    ///     from the three places <see cref="BuildEndpoint" /> hands a type to
    ///     <c>tryApplyAsEndpointMetadataProvider</c>. <see cref="HttpGraph.BuildFiles" /> reads this after
    ///     <see cref="HttpGraph.DiscoverEndpoints" /> has built every endpoint, which is the only order
    ///     <c>codegen write</c> runs them in.
    ///     <para>
    ///     GH-4841. That ordering is the one assumption this shape makes, and the alternative -- recomputing
    ///     the candidate set from the resource type, the parameters and the middleware's created variables
    ///     -- makes none, but drifts silently the day a fourth call site is added. The recorded form was kept
    ///     because its failure mode is the one that can be checked: <see cref="HttpGraph.BuildFiles" />
    ///     refuses to generate while any chain's <see cref="Endpoint" /> is still null, so "nothing was
    ///     recorded" can never read as "nothing needed rooting".
    ///     </para>
    /// </remarks>
    internal IReadOnlyList<Type> EndpointMetadataProviderTypes => _endpointMetadataProviderTypes;

    private bool tryApplyAsEndpointMetadataProvider(Type? type, RouteEndpointBuilder builder)
    {
        if (type != null && type.CanBeCastTo(typeof(IEndpointMetadataProvider)))
        {
            _endpointMetadataProviderTypes.Add(type);

            var applier = typeof(Applier<>).CloseAndBuildAs<IApplier>(type);
            applier.Apply(builder, Method.Method);

            return true;
        }

        return false;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "QuickBuild closes [FromKeyedServices] parameters via CloseAndBuildAs. _handlerType is populated from the generated handler assembly's ExportedTypes; constructors are emitted by codegen. AOT consumers pre-generate handlers via TypeLoadMode.Static.")]
    [UnconditionalSuppressMessage("Trimming", "IL2077",
        Justification = "_handlerType is populated from the generated handler assembly; constructors are emitted by codegen so they survive trimming in any practical setup.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "QuickBuild closes IFinder<TParameter> via MakeGenericType + Activator.CreateInstance; AOT consumers run pre-generated handlers via TypeLoadMode.Static.")]
    private HttpHandler buildHandler()
    {
        // GH-4749: only initialize when there is nothing to use yet. Each InitializeSynchronously
        // starts a fresh GeneratedAssembly that this already-assembled chain contributes no types to,
        // so re-running it is pure waste at best.
        if (_handlerType == null)
        {
            this.InitializeSynchronously(_parent.Rules, _parent, _parent.Container.Services);
        }

        if (_handlerType == null)
        {
            throw new InvalidOperationException(
                $"Failed to resolve the generated handler type for endpoint {_fileName} " +
                $"({string.Join(", ", _httpMethods)} {RoutePattern?.RawText}) " +
                $"on handler type {Method.HandlerType.FullNameInCode()}. " +
                $"The generated source code was:\n{_generatedType?.SourceCode}");
        }

        var handler = (HttpHandler)_parent.Container.QuickBuild(_handlerType);

        // GH-5042: an endpoint can own its JSON format instead of taking the application's
        if (JsonSerializerOptions != null)
        {
            handler.JsonSerializerOptions = JsonSerializerOptions;
        }

        return handler;
    }

    private HttpHandler? _staticHandler;

    /// <summary>
    ///     GH-6419. The <see cref="TypeLoadMode.Static" /> handler build that <see cref="BuildEndpoint" /> used to do
    ///     while the endpoints were mapped, now done when Wolverine starts, so a handler that cannot be built still
    ///     fails the start rather than the first request.
    /// </summary>
    internal void BuildStaticHandler()
    {
        _staticHandler ??= buildHandler();
    }

    public RouteEndpoint BuildEndpoint(RouteWarmup warmup)
    {
        if (Endpoint != null) return Endpoint;

        RequestDelegate? requestDelegate = null;

        // GH-6873. Builds the endpoint's handler if it is not built yet, so the error policies can do that before
        // a request's retry budget starts counting
        Action ensureHandlerBuilt;
        if (_parent.Rules.TypeLoadMode == TypeLoadMode.Static && !DynamicCodeBuilder.WithinCodegenCommand)
        {
            // GH-6419. Built when Wolverine starts, by HttpGraph.AssertPreBuiltTypesAndBuildHandlers(), and not
            // here: this runs from MapWolverineEndpoints() in Program.cs, before the command line has decided
            // whether this process will serve requests at all. The fallback only covers an endpoint built outside
            // of that, which then builds on its first request
            requestDelegate = c => (_staticHandler ??= buildHandler()).Handle(c);
            ensureHandlerBuilt = () => _staticHandler ??= buildHandler();
        }
        else
        {
            if (warmup == RouteWarmup.Eager && !DynamicCodeBuilder.WithinCodegenCommand)
            {
                var handler = buildHandler();
                requestDelegate = c => handler.Handle(c);
                ensureHandlerBuilt = static () => { };
            }
            else
            {
                var handler = new Lazy<HttpHandler>(buildHandler);
                requestDelegate = c => handler.Value.Handle(c);
                ensureHandlerBuilt = () => _ = handler.Value;
            }
        }

        // GH-6619. A concurrency failure from any endpoint is a 409, not only from the ones carrying the conflict
        // middleware. Innermost, where the generated code's own catch would be
        if (_parent.AnswersConflictsOnEveryEndpoint is { } conflictOptions)
        {
            requestDelegate = ConflictMapping.AnswerConflicts(requestDelegate, conflictOptions);
        }

        // GH-6874. An unknown tenant is found out when the session is opened, before the generated code's try block
        if (AnswersUnknownTenant)
        {
            requestDelegate = TenancyProblemMapping.AnswerUnknownTenants(requestDelegate);
        }

        // GH-5206. Whether this endpoint claims inside its transaction is only known once its code is generated,
        // which may be on its first request; the wrapper does nothing unless the generated code arms it
        if (DeduplicatedWithResponse != null || Deduplication != null)
        {
            requestDelegate = HttpHandler.RecheckDeduplicatedRefusals(requestDelegate);
        }

        // GH-6575. Outermost, so each retry runs the whole endpoint again, deduplication checks included
        if (ErrorPolicies != null)
        {
            requestDelegate = HttpErrorPolicyExecution.Wrap(requestDelegate, this, ensureHandlerBuilt);
        }

        var builder = new RouteEndpointBuilder(requestDelegate, RoutePattern!, Order)
        {
            DisplayName = DisplayName,
            ApplicationServices = RequiresApplicationServices
                ? _parent.Container.Services
                : EmptyServiceProvider.Instance // equivalent to not passing a value at all
        };

        establishResourceTypeMetadata(builder);
        foreach (var configuration in _builderConfigurations) configuration(builder);
        foreach (var finallyConfiguration in _finallyBuilderConfigurations) finallyConfiguration(builder);

        foreach (var parameter in Method.Method.GetParameters())
        {
            tryApplyAsEndpointMetadataProvider(parameter.ParameterType, builder);
        }

        foreach (var created in Middleware.SelectMany(x => x.Creates))
        {
            tryApplyAsEndpointMetadataProvider(created.VariableType, builder);
        }

        describeProblemDetailsContinuations(builder);

        // GH-6551. What the OnCommitFailed methods can answer with
        describeCommitFailureResults(builder);
        describeEmptyUnionResponse(builder);

        // GH-6619. Last, so a 409 the endpoint or its middleware declares is not listed twice
        if (DescribesConflict && !declaresStatus(builder, ConflictMapping.ConflictStatusCode))
        {
            builder.Metadata.Add(new ProducesProblemDetailsResponseTypeMetadata(ConflictMapping.ConflictStatusCode));
        }

        if (RouteName.IsNotEmpty())
        {
            builder.Metadata.Add(new RouteNameMetadata(RouteName));
        }

        if (HasExplicitOperationId)
        {
            _explicitOperationIdName = new EndpointNameMetadata(OperationId);
            builder.Metadata.Add(_explicitOperationIdName);
        }

        if (EndpointSummary.IsNotEmpty())
        {
            builder.Metadata.Add(new EndpointSummaryAttribute(EndpointSummary));
        }

        if (EndpointDescription.IsNotEmpty())
        {
            builder.Metadata.Add(new EndpointDescriptionAttribute(EndpointDescription));
        }

        Endpoint = (RouteEndpoint?)builder.Build();
        return Endpoint!;
    }

    // GH-6565. Set by applyMetadata() for an endpoint that reads a JSON request body
    private bool _readsJsonBody;

    /// <summary>
    ///     GH-6619. Does the OpenAPI description list the 409 ProblemDetails a concurrency failure is answered with? Set
    ///     by <see cref="Runtime.ConflictProblemPolicy" /> on the endpoints that can write to a store
    /// </summary>
    internal bool DescribesConflict { get; set; }

    /// <summary>
    ///     The OpenAPI responses of the <c>Validate</c>, <c>Before</c> and middleware methods. A method returning
    ///     <see cref="ProblemDetails" /> is described as a 400 problem unless it says otherwise.
    /// </summary>
    /// <remarks>
    ///     GH-6292. The 400 used to be the only status a <see cref="ProblemDetails" /> continuation was ever described
    ///     with, whatever its <see cref="ProblemDetails.Status" />, so a generated client threw away the problem body of
    ///     any other status. Now:
    ///     <list type="bullet">
    ///         <item>
    ///             <c>[ProducesResponseType]</c> (or any other response metadata attribute) on a middleware method is part
    ///             of the endpoint's description. When it gives a <see cref="ProblemDetails" /> status, that replaces the
    ///             default 400 for that method.
    ///         </item>
    ///         <item>
    ///             A <see cref="MergePatch{T}" /> or <c>JsonPatchDocument&lt;T&gt;</c> endpoint with a
    ///             <see cref="ProblemDetails" /> continuation also declares the 422 that <c>ApplyToOrProblem()</c> answers.
    ///         </item>
    ///     </list>
    ///     The 404, 412 and 428 problems are declared where they are decided: the missing resource rules and
    ///     <see cref="ConditionalRequestAttribute" />.
    /// </remarks>
    private void describeProblemDetailsContinuations(RouteEndpointBuilder builder)
    {
        var needsDefault400 = false;
        var hasProblemDetailsContinuation = false;

        foreach (var frame in Middleware)
        {
            var createsProblem = frame.Creates.Any(x => x.VariableType == typeof(ProblemDetails));
            hasProblemDetailsContinuation |= createsProblem;

            var declared = frame is MethodCall call ? responseMetadataOf(call.Method) : [];
            foreach (var metadata in declared)
            {
                builder.Metadata.Add(metadata);
            }

            if (createsProblem && !declared.Any(declaresProblemDetails))
            {
                needsDefault400 = true;
            }
        }

        // Set up OpenAPI data for ProblemDetails with status code 400 if not already exists
        if (needsDefault400 && !builder.Metadata.OfType<WolverineProducesResponseTypeMetadata>()
                .Any(x => x.Type != null && x.Type.CanBeCastTo<ProblemDetails>()))
        {
            builder.Metadata.Add(new ProducesProblemDetailsResponseTypeMetadata());
        }

        if (hasProblemDetailsContinuation && isPatchDocument(RequestType) && !declaresStatus(builder, 422))
        {
            builder.Metadata.Add(new ProducesProblemDetailsResponseTypeMetadata(StatusCodes.Status422UnprocessableEntity));
        }

        // GH-6565. A malformed, empty or wrong-typed request body is answered with a ProblemDetails ("Invalid JSON
        // format"), in a Native AOT application as well now, so the document says so. GH-6619: a 422 by default
        // (WolverineHttpOptions.InvalidRequestBodyStatusCode), where it was a 400. Last, and only when nothing above
        // described that status already, so the endpoint carries one of it whatever the reasons for it
        var invalidBodyStatus = _parent.InvalidRequestBodyStatusCode;
        if (_readsJsonBody && !declaresStatus(builder, invalidBodyStatus))
        {
            builder.Metadata.Add(new ProducesProblemDetailsResponseTypeMetadata(invalidBodyStatus));
        }
    }

    /// <summary>
    ///     GH-6751. The status a <see cref="ProblemDetails" /> without one is written with when a before-type method
    ///     returns it: the one ProblemDetails status the method declares with <c>[ProducesResponseType]</c>, otherwise
    ///     400, which is what <see cref="describeProblemDetailsContinuations" /> puts in the OpenAPI document
    /// </summary>
    internal static int DefaultProblemStatusFor(MethodInfo method)
    {
        var declared = responseMetadataOf(method)
            .Where(declaresProblemDetails)
            .Select(x => x switch
            {
                IProducesResponseTypeMetadata produces => produces.StatusCode,
                IApiResponseMetadataProvider provider => provider.StatusCode,
                _ => 0
            })
            .Where(x => x >= 400)
            .Distinct()
            .ToArray();

        return declared.Length == 1 ? declared[0] : StatusCodes.Status400BadRequest;
    }

    private static object[] responseMetadataOf(MethodInfo method)
    {
        return method.GetCustomAttributes(true)
            .Where(x => x is IProducesResponseTypeMetadata or IApiResponseMetadataProvider)
            .ToArray();
    }

    private static bool declaresProblemDetails(object metadata)
    {
        var type = metadata switch
        {
            IProducesResponseTypeMetadata produces => produces.Type,
            IApiResponseMetadataProvider provider => provider.Type,
            _ => null
        };

        return type != null && type.CanBeCastTo<ProblemDetails>();
    }

    private static bool declaresStatus(RouteEndpointBuilder builder, int statusCode)
    {
        return builder.Metadata.OfType<IProducesResponseTypeMetadata>().Any(x => x.StatusCode == statusCode)
               || builder.Metadata.OfType<IApiResponseMetadataProvider>().Any(x => x.StatusCode == statusCode);
    }

    // JsonPatchDocument<T> lives in WolverineFx.Http.JsonPatch, which Wolverine.Http cannot reference
    private const string JsonPatchDocumentTypeName = "Microsoft.AspNetCore.JsonPatch.SystemTextJson.JsonPatchDocument`1";

    private static bool isPatchDocument(Type? type)
    {
        return MergePatchTypes.IsMergePatch(type) ||
               type is { IsGenericType: true } &&
               type.GetGenericTypeDefinition().FullName == JsonPatchDocumentTypeName;
    }

    private void establishResourceTypeMetadata(RouteEndpointBuilder builder)
    {
        // GH-6272: the item type and the streamed content type
        if (StreamedResponse is { } streamed)
        {
            Metadata.Produces(200, streamed.DescribedResponseType, streamed.ContentType);
            Metadata.Produces(404);
            return;
        }

        if (tryApplyAsEndpointMetadataProvider(ResourceType, builder)) return;

        if (UnionResponse.TryRead(ResourceType, UnionSharedStatusCodesRefusedBy, out var cases))
        {
            foreach (var @case in cases) establishUnionCaseMetadata(@case, builder);
            _describesUnionCases = true;
            return;
        }

        if (ResourceType == null || ResourceType == typeof(void) || ResourceType.FullName == "Microsoft.FSharp.Core.Unit")
        {
            Metadata.Produces(204);
            return;
        }

        if (ResourceType.CanBeCastTo<ISideEffect>())
        {
            Metadata.Produces(204);
            return;
        }

        if (ResourceType == typeof(string))
        {
            Metadata.Produces(200, typeof(string), "text/plain");

            // Unlike the JSON branch below, a string endpoint has never advertised its missing-resource status
            // -- a null string used to throw out of HttpHandler.WriteString rather than answer anything at all.
            // Only document the status when the endpoint explicitly opted into one, so that fixing the null
            // string does not silently rewrite the OpenAPI of every string returning endpoint in the world.
            if (MissingResponseBodyWritesProblemDetails)
            {
                // GH-6275. Opted in, so documenting it reshapes nothing that existed before
                Metadata.Produces<ProblemDetails>(404, "application/problem+json");
            }
            else if (MissingResponseBodyStatusCode != 404)
            {
                Metadata.Produces(MissingResponseBodyStatusCode);
            }

            return;
        }

        // GH-6281: a paged response is described as what its writer writes, the envelope by default
        var describedType = TryFindPagedListElementType(out var pagedElementType)
            ? _parent.Paging.Writer.DescribeResponseType(pagedElementType!)
            : ResourceType;

        Metadata.Produces(200, describedType, "application/json");

        // 404 unless this endpoint opted into an empty 204 for a null response body. Resolved by
        // ResolveMissingResponseBody() before this runs, and the same value the response writer emits,
        // so the generated OpenAPI cannot drift from what the endpoint actually returns.
        // GH-6275. A problem body with the 404 when the endpoint or the application opted into one
        if (MissingResponseBodyWritesProblemDetails)
        {
            Metadata.Produces<ProblemDetails>(404, "application/problem+json");
        }
        else
        {
            Metadata.Produces(MissingResponseBodyStatusCode);
        }
    }

    private bool _describesUnionCases;

    /// <summary>
    ///     GH-6402. <c>default(TUnion)</c> holds no case, and the generated code answers it with an empty
    ///     <see cref="MissingResponseBodyStatusCode" /> response (404 unless the endpoint opted into 204). List that
    ///     response too, unless a case, an attribute or a convention already describes the status code. Done once
    ///     every other piece of metadata is in place, so a typed description of the status is never shadowed.
    /// </summary>
    private void describeEmptyUnionResponse(RouteEndpointBuilder builder)
    {
        if (!_describesUnionCases || declaresStatus(builder, MissingResponseBodyStatusCode)) return;

        builder.Metadata.Add(new EmptyResponseMetadata(MissingResponseBodyStatusCode));
    }

    // GH-6266: one documented response per case of a union resource type
    private void establishUnionCaseMetadata(UnionCase @case, RouteEndpointBuilder builder)
    {
        // CreationResponse and AcceptResponse describe themselves from the METHOD's return type, which here
        // is the union and not the case
        if (@case.CaseType.CanBeCastTo<CreationResponse>() || @case.CaseType.CanBeCastTo<AcceptResponse>())
        {
            builder.Metadata.Add(new WolverineProducesResponseTypeMetadata
            {
                Type = @case.CaseType, StatusCode = @case.CaseType.CanBeCastTo<CreationResponse>() ? 201 : 202
            });
            return;
        }

        if (tryApplyAsEndpointMetadataProvider(@case.CaseType, builder)) return;

        switch (@case.Kind)
        {
            case UnionCaseKind.Result:
            case UnionCaseKind.StatusCode:
                // A bare IResult or a status code says nothing about itself ahead of time
                return;
            case UnionCaseKind.Problem:
                Metadata.Produces(@case.StatusCode, @case.CaseType, "application/problem+json");
                return;
            case UnionCaseKind.Text:
                Metadata.Produces(@case.StatusCode, typeof(string), "text/plain");
                return;
            default:
                Metadata.Produces(@case.StatusCode, @case.CaseType, "application/json");
                return;
        }
    }

    internal interface IApplier
    {
        void Apply(EndpointBuilder builder, MethodInfo method);
    }

    /// <summary>
    ///     Invokes <see cref="IEndpointMetadataProvider.PopulateMetadata" /> — a static abstract interface
    ///     member, so a generic instantiation is the only way to call it at all.
    /// </summary>
    /// <remarks>
    ///     GH-4825. Public, not internal, because the emitted Native AOT rooting block names this closed
    ///     type inside a <c>typeof()</c> in generated code, and generated code cannot see an internal type.
    /// </remarks>
    public class Applier<T> : IApplier where T : IEndpointMetadataProvider
    {
        public void Apply(EndpointBuilder builder, MethodInfo method)
        {
            T.PopulateMetadata(method, builder);
        }
    }

    // Copied directly from `Microsoft.AspNetCore.Builder.EndpointBuilder`. Serves as the default
    // value of `RouteEndpointBuilder.ApplicationServices` when the endpoint does not require the
    // application's service provider.
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public static EmptyServiceProvider Instance { get; } = new EmptyServiceProvider();
        public object? GetService(Type serviceType) => null;
    }
}

/// <summary>GH-6402. A response with a status code and no body</summary>
internal class EmptyResponseMetadata(int statusCode) : IProducesResponseTypeMetadata
{
    public Type? Type => typeof(void);
    public int StatusCode { get; } = statusCode;
    public IEnumerable<string> ContentTypes => [];
}

internal class ProducesProblemDetailsResponseTypeMetadata : IProducesResponseTypeMetadata
{
    public ProducesProblemDetailsResponseTypeMetadata(int statusCode = StatusCodes.Status400BadRequest)
    {
        StatusCode = statusCode;
    }

    public Type? Type => typeof(ProblemDetails);
    public int StatusCode { get; }
    public IEnumerable<string> ContentTypes => new string[] {"application/problem+json" };
}