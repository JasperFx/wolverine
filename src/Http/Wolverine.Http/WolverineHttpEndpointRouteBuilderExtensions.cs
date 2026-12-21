using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Core.IoC;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolverine.Configuration;
using JasperFx.Events;
using JasperFx.Events.EventModeling;
using Wolverine.Configuration.Capabilities;
using Wolverine.Http.ApiVersioning;
using Wolverine.Http.CodeGen;
using Wolverine.Http.Diagnostics;
using Wolverine.Http.Runtime;
using Wolverine.Http.Transport;
using Wolverine.Http.Validation;
using Wolverine.Http.Validation.Internals;
using Wolverine.Middleware;
using Wolverine.Runtime;
using Wolverine.Runtime.Routing;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Wolverine.Http;

public class WolverineRequiredException : Exception
{
    public WolverineRequiredException(Exception? innerException) : base(
        "Wolverine is either not added to this application through IHostBuilder.UseWolverine() or is invalid",
        innerException)
    {
        HelpLink = WolverineErrorReference.For("wolverine-required-exception");
    }

    /// <summary>The message, with a last line linking to this exception's page in the Wolverine error reference (GH-6186).</summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}

public static class WolverineHttpEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Just a helper to configure the correct JsonOptions used by both Wolverine and Minimal API
    /// </summary>
    /// <param name="services"></param>
    /// <param name="configure"></param>
    public static void ConfigureSystemTextJsonForWolverineOrMinimalApi(this IServiceCollection services,
        Action<JsonOptions> configure)
    {
        services.Configure<JsonOptions>(configure);
    }

    /// <summary>
    /// Use the request body of type T to immediately invoke the incoming command with Wolverine
    /// </summary>
    /// <param name="endpoints"></param>
    /// <param name="url"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public static RouteHandlerBuilder MapPostToWolverine<T>(this IEndpointRouteBuilder endpoints, [StringSyntax("Route")]string url)
    {
        var runtime = GetWolverineRuntime(endpoints);
        var invoker = new Lazy<IMessageInvoker>(() => runtime.FindInvoker(typeof(T)));
        return endpoints.MapPost(url,
            ([FromBody] T message, HttpContext context) => invoker.Value.InvokeAsync(message!,
                MessageBus.Build(runtime, context.TraceIdentifier), context.RequestAborted));
    }

    /// <summary>
    /// Use the request body of type T to immediately invoke the incoming command with Wolverine
    /// </summary>
    /// <param name="endpoints"></param>
    /// <param name="url"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public static RouteHandlerBuilder MapPutToWolverine<T>(this IEndpointRouteBuilder endpoints, [StringSyntax("Route")]string url)
    {
        var runtime = GetWolverineRuntime(endpoints);
        var invoker = new Lazy<IMessageInvoker>(() => runtime.FindInvoker(typeof(T)));
        return endpoints.MapPut(url,
            ([FromBody] T message, HttpContext context) => invoker.Value.InvokeAsync(message!,
                MessageBus.Build(runtime, context.TraceIdentifier), context.RequestAborted));
    }

    /// <summary>
    /// Use the request body of type T to immediately invoke the incoming command with Wolverine
    /// </summary>
    /// <param name="endpoints"></param>
    /// <param name="url"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public static RouteHandlerBuilder MapDeleteToWolverine<T>(this IEndpointRouteBuilder endpoints, [StringSyntax("Route")]string url)
    {
        var runtime = GetWolverineRuntime(endpoints);
        var invoker = new Lazy<IMessageInvoker>(() => runtime.FindInvoker(typeof(T)));
        return endpoints.MapDelete(url,
            ([FromBody] T message, HttpContext context) => invoker.Value.InvokeAsync(message!,
                MessageBus.Build(runtime, context.TraceIdentifier), context.RequestAborted));
    }

    /// <summary>
    /// Use the request body of type TRequest to immediately invoke the incoming command with Wolverine and return
    /// the response TResponse back to the caller
    /// </summary>
    /// <param name="endpoints"></param>
    /// <param name="url"></param>
    /// <typeparam name="TRequest"></typeparam>
    /// <typeparam name="TResponse"></typeparam>
    /// <returns></returns>
    public static RouteHandlerBuilder MapPostToWolverine<TRequest, TResponse>(this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string url)
    {
        var runtime = GetWolverineRuntime(endpoints);
        var invoker = new Lazy<IMessageInvoker>(() => runtime.FindInvoker(typeof(TRequest)));
        return endpoints.MapPost(url,
            ([FromBody] TRequest message, HttpContext context) => invoker.Value.InvokeAsync<TResponse>(message!,
                MessageBus.Build(runtime, context.TraceIdentifier), context.RequestAborted));
    }

    /// <summary>
    /// Use the request body of type TRequest to immediately invoke the incoming command with Wolverine and return
    /// the response TResponse back to the caller
    /// </summary>
    /// <param name="endpoints"></param>
    /// <param name="url"></param>
    /// <typeparam name="TRequest"></typeparam>
    /// <typeparam name="TResponse"></typeparam>
    /// <returns></returns>
    public static RouteHandlerBuilder MapPutToWolverine<TRequest, TResponse>(this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string url)
    {
        var runtime = GetWolverineRuntime(endpoints);
        var invoker = new Lazy<IMessageInvoker>(() => runtime.FindInvoker(typeof(TRequest)));
        return endpoints.MapPut(url,
            ([FromBody] TRequest message, HttpContext context) => invoker.Value.InvokeAsync<TResponse>(message!,
                MessageBus.Build(runtime, context.TraceIdentifier), context.RequestAborted));
    }

    /// <summary>
    /// Use the request body of type TRequest to immediately invoke the incoming command with Wolverine and return
    /// the response TResponse back to the caller
    /// </summary>
    /// <param name="endpoints"></param>
    /// <param name="url"></param>
    /// <typeparam name="TRequest"></typeparam>
    /// <typeparam name="TResponse"></typeparam>
    /// <returns></returns>
    public static RouteHandlerBuilder MapDeleteToWolverine<TRequest, TResponse>(this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string url)
    {
        var runtime = GetWolverineRuntime(endpoints);
        var invoker = new Lazy<IMessageInvoker>(() => runtime.FindInvoker(typeof(TRequest)));
        return endpoints.MapDelete(url,
            ([FromBody] TRequest message, HttpContext context) => invoker.Value.InvokeAsync<TResponse>(message!,
                MessageBus.Build(runtime, context.TraceIdentifier), context.RequestAborted));
    }

    /// <summary>
    /// Add the necessary IoC service registrations for Wolverine.HTTP
    /// </summary>
    /// <param name="services"></param>
    /// <returns></returns>
    public static IServiceCollection AddWolverineHttp(this IServiceCollection services)
    {
        services.AddType(typeof(IApiDescriptionProvider), typeof(WolverineApiDescriptionProvider),
            ServiceLifetime.Singleton);
        // GH-5042: resolve ASP.NET Core's JsonOptions from the start. Only MapWolverineEndpoints() used to,
        // so pre-generated HttpHandlers mapped directly -- a library mapping its own endpoints into somebody
        // else's application -- wrote with a bare JsonSerializerOptions: PascalCase, numeric enums
        services.AddSingleton(serviceProvider => new WolverineHttpOptions
        {
            JsonSerializerOptions = aspNetCoreJsonOptions(serviceProvider)
        });

        // GH-6565. The ProblemDetails shapes Wolverine.Http writes, for an application whose JSON options carry only
        // its own source generated context (Native AOT). Post-configured onto the END of the chain, so the
        // application's resolvers still answer first
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<JsonOptions>, WolverineHttpJsonOptionsSetup>());
        // NewtonsoftHttpSerialization moved to the WolverineFx.Http.Newtonsoft
        // companion package in 6.0. The package's AddWolverineHttpNewtonsoft()
        // service-collection extension registers the singleton on demand; only
        // apps that call UseNewtonsoftJsonForSerialization() pay for it now.
        services.AddSingleton<HttpTransportExecutor>();

        // GH-4742. What [DeduplicatedWithResponse] endpoints claim and record through.
        services.AddSingleton<DeduplicatedResponses>();

        // GH-3690 — the HTTP transport's send side needs an IWolverineHttpTransportClient and an
        // IHttpClientFactory. Every application had to register both by hand, and the samples that got it
        // wrong failed at runtime rather than at startup. Register them here: TryAdd so an application
        // that supplies its own implementation (e.g. the CloudEvents variant) still wins, and a named
        // client of the transport's own so envelope traffic is configurable in one place instead of
        // inheriting the application's default HttpClient settings.
        services.AddHttpClient(HttpTransport.HttpClientName);
        services.TryAddScoped<IWolverineHttpTransportClient, WolverineHttpTransportClient>();

        services.AddSingleton(typeof(IProblemDetailSource<>), typeof(ProblemDetailSource<>));
        services.AddSingleton<MatcherPolicy, ContentTypeEndpointSelectorPolicy>();

        services.AddSingleton<ICapabilityDescriptor, HttpCapabilityDescriptor>();

#if NET11_0_OR_GREATER
        // GH-6113. ASP.NET Core 11's OpenAPI generator describes every response of an endpoint with a nullable
        // return as oneOf [null, T], but Wolverine answers a null resource with an empty 404/204 and never writes
        // that null. ConfigureAll reaches every named document from AddOpenApi(name), and costs nothing in an
        // application that never calls AddOpenApi().
        //
        // GH-6293. An OpenAPI 3.2 document describes the items of a [StreamResponse] with itemSchema. The transformer
        // holds the options it is added to, so it reads the document's final OpenApiVersion however that is set.
        services.ConfigureAll<Microsoft.AspNetCore.OpenApi.OpenApiOptions>(options =>
        {
            options.AddOperationTransformer(new Wolverine.Http.Metadata.NullResourceResponseTransformer());
            options.AddOperationTransformer(new Wolverine.Http.Metadata.StreamedResponseItemSchemaTransformer(options));

            // GH-6406. Several union cases on one status code are described as oneOf
            options.AddOperationTransformer(new Wolverine.Http.Metadata.UnionSharedStatusResponseTransformer(options));

            // GH-6284. The 202 of an AcceptedOperation links to its generated status endpoint
            options.AddOperationTransformer(new Wolverine.Http.Metadata.OperationStatusLinkTransformer());

            // GH-6575. The 202 of a request deferred to a durable message carries a Location header
            options.AddOperationTransformer(new Wolverine.Http.Metadata.DeferredToMessageLocationTransformer());
        });
#endif

        // Issue #84 — surface the Wolverine HTTP graph as an
        // IHttpGraphUsageSource so ServiceCapabilities.HttpGraphs picks
        // it up at the same point as event-stores / document-stores /
        // db-contexts. The corresponding HttpCapabilityDescriptor stays
        // registered for back-compat with monitoring agents that haven't
        // shipped the richer reader yet.
        services.AddSingleton<IHttpGraphUsageSource, HttpGraphUsageSource>();

        // GH-3988 — the Wolverine.HTTP-derived Event Model source. GH-4152: appended rather than inserted
        // at the front, now that the source declares EventModelProvenance.Derived and precedence is on the
        // ladder instead of registration order.
        if (services.All(x => x.ImplementationType != typeof(HttpEventModelSource)))
        {
            services.AddSingleton<IEventModelDefinitionSource, HttpEventModelSource>();
        }

        // Registered unconditionally — harmless when no versioned endpoint uses it.
        services.AddSingleton<ApiVersionHeaderWriter>(sp =>
        {
            var httpOptions = sp.GetRequiredService<WolverineHttpOptions>();
            var versioningOptions = httpOptions.ApiVersioning ?? new WolverineApiVersioningOptions();
            return new ApiVersionHeaderWriter(versioningOptions);
        });

        services.ConfigureWolverine(opts =>
        {
            opts.CodeGeneration.Sources.Add(new NullableHttpContextSource());
        });

        return services;
    }

    /// <summary>
    ///     Discover and add Wolverine HTTP endpoints to your ASP.Net Core system
    /// </summary>
    /// <param name="endpoints"></param>
    /// <param name="configure"></param>
    /// <exception cref="WolverineRequiredException"></exception>
    public static void MapWolverineEndpoints(this IEndpointRouteBuilder endpoints,
        Action<WolverineHttpOptions>? configure = null)
    {
        var runtime = GetWolverineRuntime(endpoints);

        runtime.WarnIfAnyAsyncExtensions();

        var serviceProvider = endpoints.ServiceProvider;
        var options = serviceProvider.GetService<WolverineHttpOptions>();
        if (options == null)
        {
            throw new InvalidWolverineHttpConfigurationException($"Required usage of IServiceCollection.{nameof(AddWolverineHttp)}() is necessary for Wolverine.HTTP to function correctly");
        }

        // This let's Wolverine weave in middleware that might return ProblemDetails
        runtime.Options.CodeGeneration.AddContinuationStrategy<ProblemDetailsContinuationPolicy>();

        // This let's Wolverine weave in middleware that might return IResult
        runtime.Options.CodeGeneration.AddContinuationStrategy<ResultContinuationPolicy>();

        // Making sure this exists
        options.TenantIdDetection.Services = serviceProvider; // Hokey, but let this go
        options.Endpoints = new HttpGraph(runtime.Options, serviceProvider.GetRequiredService<IServiceContainer>());

        // Held rather than read now: endpoints mapped *after* this call still land in the same live
        // DataSources collection, and an ApiExplorer read is the only thing that needs them. See GH-3421.
        options.RouteBuilder = endpoints;

        configure?.Invoke(options);

        // GH-5195: after the user's configuration, so RestoreV6Defaults() and explicit settings are both seen
        options.ResolveVersionDefaults(runtime.Options.V6DefaultsRestored);

        // GH-5520: the 7.0 defaults that belong to other Wolverine.Http packages, such as FluentValidation
        foreach (var versionDefaults in serviceProvider.GetServices<IHttpVersionDefaults>())
        {
            versionDefaults.Apply(options, runtime.Options, serviceProvider);
        }

        options.Policies.Add(new ProblemDetailsFromMiddleware());

        // If ApiVersioning is enabled, append a finalization policy that re-positions the header
        // writer to index 0 of every relevant chain after every user-supplied policy has run.
        // FluentValidation / DataAnnotations / RequestId / TenantId middleware all also insert at
        // index 0; the writer must outrank them so its OnStarting callback registers before any
        // short-circuit return. See ApiVersionHeaderFinalizationPolicy.
        var versioningPolicy = options.Policies.OfType<ApiVersioning.ApiVersioningPolicy>().FirstOrDefault();
        if (versioningPolicy is not null)
        {
            options.Policies.Add(new ApiVersioning.ApiVersionHeaderFinalizationPolicy(versioningPolicy.ChainsRequiringHeaderEmission));
        }
        
        if (DynamicCodeBuilder.WithinCodegenCommand)
        {
            options.WarmUpRoutes = RouteWarmup.Lazy;
        }

        options.JsonSerializerOptions = aspNetCoreJsonOptions(serviceProvider);

        options.Endpoints.AutoAntiforgeryOnFormEndpoints = options._autoAntiforgeryOnFormEndpoints;
        options.Endpoints.RequireAntiforgeryOnAll = options._requireAntiforgeryOnAll;
        options.Endpoints.RejectUnparseableQueryValues = options.RejectUnparseableQueryValues;
        options.Endpoints.RejectUnparseableHeaderValues = options.RejectUnparseableHeaderValues;
        options.Endpoints.ParseDateOnlyAsIsoOnly = options.ParseDateOnlyAsIsoOnly;
        options.Endpoints.RejectNullRequestBodies = options.RejectNullRequestBodies;
        options.Endpoints.InvalidRequestBodyStatusCode = options.InvalidRequestBodyStatusCode;
        options.Endpoints.MissingResourceBody = options.MissingResourceBody;
        options.Endpoints.UseBindAsyncForParameters = options.UseBindAsyncForParameters;
        options.Endpoints.NegotiateMediaTypes = options.NegotiateMediaTypes;
        options.Endpoints.ApplyCorrelationIdHeaderToAllEndpoints = options.ApplyCorrelationIdHeaderToAllEndpoints;
        options.Endpoints.UserNameClaimType = options.UserNameClaimType;
        options.Endpoints.OpenApiNaming = options.OpenApiNaming;
        options.Endpoints.UnionSharedStatusCodesRefusedBy = Resources.OpenApiGeneratorDetection.WithoutUnionOneOf(serviceProvider, options.UnionOneOfFiltersRegistered);
        options.Endpoints.DiscoverEndpoints(options);

        // GH-6419. In TypeLoadMode.Static, the pre-built endpoint types are asserted (and the handlers built) when
        // Wolverine starts, not here: this runs before RunJasperFxCommands() has chosen a command, and help,
        // describe-routing, openapi and the other commands that never serve a request do not need them
        runtime.AssertPreBuiltTypesOnStartup(options.Endpoints.AssertPreBuiltTypesAndBuildHandlers);

        // GH-6483. Once Wolverine knows the message handlers, say which status endpoints cannot outlive their operation
        var endpointGraph = options.Endpoints;
        runtime.RunOnStartupAfterHandlersAreCompiled(() =>
            endpointGraph.WarnAboutOperationStatusThatCannotOutliveCompletion(
                serviceProvider.GetRequiredService<ILogger<HttpGraph>>()));

        // GH-6575. A deferral to a message needs the message's handler and a durable local queue, known once routing is
        runtime.RunOnStartupAfterRoutingIsKnown(() => endpointGraph.AssertErrorPolicyContinuations(runtime));
        // GH-6566. In Static mode with reflection-based System.Text.Json off, every type the endpoints read and write
        // as JSON is part of Wolverine's startup check. Asked of the options the endpoints really use, resolved then,
        // so every resolver added to them by then counts
        var jsonOptions = options.JsonSerializerOptions;
        runtime.AddJsonTypeInfoRequirements(assertion =>
            endpointGraph.AddJsonTypeInfoRequirements(assertion, jsonOptions.Value));

        runtime.Options.Parts.Add(options.Endpoints);

        serviceProvider.GetRequiredService<WolverineSupplementalCodeFiles>().Collections.Add(options.Endpoints);

        endpoints.DataSources.Add(options.Endpoints);

        // Make the whole route table — Wolverine's endpoints and everybody else's — visible to an
        // ApiExplorer read taken before the host starts. Done here, on the thread composing the
        // application, because ASP.NET Core enumerates the collection this writes without
        // synchronization while the host is starting. See HostEndpointDataSources, GH-3421 and GH-4500.
        options.HostEndpointsPublished =
            HostEndpointDataSources.IsRoot(endpoints) && HostEndpointDataSources.TryPublish(endpoints);
    }

    private static Lazy<JsonSerializerOptions> aspNetCoreJsonOptions(IServiceProvider serviceProvider)
    {
        return new Lazy<JsonSerializerOptions>(() =>
            serviceProvider.GetService<IOptions<JsonOptions>>()?.Value?.SerializerOptions ?? new JsonSerializerOptions());
    }

    internal static WolverineRuntime GetWolverineRuntime(IEndpointRouteBuilder endpoints)
    {
        WolverineRuntime runtime;

        try
        {
            runtime = (WolverineRuntime)endpoints.ServiceProvider.GetRequiredService<IWolverineRuntime>();
        }
        catch (Exception e)
        {
            throw new WolverineRequiredException(e);
        }

        return runtime;
    }
}