using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;
using JasperFx.CodeGeneration.Frames;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Core.TypeScanning;
using Microsoft.AspNetCore.Builder;
using Wolverine.Http.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Wolverine.Configuration;
using Wolverine.Http.ApiVersioning;
using Wolverine.Http.CodeGen;
using Wolverine.Http.Policies;
using Wolverine.Http.Resources;
using Wolverine.Http.Runtime;
using Wolverine.Http.Runtime.MultiTenancy;
using Wolverine.Http.Validation.Internals;
using Wolverine.Middleware;

using Wolverine.Persistence;

namespace Wolverine.Http;

public enum JsonUsage
{
    SystemTextJson,
    NewtonsoftJson
}

public interface ITenantDetectionPolicies
{
    /// <summary>
    /// Try to detect the tenant id from the named route argument
    /// </summary>
    /// <param name="routeArgumentName"></param>
    void IsRouteArgumentNamed(string routeArgumentName);

    /// <summary>
    /// Try to detect the tenant id from an expected query string value
    /// </summary>
    /// <param name="key"></param>
    void IsQueryStringValue(string key);

    /// <summary>
    /// Try to detect the tenant id from a request header
    /// if it exists
    /// </summary>
    /// <param name="headerKey"></param>
    void IsRequestHeaderValue(string headerKey);

    /// <summary>
    /// Try to detect the tenant id from the ClaimsPrincipal for the
    /// current request
    /// </summary>
    /// <param name="claimType"></param>
    void IsClaimTypeNamed(string claimType);


    /// <summary>
    /// Simplistic tenant id detection that uses the sub domain name of the current
    /// request location as the tenant id
    /// </summary>
    void IsSubDomainName();

    /// <summary>
    /// Assert that the tenant id was successfully detected, and if no tenant id
    /// is found, return a ProblemDetails with a 400 status code
    /// </summary>
    void AssertExists();

    /// <summary>
    /// Register a custom tenant detection strategy. Be aware though, this object
    /// will be resolved from your application container, but will be done as with Singleton
    /// scoping.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    void DetectWith<T>() where T : ITenantDetection;


    /// <summary>
    /// Register a custom tenant detection strategy
    /// </summary>
    /// <param name="detection"></param>
    void DetectWith(ITenantDetection detection);

    /// <summary>
    /// If no tenant id is detected, this value should be used for the Tenant Id
    /// </summary>
    /// <param name="defaultTenantId"></param>
    void DefaultIs(string defaultTenantId);
}

public enum RouteWarmup
{
    /// <summary>
    /// Let Wolverine "warm up" the route on its first usage. This is the default.
    /// </summary>
    Lazy,
    
    /// <summary>
    /// If there is a chance of near simultaneous requests on application startup, use
    /// this option to eagerly warm up all routes as part of application startup. This
    /// slows down the "cold start", but eliminates possible concurrency issues on startup
    /// </summary>
    Eager
}

public enum ServiceProviderSource
{
    /// <summary>
    /// The default Wolverine behavior that uses an isolated and scoped IServiceProvider
    /// within the generated code whenever it is necessary to use service location
    /// </summary>
    IsolatedAndScoped,
    
    /// <summary>
    /// Utilize the IServiceProvider scoped to HttpContext.RequestServices when it is necessary to
    /// use service location within HTTP endpoints. Use this option to shared scoped services with
    /// AspNetCore middleware.
    ///
    /// Use with caution, as this can make your system harder to reason about -- even though this kind of
    /// state smuggling through scoped IoC containers between middleware and controllers is unfortunately
    /// common within AspNetCore
    /// </summary>
    FromHttpContextRequestServices
}

/// <summary>
///     Governs the status code written when an HTTP endpoint's resource -- the response body -- turns out to be
///     null. This is strictly about the body an endpoint returns; the behavior when a required entity cannot be
///     loaded is controlled separately by <see cref="Wolverine.Persistence.OnMissing" />.
/// </summary>
public enum OnMissingResponseBody
{
    /// <summary>
    ///     The default. A null response body is written as an empty 404, treating "there is nothing to return" as
    ///     "there is nothing here."
    /// </summary>
    NotFound404,

    /// <summary>
    ///     A null response body is written as an empty 204, denoting "the Url is correct, but there is no body."
    ///     Applied globally this only affects GET and QUERY endpoints, where an empty answer is a benign outcome
    ///     rather than a failed command. Override per endpoint with <see cref="NotFoundIfMissingAttribute" />.
    /// </summary>
    NoContent204
}

public class WolverineHttpOptions : Wolverine.ErrorHandling.IWithFailurePolicies
{
    /// <summary>
    ///     GH-6575. The error policies for every Wolverine.Http endpoint, declared with the same
    ///     <c>OnException&lt;T&gt;()</c> grammar as message handlers: <c>opts.OnException&lt;T&gt;().RetryTimes(3)</c>
    ///     inside <c>MapWolverineEndpoints()</c>. They take precedence over the application-wide
    ///     <c>opts.Policies.OnException()</c> rules, and an endpoint's own rules take precedence over them. Only the actions
    ///     with a meaning for a request are allowed here: retries, <c>[MaximumAttempts]</c>, <c>Discard()</c> (let the
    ///     exception propagate) and the HTTP responses such as <c>RespondWithProblemDetails()</c>. Anything else is refused
    ///     at startup, and so is <c>DeferToMessage()</c>, which belongs on the endpoints whose requests are messages.
    /// </summary>
    public Wolverine.ErrorHandling.FailureRuleCollection Failures { get; } = new();

    /// <summary>
    ///     GH-6575. The default for the total time one request may spend on error policy retries, its attempts and
    ///     cooldowns together. A cooldown that would run past it ends the retries early and the next action, if there is
    ///     one, runs. Retries also stop as soon as the client aborts the request. 2 seconds by default; an endpoint can
    ///     override it with <see cref="HttpChain.RetryBudget" />.
    /// </summary>
    public TimeSpan RetryBudget { get; set; } = DefaultRetryBudget;

    /// <summary>
    ///     GH-6575. The default <see cref="RetryBudget" />: 2 seconds
    /// </summary>
    public static readonly TimeSpan DefaultRetryBudget = TimeSpan.FromSeconds(2);

    /// <summary>
    ///     GH-6575. Do the application-wide <c>opts.Policies.OnException()</c> rules apply to HTTP endpoints too, after
    ///     the HTTP ones? True by default, false after <c>WolverineOptions.RestoreV6Defaults()</c>, as 6.x never applied
    ///     them to an endpoint; an explicit setting wins over both. Only their retries and HTTP responses take effect
    ///     for a request; their message-only actions are passed over.
    /// </summary>
    public bool ApplyGlobalErrorPolicies
    {
        get => _applyGlobalErrorPolicies ?? true;
        set => _applyGlobalErrorPolicies = value;
    }

    // null = the 7.2 default decides, settled by ResolveVersionDefaults()
    private bool? _applyGlobalErrorPolicies;

    public WolverineHttpOptions()
    {
        Policies.Add(new HttpAwarePolicy());
        Policies.Add(new RequestIdPolicy());
        Policies.Add(new RequiredEntityPolicy());
        Policies.Add(new HttpChainResponseCacheHeaderPolicy());
        Policies.Add(new TagHttpHandlerPolicy());

        Policies.Add(TenantIdDetection);
    }

    /// <summary>
    /// Use to control how Wolverine.HTTP resolves the scoped IServiceProvider during
    /// HTTP requests. The default is to use an isolated IServiceProvider within the Wolverine execution, but
    /// you can opt to instead use HttpContext.RequestServices to share scope with AspNetCore middleware and
    /// who knows what else
    /// </summary>
    public ServiceProviderSource ServiceProviderSource { get; set; } = ServiceProviderSource.IsolatedAndScoped;
    
    /// <summary>
    ///     The status code returned when an endpoint's logical deduplication id has already been claimed
    ///     and the endpoint itself did not state a preference. Defaults to 409 Conflict.
    ///
    ///     <para>
    ///     This is the application-wide default only. <c>[Deduplicated(DuplicateStatusCode = ...)]</c> on
    ///     an individual endpoint always wins, including when it asks for the same 409 this defaults to.
    ///     A 2xx value produces a bare status with no body, on the reasoning that a problem document
    ///     describing a response the application has declared benign would be actively wrong; anything
    ///     else is written as a <c>ProblemDetails</c> document so the caller gets a machine-readable
    ///     reason.
    ///     </para>
    /// </summary>
    public int DefaultDuplicateStatusCode { get; set; } = DeduplicationRequirement.DefaultDuplicateStatusCode;

    /// <summary>
    ///     The application-wide default for <c>[DeduplicatedWithResponse(ClaimInTransaction = ...)]</c> on endpoints
    ///     that do not set it themselves. Defaults to false: the claim is taken up front and the response recorded
    ///     after the commit (claim-and-release).
    ///
    ///     <para>
    ///     Set to true to have every <c>[DeduplicatedWithResponse]</c> endpoint that can write its claim inside its own
    ///     transaction do so, which today means an endpoint committing through a Marten session. An endpoint that sets
    ///     <c>ClaimInTransaction</c> on its attribute always wins, including when it sets false. Endpoints that cannot
    ///     take the transactional path keep claim-and-release; unlike an explicit opt-in, that is logged at debug
    ///     level rather than as a warning, since a global default is expected to miss some endpoints.
    ///     </para>
    ///
    ///     <para>
    ///     It changes what a concurrent repeat does: rather than 409, it runs too, and is answered from the first
    ///     request's claim when its own commit fails, so work outside the transaction runs for both. See GH-5160.
    ///     </para>
    /// </summary>
    public bool DefaultClaimInTransaction { get; set; }

    /// <summary>
    ///     Fail, rather than log, when a <c>[DeduplicatedWithResponse]</c> endpoint that should claim inside its
    ///     transaction cannot, and would otherwise keep claim-and-release. Defaults to false.
    ///
    ///     <para>
    ///     This covers endpoints that set <c>ClaimInTransaction = true</c> themselves and endpoints that inherit
    ///     <see cref="DefaultClaimInTransaction" />. An endpoint that never asked for the transactional path is not
    ///     affected.
    ///     </para>
    ///
    ///     <para>
    ///     The <see cref="InvalidOperationException" /> is thrown when the endpoint's code is generated: in
    ///     <c>MapWolverineEndpoints</c> when <see cref="WarmUpRoutes" /> is <see cref="RouteWarmup.Eager" />, and
    ///     otherwise on the first request to that route. Pre-generated code (<c>TypeLoadMode.Static</c>, or
    ///     <c>TypeLoadMode.Auto</c> once the generated code exists) is not generated at runtime, so nothing throws
    ///     there. Run <c>codegen write</c> with this option on to check it.
    ///     </para>
    /// </summary>
    public bool ThrowWhenClaimInTransactionFallsBack { get; set; }

    /// <summary>
    ///     Mark a response that <c>[DeduplicatedWithResponse]</c> replays with the
    ///     <see cref="DeduplicatedReplayHeaderName" /> header, set to <c>true</c>. Defaults to true.
    ///
    ///     <para>
    ///     A replay's status, <c>Location</c> and body are otherwise the first response's, so this is how a client
    ///     tells them apart. The first response, and the 409 and 422 refusals, are never marked.
    ///     </para>
    /// </summary>
    public bool MarkDeduplicatedReplays { get; set; } = true;

    /// <summary>
    ///     The header <see cref="MarkDeduplicatedReplays" /> sets on a replayed response. Defaults to
    ///     <see cref="DeduplicatedWithResponseRequirement.DefaultReplayHeaderName" />. Set
    ///     <see cref="MarkDeduplicatedReplays" /> to false, not this to null, to send no header.
    /// </summary>
    public string DeduplicatedReplayHeaderName
    {
        get => _deduplicatedReplayHeaderName;
        set => _deduplicatedReplayHeaderName = string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException(
                $"Name the header, or set {nameof(MarkDeduplicatedReplays)} = false to send none", nameof(value))
            : value;
    }

    private string _deduplicatedReplayHeaderName = DeduplicatedWithResponseRequirement.DefaultReplayHeaderName;

    /// <summary>
    ///     GH-5617. Apply <c>[DeduplicatedWithResponse]</c> to every endpoint <paramref name="filter" /> matches, by
    ///     default every POST endpoint, instead of putting the attribute on each one.
    ///     <para>
    ///         An endpoint with its own <c>[DeduplicatedWithResponse]</c> keeps every setting it makes, and takes only
    ///         the ones it leaves unset from here: <c>[DeduplicatedWithResponse(StoreBody = false)]</c> takes the scope,
    ///         key and window from this call. An endpoint the attribute would refuse, such as one that returns no
    ///         resource, one with <c>[Deduplicated]</c>, or one whose response is not written as JSON, is skipped
    ///         instead of failing startup. Mark an endpoint, or its class, with
    ///         <see cref="DisableDeduplicatedWithResponseAttribute" /> to leave it out.
    ///     </para>
    ///     <para>
    ///         When more than one call matches an endpoint, the first one called fills in its settings.
    ///     </para>
    /// </summary>
    /// <param name="scope">
    ///     Who a key belongs to, as on the attribute. Required: a stored response is replayed to anyone presenting the
    ///     same key and request.
    /// </param>
    /// <param name="filter">Which endpoints to cover. Defaults to the POST endpoints.</param>
    /// <param name="configure">The rest of the attribute's settings: the key, Required, Window, StoreBody and so on.</param>
    public void DeduplicateWithResponse(DeduplicationScope scope, Func<HttpChain, bool>? filter = null,
        Action<DeduplicatedWithResponseDefaults>? configure = null)
    {
        if (scope == DeduplicationScope.None)
        {
            throw new ArgumentOutOfRangeException(nameof(scope),
                "A stored response is replayed to anyone who presents the same key and request. Use DeduplicationScope.User, or Tenant | User. See GH-5617");
        }

        var defaults = new DeduplicatedWithResponseDefaults();
        configure?.Invoke(defaults);

        if (defaults.Window <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(configure),
                $"{nameof(DeduplicatedWithResponseDefaults.Window)} must be positive, or null for the host-wide window. See GH-5617");
        }

        Policies.Add(new DeduplicateWithResponsePolicy(filter ?? DeduplicateWithResponsePolicy.IsPost,
            defaults.ToRequirement(scope)));
    }

    /// <summary>
    ///     Apply DataAnnotations Validation middleware to all Wolverine HTTP endpoints
    /// </summary>
    /// <param name="httpOptions"></param>
    public void UseDataAnnotationsValidationProblemDetailMiddleware()
    {
        AddPolicy<HttpChainDataAnnotationsValidationPolicy>();
    }

    internal WolverineApiVersioningOptions? ApiVersioning { get; private set; }

    /// <summary>
    /// Enable native API versioning support. On the first call, creates the
    /// <see cref="WolverineApiVersioningOptions"/> instance and registers an
    /// <c>ApiVersioningPolicy</c> that applies versioning semantics at bootstrap time.
    /// Subsequent calls accumulate configuration onto the same options instance without
    /// registering a second policy.
    /// </summary>
    /// <param name="configure">An action to configure the <see cref="WolverineApiVersioningOptions"/>.</param>
    public void UseApiVersioning(Action<WolverineApiVersioningOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (ApiVersioning is null)
        {
            ApiVersioning = new WolverineApiVersioningOptions();
            Policies.Add(new ApiVersioningPolicy(ApiVersioning));
        }
        configure(ApiVersioning);
    }
    
    public async ValueTask<string?> TryDetectTenantId(HttpContext httpContext)
    {
        foreach (var strategy in TenantIdDetection.Strategies)
        {
            var tenantId = await strategy.DetectTenant(httpContext);
            if (tenantId.IsNotEmpty()) return tenantId;
        }

        return null;
    }
    
    public string? TryDetectTenantIdSynchronously(HttpContext httpContext)
    {
        return TenantIdDetection
            .Strategies
            .OfType<ISynchronousTenantDetection>()
            .Select(strategy => strategy.DetectTenantSynchronously(httpContext))
            .FirstOrDefault(tenantId => tenantId.IsNotEmpty());
    }

    /// <summary>
    ///     When true, the request's <c>X-Correlation-ID</c> header becomes the correlation id of <b>every</b>
    ///     Wolverine.HTTP endpoint, applied where the endpoint's message context is created -- before any Marten,
    ///     Polecat or Fisher session is opened from it -- so the events the endpoint appends record it too.
    ///     <para>
    ///     When false, the header is applied by <c>RequestIdMiddleware</c>, and only to an endpoint that uses
    ///     <c>IMessageBus</c> or <c>IMessageContext</c>. The messages such an endpoint sends carry it, but its event
    ///     store session is opened before that middleware runs, and an endpoint that only uses a session never gets
    ///     the middleware at all, so the events record an Activity id or a new Guid instead of the request's.
    ///     </para>
    ///     <para>
    ///     With this on, a caller's correlation id reaches the events an endpoint appends, so a test (or an
    ///     operator) can find what a request caused by its correlation id. See GH-4939.
    ///     </para>
    ///     <para>
    ///     <b>On by default from Wolverine 7.0</b> (GH-5195). Set it to false, or call
    ///     <c>WolverineOptions.RestoreV6Defaults()</c>, for the 6.x behaviour; an explicit setting wins over both.
    ///     </para>
    /// </summary>
    public bool ApplyCorrelationIdHeaderToAllEndpoints
    {
        get => _applyCorrelationIdHeaderToAllEndpoints ?? true;
        set => _applyCorrelationIdHeaderToAllEndpoints = value;
    }

    private bool? _applyCorrelationIdHeaderToAllEndpoints;

    /// <summary>
    ///     GH-6291. How endpoints are named in the OpenAPI document: the <c>operationId</c>, the <c>summary</c> and
    ///     <c>description</c> of an endpoint that gives none, and the default tag. <b><see cref="OpenApiNamingStyle.HandlerNames" />
    ///     by default from Wolverine 7.0</b>: the <c>operationId</c> comes from the endpoint method (<c>Search</c>, or
    ///     <c>PlaceOrderEndpoint_Post</c> where the method name alone is a verb or is not unique), there is no summary or
    ///     description unless the endpoint supplies one, and the tag is the endpoint class name. Set it to
    ///     <see cref="OpenApiNamingStyle.GeneratedFileNames" />, or call <c>WolverineOptions.RestoreV6Defaults()</c>, for
    ///     the 6.x names, where all three are the generated code file name (<c>POST_orders</c>) and the tag is the class's
    ///     full name; an explicit setting wins over both.
    ///     <para>
    ///     Either way a name the endpoint chooses wins: <c>OperationId</c> on the route attribute, <c>WithName()</c>,
    ///     <c>[EndpointName]</c>, <c>[EndpointSummary]</c>, <c>[EndpointDescription]</c> and <c>[Tags]</c>. Only the OpenAPI
    ///     document changes; the endpoint name <c>LinkGenerator</c> looks endpoints up by is the generated code file name
    ///     in both styles, as it was in 6.x.
    ///     </para>
    /// </summary>
    public OpenApiNamingStyle OpenApiNaming
    {
        get => _openApiNaming ?? OpenApiNamingStyle.HandlerNames;
        set => _openApiNaming = value;
    }

    private OpenApiNamingStyle? _openApiNaming;

    /// <summary>
    /// Potentially control how the Wolverine HTTP routes are "warmed up" at runtime
    /// to alleviate concurrent access problems
    /// </summary>
    public RouteWarmup WarmUpRoutes { get; set; } = RouteWarmup.Lazy;

    /// <summary>
    /// When true, a query string value that is <b>present</b> but cannot be parsed to the expected
    /// endpoint parameter type (enum, int, Guid, etc.) short-circuits the request with a
    /// 400 Bad Request and a ProblemDetails body naming the offending query string parameter.
    /// This matches the behavior of ASP.NET Core minimal API parameter binding. A <b>missing</b>
    /// query string value still binds the parameter's default / property initializer value in
    /// either mode. Applies to query string binding for endpoint method arguments and for
    /// [AsParameters] members bound from the query string, including collection parameters
    /// (arrays, List&lt;T&gt;, IEnumerable&lt;T&gt;, etc.) where a single unparseable element rejects the
    /// entire binding. <b>True by default from Wolverine 7.0</b> (GH-5195); it was opt-in throughout 6.x. Set it
    /// to false, or call <c>WolverineOptions.RestoreV6Defaults()</c>, for the old lenient behavior, where the
    /// parameter binds its default value and the request proceeds; an explicit setting wins over both.
    /// See https://github.com/JasperFx/wolverine/issues/3372 and https://github.com/JasperFx/wolverine/issues/3398
    /// </summary>
    public bool RejectUnparseableQueryValues
    {
        get => _rejectUnparseableQueryValues ?? true;
        set => _rejectUnparseableQueryValues = value;
    }

    private bool? _rejectUnparseableQueryValues;

    /// <summary>
    /// When true, a <c>[FromHeader]</c> value that is <b>present</b> but cannot be parsed to the expected
    /// parameter type (int, Guid, enum, etc.) short-circuits the request with a 400 Bad Request and a
    /// ProblemDetails body naming the offending header, as ASP.NET Core minimal APIs do. That includes a
    /// header sent more than once, whose values bind as one comma-joined string such as <c>"1,2"</c>.
    /// A <b>missing</b> header still binds the parameter's default value in either mode, and string headers
    /// are never rejected. Applies to header binding for endpoint and middleware method arguments and for
    /// [AsParameters] members. <b>True by default from Wolverine 7.0</b> (GH-5520), matching
    /// <see cref="RejectUnparseableQueryValues"/>; it was opt-in throughout 6.x. Set it to false, or call
    /// <c>WolverineOptions.RestoreV6Defaults()</c>, for the old lenient behavior, where an unparseable header
    /// silently binds the parameter's default; an explicit setting wins over both.
    /// </summary>
    public bool RejectUnparseableHeaderValues
    {
        get => _rejectUnparseableHeaderValues ?? true;
        set => _rejectUnparseableHeaderValues = value;
    }

    private bool? _rejectUnparseableHeaderValues;

    /// <summary>
    /// GH-6861. When true, a <see cref="DateOnly"/> value bound from a route, the query string, a header or a form
    /// (a <c>DateOnly</c>, a <c>DateOnly?</c>, an array or list of them, or a single-value wrapper such as
    /// <c>record struct BookingDay(DateOnly Value)</c>) is read as ISO 8601 <c>yyyy-MM-dd</c> with the invariant
    /// culture and in no other format. Anything else is treated exactly as any value that cannot be parsed: a 400
    /// ProblemDetails for a query string or header value under <see cref="RejectUnparseableQueryValues"/> and
    /// <see cref="RejectUnparseableHeaderValues"/>, a 404 for a route value, and the parameter's default for a form
    /// value. <b>False by default</b>, where a <c>DateOnly</c> parses with <c>DateOnly.TryParse()</c> and the
    /// invariant culture, which also accepts forms such as <c>12/01/2026</c> (December 1st) and <c>Dec 1 2026</c>.
    /// </summary>
    public bool ParseDateOnlyAsIsoOnly { get; set; }

    /// <summary>
    /// When true, a request body sent as JSON <c>null</c> for a non-nullable body parameter, or a non-nullable
    /// <c>[FromBody]</c> member of an <c>[AsParameters]</c> type, answers with a ProblemDetails of
    /// <see cref="InvalidRequestBodyStatusCode"/> (422 from 7.2, GH-6619), the same answer an empty body gets, as
    /// ASP.NET Core minimal APIs and MVC refuse it. A nullable body is optional and binds null in
    /// either mode, and so does a body declared where nullable reference types are disabled, which says nothing
    /// about whether it may be null. <b>True by default from Wolverine 7.0</b> (GH-5976). Set it to false, or call
    /// <c>WolverineOptions.RestoreV6Defaults()</c>, for the 6.x behavior, where the endpoint runs with a null
    /// body; an explicit setting wins over both.
    /// </summary>
    public bool RejectNullRequestBodies
    {
        get => _rejectNullRequestBodies ?? true;
        set => _rejectNullRequestBodies = value;
    }

    private bool? _rejectNullRequestBodies;

    /// <summary>
    /// GH-6619. The status a JSON request body that cannot be read is answered with, as a ProblemDetails: a malformed,
    /// empty or wrong-typed body, and a JSON <c>null</c> for a body that is required (see
    /// <see cref="RejectNullRequestBodies"/>). <b>422 Unprocessable Entity by default from Wolverine 7.2</b>, and the
    /// OpenAPI document of every endpoint that reads a JSON body describes it. It was 400 before 7.2; set it to 400,
    /// or call <c>WolverineOptions.RestoreV6Defaults()</c>, for that, and an explicit setting wins over both.
    /// Query string, header and route values that cannot be parsed are still a 400, and so is a request body the
    /// server itself refused (a malformed chunk, say), which keeps the status the server gave it.
    /// </summary>
    public int InvalidRequestBodyStatusCode
    {
        get => _invalidRequestBodyStatusCode ?? StatusCodes.Status422UnprocessableEntity;
        set => _invalidRequestBodyStatusCode = value;
    }

    private int? _invalidRequestBodyStatusCode;

    /// <summary>
    /// The claim type whose value is relayed as the user name when <c>WolverineOptions.EnableRelayOfUserName</c>
    /// is on (GH-5520). When null, the default, the user name is <c>ClaimsPrincipal.Identity.Name</c>, which is
    /// whatever claim the authentication handler maps to the name. Set it when that is null, for example
    /// <c>"sub"</c> for an Auth0 access token, which carries no name claim. When the principal has no claim of
    /// this type, no user name is relayed.
    /// </summary>
    public string? UserNameClaimType { get; set; }

    /// <summary>
    ///     The application wide default for what status code is written when an endpoint's response body is null.
    ///     The built in default is <see cref="OnMissingResponseBody.NotFound404" />. Setting this to
    ///     <see cref="OnMissingResponseBody.NoContent204" /> only affects GET and QUERY endpoints -- a null body
    ///     on any other HTTP method continues to be a 404, because turning a failed command into an apparent
    ///     success is never what anyone wants. Individual endpoints override this with
    ///     <see cref="NoContentIfMissingAttribute" /> or <see cref="NotFoundIfMissingAttribute" />.
    /// </summary>
    /// <remarks>
    ///     This governs the response <i>body</i> only. Use <c>WolverineOptions.EntityDefaults.OnMissing</c> to
    ///     control what happens when a required entity cannot be loaded in the first place.
    /// </remarks>
    public OnMissingResponseBody OnMissingResponseBody { get; set; } = OnMissingResponseBody.NotFound404;

    /// <summary>
    ///     GH-6275. What every 404 for a missing resource writes: an empty body (<see cref="MissingResourceBody.Empty" />,
    ///     the default and the behaviour of every earlier version), or a <c>ProblemDetails</c> body
    ///     (<see cref="MissingResourceBody.ProblemDetails" />). It covers a null response body, a <c>[Required]</c>
    ///     parameter that is null, and an <c>[Entity]</c>, aggregate or document load that finds nothing with the
    ///     default <c>OnMissing.Simple404</c>. Override per endpoint with <see cref="ProblemDetailsIfMissingAttribute" />
    ///     or <see cref="NotFoundIfMissingAttribute" />, and per load with an explicit <c>OnMissing</c>.
    /// </summary>
    public MissingResourceBody MissingResourceBody { get; set; } = MissingResourceBody.Empty;

    internal Action<MissingResource>? MissingResourceProblemCustomization { get; private set; }

    /// <summary>
    ///     GH-6276. Bind an endpoint parameter whose type has a static <c>BindAsync(HttpContext)</c> or
    ///     <c>BindAsync(HttpContext, ParameterInfo)</c> method by calling that method, the convention ASP.NET Core
    ///     Minimal API honours. Off by default, because an existing endpoint may already bind such a type another way
    ///     (most likely as its JSON body). A parameter with an explicit source -- <c>[FromBody]</c>,
    ///     <c>[FromServices]</c>, <c>[FromQuery]</c> and the like -- keeps it. A <c>null</c> bound to a parameter that
    ///     cannot be null is a 400 <c>ProblemDetails</c>.
    /// </summary>
    public bool UseBindAsyncForParameters { get; set; }

    /// <summary>
    ///     GH-6273. Turn on conditional requests (<c>ETag</c>, <c>If-None-Match</c>, <c>If-Match</c>) for every endpoint
    ///     whose resource, entity or aggregate has a version member, as if each carried
    ///     <see cref="ConditionalRequestAttribute" />. Off by default; endpoints without a version member are left alone.
    ///     <see cref="ConditionalRequestAttribute" /> turns it on for one endpoint or class.
    /// </summary>
    public bool ConditionalRequestsOnAllEndpoints { get; set; }

    /// <summary>
    ///     GH-6283. Let callers send <c>?validateOnly=true</c> to every endpoint, as if each carried
    ///     <see cref="ValidateOnlyAttribute" />. A validate-only request runs authorization, the validation middleware,
    ///     tenant detection and the endpoint's <c>Load</c> and <c>Validate</c> methods, then answers with an empty 204
    ///     without running the endpoint, committing anything or sending messages. An endpoint with a <c>Before</c>
    ///     method, or with deduplication, answers a validate-only request with a 400 instead. Off by default.
    /// </summary>
    public bool ValidateOnlyRequests { get; set; }

    /// <summary>
    ///     GH-6483. How long a completed saga that backs a generated operation status endpoint (an endpoint that returns
    ///     <see cref="AcceptedOperation{TOperation}" />) is kept, so the status endpoint can still report its result or
    ///     problem instead of answering 404. One day by default. The saga is kept with Wolverine's saga retention
    ///     (GH-5572): it is marked completed and a node agent deletes it once the period has passed.
    /// </summary>
    /// <remarks>
    ///     <c>[RetainWhenCompleted]</c> on the saga type and <c>opts.Policies.RetainCompletedSagas()</c> both win over
    ///     this. It only applies where the saga's storage supports retention; for a saga kept in memory Wolverine logs a
    ///     warning at startup that the status endpoint answers 404 once the operation completes. Null turns the implied
    ///     retention off, so a completed saga is deleted right away as it was in Wolverine 7.0.
    /// </remarks>
    public TimeSpan? OperationStatusRetention { get; set; } = DefaultOperationStatusRetention;

    /// <summary>
    ///     GH-6483. The default of <see cref="OperationStatusRetention" />: one day
    /// </summary>
    public static readonly TimeSpan DefaultOperationStatusRetention = TimeSpan.FromDays(1);

    /// <summary>
    ///     GH-6281. The default and maximum page size for <see cref="Paging.PageRequest" /> parameters, and the writer for
    ///     an endpoint that takes one and returns an <c>IPagedList&lt;T&gt;</c>
    /// </summary>
    public Paging.PagingOptions Paging { get; } = new();

    /// <summary>
    ///     GH-6413. Swashbuckle and NSwag describe one body per status code, so a union response with several cases on
    ///     one status code is refused at startup while either is registered. Copy the <c>oneOf</c> filter for your
    ///     generator from the HTTP endpoints guide ("Several bodies for one status code"), register it, and name the
    ///     generator here to lift the refusal. Microsoft.AspNetCore.OpenApi needs nothing: Wolverine describes the cases
    ///     itself
    /// </summary>
    public Resources.OpenApiGenerators UnionOneOfFiltersRegistered { get; set; }

    /// <summary>
    ///     GH-6278. RFC 9110 content negotiation for every endpoint, as
    ///     <see cref="ContentNegotiation.NegotiateMediaTypesAttribute" /> does for one: the <c>Accept</c> header picks
    ///     among an endpoint's <c>[Writes]</c> writers by quality, wildcards and structured suffixes, with a 406 when
    ///     nothing matches, and the request <c>Content-Type</c> picks among its <c>[Reads]</c> readers and JSON, with a
    ///     415 when none reads it. Off by default, because it changes which requests succeed: a <c>[Writes]</c>
    ///     endpoint otherwise matches <c>Accept</c> by substring and falls back to JSON, and <c>[Reads]</c> methods are
    ///     otherwise ignored. Endpoints without <c>[Writes]</c> or <c>[Reads]</c> methods are not affected.
    /// </summary>
    public bool NegotiateMediaTypes { get; set; }

    /// <summary>
    ///     GH-6275. Shape the <c>ProblemDetails</c> written for a missing resource -- its title, detail, type or
    ///     extensions -- from the resource type and the identity that was not found. Applies wherever Wolverine writes
    ///     a missing resource as a problem: under <see cref="MissingResourceBody.ProblemDetails" />,
    ///     <see cref="ProblemDetailsIfMissingAttribute" />, or <c>OnMissing.ProblemDetailsWith404</c> /
    ///     <c>OnMissing.ProblemDetailsWith400</c> on a load.
    /// </summary>
    public WolverineHttpOptions CustomizeMissingResourceProblem(Action<MissingResource> customize)
    {
        MissingResourceProblemCustomization = customize ?? throw new ArgumentNullException(nameof(customize));
        return this;
    }

    internal TenantIdDetection TenantIdDetection { get; } = new();

    internal Lazy<JsonSerializerOptions> JsonSerializerOptions { get; set; } = new(() => new JsonSerializerOptions());

    /// <summary>
    ///     Set by the WolverineFx.Http.Newtonsoft companion package's
    ///     <c>UseNewtonsoftJsonForSerialization()</c> extension method to
    ///     thread the user's <c>JsonSerializerSettings</c> customization
    ///     into the singleton <c>NewtonsoftHttpSerialization</c> the
    ///     extension package's <c>AddWolverineHttpNewtonsoft()</c>
    ///     IServiceCollection extension registers. Untyped (object) so the
    ///     core Wolverine.Http assembly does not have to reference
    ///     Newtonsoft.Json.
    /// </summary>
    internal object? NewtonsoftSettingsConfiguration { get; set; }

    internal HttpGraph? Endpoints { get; set; }

    /// <summary>
    ///     The route builder MapWolverineEndpoints() was called on. Its DataSources collection is the
    ///     only place the host's minimal API / MVC endpoints can be seen before the host starts, which
    ///     an ApiExplorer read that early depends on. See <see cref="HostEndpointDataSources" />.
    /// </summary>
    internal IEndpointRouteBuilder? RouteBuilder { get; set; }

    /// <summary>
    ///     Did MapWolverineEndpoints() manage to make the host's whole route table visible to a pre-start
    ///     ApiExplorer read? False when Wolverine was mapped into a route group, or when ASP.NET Core's
    ///     internals moved — either way a read before the host starts describes only part of the
    ///     application, and <see cref="WolverineApiDescriptionProvider" /> says so out loud.
    /// </summary>
    internal bool HostEndpointsPublished { get; set; }

    internal MiddlewarePolicy Middleware { get; } = new();

    public List<IHttpPolicy> Policies { get; } = new();

    public List<IResourceWriterPolicy> ResourceWriterPolicies { get; } = new();

    internal string? GlobalRoutePrefix { get; set; }
    internal List<(string Prefix, string Namespace)> NamespacePrefixes { get; } = new();

    /// <summary>
    /// Set a global route prefix that will be prepended to all Wolverine HTTP endpoint routes.
    /// For example, RoutePrefix("api") will turn "/orders" into "/api/orders".
    /// </summary>
    /// <param name="prefix">The route prefix to prepend</param>
    public void RoutePrefix(string prefix)
    {
        GlobalRoutePrefix = prefix?.Trim('/') ?? throw new ArgumentNullException(nameof(prefix));
    }

    /// <summary>
    /// Set a route prefix for all Wolverine HTTP endpoints whose handler type
    /// is in the specified namespace (or a child namespace).
    /// For example, RoutePrefix("api/orders", forEndpointsInNamespace: "MyApp.Features.Orders")
    /// will prefix all endpoints in that namespace.
    /// </summary>
    /// <param name="prefix">The route prefix to prepend</param>
    /// <param name="forEndpointsInNamespace">The namespace to match against endpoint handler types</param>
    public void RoutePrefix(string prefix, string forEndpointsInNamespace)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentNullException.ThrowIfNull(forEndpointsInNamespace);
        NamespacePrefixes.Add((prefix.Trim('/'), forEndpointsInNamespace));
    }

    // Null unless CustomizeHttpEndpointDiscovery() was called. HttpChainSource layers its Excludes
    // (subtractive) and Includes (additive) on top of the built-in endpoint convention; while it stays
    // null the discovery predicate applies only that built-in convention.
    internal TypeQuery? EndpointDiscovery { get; private set; }

    /// <summary>
    /// Additive, opt-in customization of the type filtering used to discover Wolverine HTTP endpoints
    /// from the scanned assemblies. This is the HTTP counterpart to
    /// <see cref="Wolverine.Configuration.HandlerDiscovery.CustomizeHandlerDiscovery" />: use
    /// <c>q.Excludes</c> to drop endpoint types — e.g.
    /// <c>opts.CustomizeHttpEndpointDiscovery(q =&gt; q.Excludes.InNamespace("MyApp.Excluded"))</c> — so that
    /// HTTP endpoints can be split across hosts the same way message handlers already can. Without this,
    /// an HTTP endpoint in an excluded namespace of a scanned assembly still registers, and
    /// <c>[WolverineIgnore]</c> on the type is the only lever. Rules added through <c>q.Includes</c> are
    /// additive: they broaden discovery beyond the built-in <c>*Endpoint(s)</c> /
    /// <c>[WolverineHttpMethod]</c> convention (an included type still only contributes methods carrying a
    /// Wolverine HTTP verb attribute). When this method is never called, discovery applies only the
    /// built-in endpoint convention.
    /// </summary>
    /// <param name="configure">Configures the excludes/includes applied during endpoint discovery.</param>
    /// <exception cref="ArgumentNullException"></exception>
    public void CustomizeHttpEndpointDiscovery(Action<TypeQuery> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        EndpointDiscovery ??= new TypeQuery(TypeClassification.All);
        configure(EndpointDiscovery);
    }

    /// <summary>
    /// Configure built in tenant id detection strategies
    /// </summary>
    public ITenantDetectionPolicies TenantId => TenantIdDetection;
    
    /// <summary>
    /// Tell Wolverine that services of type T should always be sourced from the HttpContext.RequestServices.
    /// This enables your system to use shared services with AspNetCore middleware while still allowing Wolverine
    /// to generate inlined constructor invocation code otherwise. Scoped to HTTP chains — non-HTTP message
    /// handlers that happen to consume the same service type continue to use normal constructor resolution.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public void SourceServiceFromHttpContext<T>()
    {
        Endpoints!.HttpContextSourcedTypes.Add(typeof(T));
    }

    // Newtonsoft.Json HTTP serialization moved to the WolverineFx.Http.Newtonsoft
    // companion package in 6.0. The 5.x instance method
    // WolverineHttpOptions.UseNewtonsoftJsonForSerialization(...) is now an
    // extension method declared in that package; install it and add
    // `using Wolverine.Http.Newtonsoft;` to bring the same call surface back
    // into scope. See docs/guide/migration.md.

    /// <summary>
    ///     Customize Wolverine's handling of parameters to HTTP endpoint methods
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public void AddParameterHandlingStrategy<T>() where T : IParameterStrategy, new()
    {
        AddParameterHandlingStrategy(new T());
    }

    /// <summary>
    ///     Customize Wolverine's handling of parameters to HTTP endpoint methods
    /// </summary>
    /// <param name="strategy"></param>
    /// <exception cref="NotImplementedException"></exception>
    public void AddParameterHandlingStrategy(IParameterStrategy strategy)
    {
        Endpoints!.InsertParameterStrategy(strategy);
    }

    #region sample_requireauthorizeonall
    /// <summary>
    /// Equivalent of calling RequireAuthorization() on all wolverine endpoints
    /// </summary>
    public void RequireAuthorizeOnAll()
    {
        ConfigureEndpoints(e => e.RequireAuthorization());
    }

    #endregion

    /// <summary>
    /// Whether Wolverine applies antiforgery (CSRF) validation to form data and file upload endpoints
    /// when the application says nothing: on for .NET 11, off for .NET 10. GH-5147.
    /// </summary>
    /// <remarks>
    /// ASP.NET Core 11 injects its own CSRF protection middleware, so an endpoint that requires validation
    /// works without <c>app.UseAntiforgery()</c> and without tokens: same-origin requests (by
    /// <c>Sec-Fetch-Site</c>, or <c>Origin</c> for older clients) pass, cross-site browser requests are
    /// refused. That matches what Minimal API does for its own form endpoints. On .NET 10 the same metadata
    /// makes ASP.NET Core throw on every request unless the application calls <c>app.UseAntiforgery()</c>,
    /// so the default stays off there.
    /// </remarks>
    public const bool AutoAntiforgeryOnFormEndpointsByDefault =
#if NET11_0_OR_GREATER
        true;
#else
        false;
#endif

    /// <summary>
    /// Automatically apply antiforgery token validation to form data and file upload
    /// endpoints. Individual endpoints can opt out with <see cref="DisableAntiforgeryAttribute"/>.
    /// The default on .NET 11 (see <see cref="AutoAntiforgeryOnFormEndpointsByDefault"/>); on .NET 10 this
    /// requires <c>app.UseAntiforgery()</c> in the middleware pipeline.
    /// </summary>
    public void AutoAntiforgeryOnFormEndpoints()
    {
        _autoAntiforgeryOnFormEndpoints = true;
    }

    /// <summary>
    /// Stop Wolverine from applying antiforgery (CSRF) validation to form data and file upload endpoints by
    /// default, which it does on .NET 11. Endpoints marked <see cref="ValidateAntiforgeryAttribute"/> still
    /// require it. GH-5147.
    /// </summary>
    public void DisableAutoAntiforgeryOnFormEndpoints()
    {
        _autoAntiforgeryOnFormEndpoints = false;
    }

    internal bool _autoAntiforgeryOnFormEndpoints = AutoAntiforgeryOnFormEndpointsByDefault;
    internal bool _requireAntiforgeryOnAll;

    /// <summary>
    /// Require antiforgery token validation on all Wolverine HTTP endpoints,
    /// regardless of whether they use form binding. Individual endpoints can
    /// opt out with <see cref="DisableAntiforgeryAttribute"/>.
    /// </summary>
    public void RequireAntiforgeryOnAll()
    {
        _autoAntiforgeryOnFormEndpoints = true;
        // Applied per chain (HttpChain.AntiforgeryRequirement) rather than as an endpoint convention, so that
        // [DisableAntiforgery] still wins and the generated code knows to check the result. GH-5147.
        _requireAntiforgeryOnAll = true;
    }

    /// <summary>
    ///     Add a new IEndpointPolicy for the Wolverine endpoints
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public void AddPolicy<T>() where T : IHttpPolicy, new()
    {
        Policies.Add(new T());
    }

    /// <summary>
    /// The factory set by <c>MapConcurrencyFailuresToConflict(toProblemDetails: ...)</c>. Read by the
    /// conflict middleware at request time; null means the default shape.
    /// </summary>
    public Func<Exception, ProblemDetails>? ConflictProblemDetailsFactory { get; set; }

    /// <summary>
    /// GH-4512. Map the Critter Stack's commit-time concurrency failures onto a 409 ProblemDetails response
    /// instead of letting them escape as an unhandled 500, and advertise the 409 in the OpenAPI document.
    ///
    /// <para>
    /// Covers everything deriving from <see cref="JasperFx.ConcurrencyException"/>:
    /// <c>EventStreamUnexpectedMaxEventIdException</c>, document revision/version violations,
    /// <c>DcbConcurrencyException</c>, <c>SagaConcurrencyException</c> and
    /// <see cref="JasperFx.Events.StreamLockedException"/>, which <c>FetchForExclusiveWriting</c> throws on a
    /// contended stream (a <see cref="JasperFx.ConcurrencyException"/> since JasperFx 3.0). Also
    /// <see cref="JasperFx.Events.DuplicateNaturalKeyException"/>, a second stream claiming a natural key that
    /// another stream already has.
    /// </para>
    ///
    /// <para>
    /// GH-5459: also covers <see cref="JasperFx.Events.ExistingStreamIdCollisionException"/>, which
    /// <c>StartStream</c> throws when the stream id is already taken.
    /// </para>
    ///
    /// <para>
    /// Marten, Polecat and Fisher all throw these shared JasperFx.Events types, so this one call is complete for
    /// every store. <c>MapMartenConcurrencyFailuresToConflict()</c> and
    /// <c>MapPolecatConcurrencyFailuresToConflict()</c> are the same call under the store's name.
    /// </para>
    /// </summary>
    /// <param name="filter">
    /// Which chains the mapping applies to. Defaults to <see cref="ConflictMapping.IsTransactionalOrRelaysToHandlers" />:
    /// the transactional chains, which commit a unit of work, plus the endpoints that relay to message handlers through
    /// <c>IMessageBus</c> (GH-6549), whose handlers' concurrency failures come back out of <c>InvokeAsync()</c>. These
    /// handle the conflict in their own generated code and describe the 409 in OpenAPI. GH-6619: a concurrency failure
    /// from any other endpoint is answered 409 too, unless <see cref="AnswerConcurrencyFailuresOnEveryEndpoint"/> is off.
    /// </param>
    /// <param name="toProblemDetails">
    /// Optional factory that builds the ProblemDetails for the exception instead of the default, whose
    /// <c>Detail</c> is the exception message. Use it to keep type names and ids out of the response, set
    /// <c>Type</c>, or add extension members. A null <c>Status</c> is filled in as 409.
    /// </param>
    public void MapConcurrencyFailuresToConflict(Func<HttpChain, bool>? filter = null,
        Func<Exception, ProblemDetails>? toProblemDetails = null)
    {
        filter ??= ConflictMapping.IsTransactionalOrRelaysToHandlers;
        if (toProblemDetails != null) ConflictProblemDetailsFactory = toProblemDetails;

        // GH-5195: an explicit call replaces the 7.0 default mapping rather than adding a second one
        _concurrencyFailureMapping = true;

        // GH-5985: the policy applies the middleware too, once the chain policies have settled IsTransactional
        Policies.Add(new ConflictProblemPolicy(filter, this));
    }

    /// <summary>
    /// GH-5195. Opt out of the Wolverine 7.0 default that maps concurrency failures onto a 409 ProblemDetails
    /// on the transactional chains and the endpoints relaying through IMessageBus, and from 7.2 on every other endpoint
    /// (<see cref="AnswerConcurrencyFailuresOnEveryEndpoint"/>), so they escape as unhandled exceptions (a 500) as they
    /// did in 6.x.
    /// <c>WolverineOptions.RestoreV6Defaults()</c> does the same. An explicit
    /// <see cref="MapConcurrencyFailuresToConflict"/> call (or a store's variant of it) still applies.
    /// </summary>
    public void DoNotMapConcurrencyFailuresToConflict()
    {
        _concurrencyFailureMapping ??= false;
    }

    // null = the 7.0 default decides, true = mapped explicitly, false = opted out
    private bool? _concurrencyFailureMapping;

    /// <summary>
    /// GH-6619. While concurrency failures are mapped onto a 409 (the default, see
    /// <see cref="MapConcurrencyFailuresToConflict"/>), a concurrency failure from <b>any</b> endpoint answers 409
    /// ProblemDetails, not only from the chains the mapping's filter selects: a GET, an endpoint that calls
    /// <c>SaveChangesAsync()</c> on a session it was given without being transactional, a service that throws one.
    /// Covers everything <see cref="ConflictMapping.IsConflict(Exception)"/> does, EF Core's
    /// <c>DbUpdateConcurrencyException</c> included. <b>True by default from Wolverine 7.2.</b>
    ///
    /// <para>
    /// The filter still decides which endpoints handle the conflict in their own generated code. The OpenAPI document
    /// lists the 409 on those and on every other endpoint that can write to a store
    /// (<see cref="ConflictMapping.CanWriteToAStore"/>), but not on a GET or QUERY that only reads. Set this to false to
    /// confine the 409, and its description, to the filtered endpoints, as before 7.2, so a concurrency failure
    /// anywhere else escapes as an unhandled exception (a 500). <see cref="DoNotMapConcurrencyFailuresToConflict"/>
    /// turns the whole mapping off, this included.
    /// </para>
    /// </summary>
    public bool AnswerConcurrencyFailuresOnEveryEndpoint { get; set; } = true;

    /// <summary>
    /// GH-6619. True once <see cref="ResolveVersionDefaults"/> has settled that concurrency failures are mapped onto a
    /// 409, by default or by an explicit <see cref="MapConcurrencyFailuresToConflict"/>
    /// </summary>
    internal bool ConcurrencyFailuresMapped => _concurrencyFailureMapping == true;

    /// <summary>
    /// GH-4516. Map an <b>unknown</b> tenant id onto a 404 ProblemDetails instead of letting it escape as an
    /// unhandled 500, and advertise the 404 in the OpenAPI document.
    ///
    /// <para>
    /// A <b>missing</b> mandatory tenant id is already handled without this: <c>[RequiresTenant]</c> stops
    /// the request with a 400 ProblemDetails. This covers the other case -- a tenant id that is present on
    /// the request and simply has no database or registration behind it, which throws
    /// <see cref="JasperFx.MultiTenancy.UnknownTenantIdException"/> from the store or from Wolverine's own
    /// tenant sources. That is a client-side error, and it was answering 500.
    /// </para>
    ///
    /// <para>
    /// 404 rather than 400 on purpose: it reads as "the thing you addressed does not exist", and it keeps
    /// 400 meaning "you did not say which tenant".
    /// </para>
    ///
    /// <para>
    /// A <i>disabled</i> tenant would deserve a 403 -- the tenant exists and access is refused -- but on
    /// Marten and Polecat it is indistinguishable from unknown today, and JasperFx has no lifted
    /// <c>DisabledTenantException</c> to catch. When it lands, it belongs here.
    /// </para>
    /// </summary>
    /// <param name="filter">
    /// Which chains the mapping applies to. Defaults to the tenanted chains -- those declared
    /// <c>[RequiresTenant]</c> or <c>[MaybeTenanted]</c> -- since a chain that resolves no tenant cannot
    /// fail to resolve one.
    /// </param>
    public void MapUnknownTenantToNotFound(Func<HttpChain, bool>? filter = null)
    {
        // GH-6874: read when the policies run, after tenant detection has been configured
        filter ??= chain => TenancyProblemMapping.IsTenanted(chain, this);

        // GH-5195: an explicit call replaces the 7.0 default mapping rather than adding a second one
        _unknownTenantMapping = true;

        AddMiddleware(typeof(UnknownTenantMiddleware), filter);
        Policies.Add(new UnknownTenantProblemPolicy(filter));
    }

    /// <summary>
    /// GH-5195. Opt out of the Wolverine 7.0 default that maps an unknown tenant id onto a 404 ProblemDetails
    /// on the tenanted chains, so <see cref="JasperFx.MultiTenancy.UnknownTenantIdException"/> escapes as an
    /// unhandled exception (a 500) as it did in 6.x. <c>WolverineOptions.RestoreV6Defaults()</c> does the same.
    /// An explicit <see cref="MapUnknownTenantToNotFound"/> call still applies.
    /// </summary>
    public void DoNotMapUnknownTenantToNotFound()
    {
        _unknownTenantMapping ??= false;
    }

    // null = the 7.0 default decides, true = mapped explicitly, false = opted out
    private bool? _unknownTenantMapping;

    /// <summary>
    /// GH-5195. Settle the Wolverine.Http defaults that flipped in 7.0, once the user's configuration has run.
    /// Anything set explicitly is left alone; everything else takes the 7.0 default, or the 6.x value when
    /// <see cref="WolverineOptions.V6DefaultsRestored"/> is set. Read here rather than earlier because
    /// <c>RestoreV6Defaults()</c> may be called after <c>AddWolverineHttp()</c>.
    /// </summary>
    internal void ResolveVersionDefaults(bool v6DefaultsRestored)
    {
        var v7 = !v6DefaultsRestored;

        _rejectUnparseableQueryValues ??= v7;
        _rejectUnparseableHeaderValues ??= v7;
        _rejectNullRequestBodies ??= v7;
        _invalidRequestBodyStatusCode ??= v7
            ? StatusCodes.Status422UnprocessableEntity
            : StatusCodes.Status400BadRequest;
        _applyCorrelationIdHeaderToAllEndpoints ??= v7;
        _applyGlobalErrorPolicies ??= v7;
        _openApiNaming ??= v7 ? OpenApiNamingStyle.HandlerNames : OpenApiNamingStyle.GeneratedFileNames;

        if (_concurrencyFailureMapping == null && v7)
        {
            MapConcurrencyFailuresToConflict();
        }

        if (_unknownTenantMapping == null && v7)
        {
            MapUnknownTenantToNotFound();
        }
    }

    /// <summary>
    ///     Add a new IResourceWriterPolicy for the Wolverine endpoints
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public void AddResourceWriterPolicy<T>() where T : IResourceWriterPolicy, new()
    {
        ResourceWriterPolicies.Add(new T());
    }

    /// <summary>
    ///     Add a new IResourceWriterPolicy for the Wolverine endpoints
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public void AddResourceWriterPolicy<T>(T policy) where T : IResourceWriterPolicy
    {
        ResourceWriterPolicies.Add(policy);
    }

    /// <summary>
    ///     Apply user-defined customizations to how endpoints are handled
    ///     by Wolverine
    /// </summary>
    /// <param name="configure"></param>
    public void ConfigureEndpoints(Action<HttpChain> configure)
    {
        var policy = new LambdaHttpPolicy((c, _, _) => configure(c));
        Policies.Add(policy);
    }

    /// <summary>
    ///     Add middleware only on handlers where the message type can be cast to the message
    ///     type of the middleware type
    /// </summary>
    /// <param name="middlewareType"></param>
    public void AddMiddlewareByMessageType(
        [DynamicallyAccessedMembers(MiddlewarePolicy.MiddlewareMembers)] Type middlewareType)
    {
        Middleware.AddType(middlewareType, chain => chain is HttpChain).MatchByMessageType = true;
    }

    /// <summary>
    ///     Add Wolverine middleware to message handlers
    /// </summary>
    /// <param name="filter">If specified, limits the applicability of the middleware to certain message types</param>
    /// <typeparam name="T">The actual middleware type</typeparam>
    public void AddMiddleware<[DynamicallyAccessedMembers(MiddlewarePolicy.MiddlewareMembers)] T>(
        Func<HttpChain, bool>? filter = null)
    {
        AddMiddleware(typeof(T), filter);
    }

    /// <summary>
    ///     Add Wolverine middleware to message handlers
    /// </summary>
    /// <param name="middlewareType">
    ///     The actual middleware type. <c>MiddlewarePolicy</c> finds its Before/After/Finally/OnException methods by
    ///     reflection, and under Native AOT the trimmer keeps only what is annotated, so the built-in 7.0 mappings
    ///     (GH-5195) and user middleware alike come through here with the type annotated (GH-6013).
    /// </param>
    /// <param name="filter">If specified, limits the applicability of the middleware to certain message types</param>
    public void AddMiddleware([DynamicallyAccessedMembers(MiddlewarePolicy.MiddlewareMembers)] Type middlewareType,
        Func<HttpChain, bool>? filter = null)
    {
        Func<IChain, bool> chainFilter = c => c is HttpChain;
        if (filter != null)
        {
            chainFilter = c => c is HttpChain e && filter(e);
        }

        Middleware.AddType(middlewareType, chainFilter);
    }

    /// <summary>
    ///     From this url, forward a JSON serialized message by publishing through Wolverine
    /// </summary>
    /// <param name="httpMethod"></param>
    /// <param name="url"></param>
    /// <param name="customize">Optionally customize the HttpChain handling for elements like validation</param>
    /// <typeparam name="T"></typeparam>
    public RouteHandlerBuilder PublishMessage<T>(HttpMethod httpMethod, string url, Action<HttpChain>? customize = null)
    {
#pragma warning disable CS4014
        var method = MethodCall.For<PublishingEndpoint<T>>(x => x.PublishAsync(default!, null!, null!));
#pragma warning restore CS4014
        // GH-3646: Add() maps the route through the constructor now, so the second MapToRoute() that used to
        // sit here is gone -- it only re-ran parameter matching after the metadata was already built.
        var chain = Endpoints!.Add(method, httpMethod, url);

        chain.DisplayName = $"Forward {typeof(T).FullNameInCode()} to Wolverine";
        chain.UseGeneratedOperationId($"Publish:{typeof(T).FullNameInCode()}", OpenApiNameHint.For("Publish", typeof(T)));
        customize?.Invoke(chain);

        return chain.Metadata;
    }

    public RouteHandlerBuilder PublishMessage<T>(string url, Action<HttpChain>? customize = null)
    {
        return PublishMessage<T>(HttpMethod.Post, url, customize);
    }

    /// <summary>
    ///     From this url, forward a JSON serialized message by sending through Wolverine
    /// </summary>
    /// <param name="httpMethod"></param>
    /// <param name="url"></param>
    /// <param name="customize">Optionally customize the HttpChain handling for elements like validation</param>
    /// <typeparam name="T"></typeparam>
    public RouteHandlerBuilder SendMessage<T>(HttpMethod httpMethod, string url, Action<HttpChain>? customize = null)
    {
#pragma warning disable CS4014
        var method = MethodCall.For<SendingEndpoint<T>>(x => x.SendAsync(default!, null!, null!));
#pragma warning restore CS4014
        // GH-3646: see PublishMessage above.
        var chain = Endpoints!.Add(method, httpMethod, url);

        chain.DisplayName = $"Forward {typeof(T).FullNameInCode()} to Wolverine";
        chain.UseGeneratedOperationId($"Send:{typeof(T).FullNameInCode()}", OpenApiNameHint.For("Send", typeof(T)));
        customize?.Invoke(chain);

        return chain.Metadata;
    }

    public RouteHandlerBuilder SendMessage<T>(string url, Action<HttpChain>? customize = null)
    {
        return SendMessage<T>(HttpMethod.Post, url, customize);
    }

    /// <summary>
    ///     GH-7047. From this url, ask an actor: the JSON request body is the message, which names its actor the way a
    ///     sent message does, and goes through the actor's mailbox (<c>AskActorAsync&lt;TAnswer&gt;()</c> from
    ///     WolverineFx.Actors). The answer is the 200 response. A refused ask answers 409, one that timed out 504 and one
    ///     whose handler failed 500, each as ProblemDetails, and the OpenAPI description lists all four
    /// </summary>
    /// <param name="timeout">How long to wait for the answer. <c>ActorOptions.DefaultAskTimeout</c> when null</param>
    /// <param name="customize">Optionally customize the HttpChain handling for elements like validation</param>
    /// <typeparam name="TMessage">The message asked of the actor</typeparam>
    /// <typeparam name="TAnswer">The actor's answer</typeparam>
    public RouteHandlerBuilder AskActor<TMessage, TAnswer>(HttpMethod httpMethod, string url, TimeSpan? timeout = null,
        Action<HttpChain>? customize = null) where TMessage : notnull
    {
        if (timeout is { } wait && wait <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "An ask needs a positive timeout");
        }

        var method = new MethodCall(typeof(ActorAskEndpoint<TMessage, TAnswer>),
            nameof(ActorAskEndpoint<TMessage, TAnswer>.AskAsync));
        var chain = Endpoints!.Add(method, httpMethod, url);

        chain.DisplayName = $"Ask the actor of {typeof(TMessage).FullNameInCode()}";
        chain.UseGeneratedOperationId($"AskActor:{typeof(TMessage).FullNameInCode()}",
            OpenApiNameHint.For("AskActor", typeof(TMessage)));

        chain.Metadata.WithMetadata(new Wolverine.Actors.AskActorAttribute
        {
            TimeoutMilliseconds = timeout.HasValue ? (int)Math.Ceiling(timeout.Value.TotalMilliseconds) : 0
        });
        chain.Metadata.ProducesProblem(ActorAskProblems.RefusedStatusCode);
        chain.Metadata.ProducesProblem(ActorAskProblems.FailedStatusCode);
        chain.Metadata.ProducesProblem(ActorAskProblems.TimedOutStatusCode);

        customize?.Invoke(chain);

        return chain.Metadata;
    }

    /// <summary>
    ///     GH-7047. <see cref="AskActor{TMessage,TAnswer}(HttpMethod,string,TimeSpan?,Action{HttpChain}?)" /> as a POST
    /// </summary>
    public RouteHandlerBuilder AskActor<TMessage, TAnswer>(string url, TimeSpan? timeout = null,
        Action<HttpChain>? customize = null) where TMessage : notnull
    {
        return AskActor<TMessage, TAnswer>(HttpMethod.Post, url, timeout, customize);
    }
}