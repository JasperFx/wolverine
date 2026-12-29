using Asp.Versioning;
using Asp.Versioning.Builder;
using JasperFx;
using JasperFx.CodeGeneration;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Wolverine.Http.AspVersioning;

internal sealed class AspVersioningPolicy : IHttpPolicy
{
    // Chains this policy instance has already attached versioning metadata to. Guards against a
    // second Apply(...) over the same chains re-attaching a duplicate ApiVersionSet or re-emitting
    // MapToApiVersion. Mirrors the native ApiVersioningPolicy._processedChains guard.
    private readonly HashSet<HttpChain> _processedChains = [];

    // Chains whose ignored versioning declarations are already checked, so a second Apply(...) doesn't check twice
    private readonly HashSet<HttpChain> _checkedChains = [];

    private ILogger? _logger;

    internal WolverineAspVersioningOptions Options { get; } = new();

    public AspVersioningPolicy() { }

    // For tests that capture the warnings
    internal AspVersioningPolicy(ILogger logger) => _logger = logger;

    public void Apply(
        IReadOnlyList<HttpChain> chains,
        GenerationRules rules,
        IServiceContainer container
    )
    {
        validateConfiguration(container);

        var logger = _logger ??= container.Services.GetService<ILoggerFactory>()?.CreateLogger<AspVersioningPolicy>()
                                 ?? NullLogger<AspVersioningPolicy>.Instance;

        // Checked as each endpoint is built, not here: ConfigureEndpoints() is itself a policy, and one
        // registered after UseAspVersioning() has not run yet. Added before any version set, because
        // Asp.Versioning's own Finally() removes the metadata that warnAboutUnservedVersions() reads.
        foreach (var chain in chains)
        {
            if (!_checkedChains.Add(chain))
                continue;

            chain.Finally(builder =>
            {
                warnAboutNativeVersioningState(chain, logger);
                warnAboutUnservedVersions(chain, builder.Metadata, logger);
            });
        }

        var versionedChainGroups = chains
            .Select(VersionedChain.FromHttpChain)
            .Where(c => c.HasVersioningInfo)
            .GroupBy(
                c => normalizeRoute(c.Chain.RoutePattern?.RawText),
                StringComparer.OrdinalIgnoreCase
            );

        var routes = versionedChainGroups
            .Select(group => new { Chains = group.ToList(), ApiName = determineApiName([.. group]) })
            .ToList();

        // Asp.Versioning ignores case when it matches a policy to an API name
        var apis = routes
            .Where(route => route.ApiName is not null)
            .ToLookup(route => route.ApiName!, route => route.Chains, StringComparer.OrdinalIgnoreCase);

        foreach (var route in routes)
        {
            IReadOnlyList<VersionedChain> apiChains = route.ApiName is null
                ? []
                : [.. apis[route.ApiName].SelectMany(chains => chains)];

            applyVersioningMetadata(route.Chains, route.ApiName, apiChains);
        }
    }

    /// <summary>
    /// Determines the name of the API that a route belongs to. Its endpoints share one version set, which can
    /// only carry one name, so they have to agree on it.
    /// </summary>
    /// <param name="versionedChains">The versioned chains that share the route.</param>
    /// <returns>The API name, or <see langword="null"/> when none of the chains are named.</returns>
    /// <exception cref="InvalidApiVersioningException">Thrown when the chains disagree on the name.</exception>
    private string? determineApiName(IReadOnlyList<VersionedChain> versionedChains)
    {
        var names = versionedChains
            .Select(vc => new { vc.Chain, ApiName = Options.DetermineApiName(vc.Chain) })
            .ToList();

        if (names.DistinctBy(x => x.ApiName, StringComparer.OrdinalIgnoreCase).Count() > 1)
        {
            var endpoints = names.Select(x =>
                $"'{x.Chain.DisplayName}' ({(x.ApiName is null ? "no API name" : $"API '{x.ApiName}'")})"
            );

            throw new InvalidApiVersioningException(
                $"The versioned endpoints on route '{versionedChains[0].Chain.RoutePattern?.RawText}' do not agree on "
                    + $"the API they belong to: {string.Join(", ", endpoints)}. Give them the same name, with "
                    + "[ApiName] or `UseAspVersioning(versioning => versioning.ApiName(...))`, or name none of them."
            );
        }

        return names[0].ApiName;
    }

    /// <summary>
    /// Applies versioning metadata to a group of versioned chains that share the same normalized route.
    /// </summary>
    /// <param name="versionedChains">The versioned chains to apply metadata to.</param>
    /// <param name="apiName">The name of the API the route belongs to, if any.</param>
    /// <param name="apiChains">Every versioned chain of that API; empty when the route has no API name.</param>
    private void applyVersioningMetadata(
        IReadOnlyList<VersionedChain> versionedChains,
        string? apiName,
        IReadOnlyList<VersionedChain> apiChains
    )
    {
        var versionSet = buildVersionSet(versionedChains, apiName, apiChains);

        foreach (var vc in versionedChains)
        {
            // Idempotency: never touch a chain twice. Without this, a repeated Apply would attach a
            // second WithApiVersionSet convention (the finalizer then sees two sets) and duplicate
            // MapToApiVersion calls.
            if (!_processedChains.Add(vc.Chain))
                continue;

            vc.Chain.RequiresApplicationServices = true;

            if (!vc.Chain.HasExplicitOperationId)
                vc.Chain.SetExplicitOperationId(vc.Chain.OperationId);

            new LeadingConventions(vc.Chain).WithApiVersionSet(versionSet);

            if (vc.IsVersionNeutral)
            {
                vc.Chain.IsApiVersionNeutral();
                continue;
            }

            // Map this chain to every version it serves. Supported-vs-deprecated and advertised are
            // all properties of the shared set built above — MapToApiVersion inherits roles from the
            // set and (unlike HasApiVersion/HasDeprecatedApiVersion) does not mutate it, so there is
            // no per-chain role reconciliation. Advertise-only chains serve nothing, emit nothing,
            // and inherit the set's full space (incl. the advertised fold).
            foreach (var served in vc.Supported.Concat(vc.Deprecated))
                vc.Chain.MapToApiVersion(served.Version);
        }
    }

    /// <summary>
    /// Builds an <see cref="ApiVersionSet"/> to express the versioning semantics of a group of versioned
    /// chains that share the same normalized route.
    /// </summary>
    /// <param name="versionedChains">The versioned chains used to build the set.</param>
    /// <param name="apiName">The name of the API the route belongs to, if any.</param>
    /// <param name="apiChains">Every versioned chain of that API; empty when the route has no API name.</param>
    /// <returns>The constructed <see cref="ApiVersionSet"/>.</returns>
    private static ApiVersionSet buildVersionSet(
        IReadOnlyList<VersionedChain> versionedChains,
        string? apiName,
        IReadOnlyList<VersionedChain> apiChains
    )
    {
        // Asp.Versioning tags the endpoints of a named set with its name, so only a name the user chose goes in
        var versionSetBuilder = new ApiVersionSetBuilder(apiName);

        var supported = versionedChains
            .SelectMany(vc => vc.Supported)
            .Select(r => r.Version)
            .ToHashSet();
        var deprecated = versionedChains
            .SelectMany(vc => vc.Deprecated)
            .Select(r => r.Version)
            .ToHashSet();
        var advertised = versionedChains
            .SelectMany(vc => vc.Advertised)
            .Select(r => r.Version)
            .ToHashSet();
        var advertisedDeprecated = versionedChains
            .SelectMany(vc => vc.AdvertisedDeprecated)
            .Select(r => r.Version)
            .ToHashSet();

        // Supported wins over deprecated for the same version anywhere in the group — a version supported
        // (served or advertised) by any sibling must not also be reported deprecated.
        var allSupported = new HashSet<ApiVersion>(supported);
        allSupported.UnionWith(advertised);
        deprecated.ExceptWith(allSupported);
        advertisedDeprecated.ExceptWith(allSupported);

        // Seed each version under its role so the set model keeps the advertised lists distinct
        // (AdvertisedApiVersions / DeprecatedAdvertisedApiVersions) while still folding them into
        // SupportedApiVersions / DeprecatedApiVersions for the response headers.
        foreach (var version in supported)
            versionSetBuilder.HasApiVersion(version);

        foreach (var version in deprecated)
            versionSetBuilder.HasDeprecatedApiVersion(version);

        foreach (var version in advertised)
            versionSetBuilder.AdvertisesApiVersion(version);

        foreach (var version in advertisedDeprecated)
            versionSetBuilder.AdvertisesDeprecatedApiVersion(version);

        // The API's versions that this route doesn't declare itself. A version it does declare keeps the role it
        // has here, so a deprecation on this route isn't hidden by another route that still supports the version.
        var declared = allSupported.Union(deprecated).Union(advertisedDeprecated).ToHashSet();
        var supportedElsewhere = apiChains
            .SelectMany(vc => vc.Supported.Concat(vc.Advertised))
            .Select(r => r.Version)
            .Except(declared)
            .ToHashSet();
        var deprecatedElsewhere = apiChains
            .SelectMany(vc => vc.Deprecated.Concat(vc.AdvertisedDeprecated))
            .Select(r => r.Version)
            .Except(declared)
            .Except(supportedElsewhere);

        foreach (var version in supportedElsewhere)
            versionSetBuilder.AdvertisesApiVersion(version);

        foreach (var version in deprecatedElsewhere)
            versionSetBuilder.AdvertisesDeprecatedApiVersion(version);

        return versionSetBuilder.Build();
    }

    // Fail fast if Asp.Versioning is not configured or if the user has also enabled Wolverine's
    // native API versioning.
    private static void validateConfiguration(IServiceContainer container)
    {
        if (container.Services.GetService<IOptions<ApiVersioningOptions>>() is null)
            throw new InvalidApiVersioningException(
                "Asp.Versioning is not configured. Ensure that you call `AddApiVersioning()` "
                    + "when configuring your application services."
            );

        if (container.Services.GetRequiredService<WolverineHttpOptions>().ApiVersioning is not null)
            throw new InvalidApiVersioningException(
                "Wolverine's native API versioning (`UseApiVersioning()`) and "
                    + "Asp.Versioning integration (`UseAspVersioning()`) cannot be enabled simultaneously. "
                    + "Please choose one or the other."
            );
    }

    // HttpChain's versioning properties are only read by Wolverine's native versioning, so an endpoint
    // that sets one is served as though it had not. A warning and not an exception, so an application that
    // starts today still starts after an upgrade
    private static void warnAboutNativeVersioningState(HttpChain chain, ILogger logger)
    {
        var property = chain switch
        {
            { ApiVersion: not null } => nameof(HttpChain.ApiVersion),
            { IsApiVersionNeutral: true } => nameof(HttpChain.IsApiVersionNeutral),
            { SunsetPolicy: not null } => nameof(HttpChain.SunsetPolicy),
            { DeprecationPolicy: not null } => nameof(HttpChain.DeprecationPolicy),
            _ => null
        };

        if (property is null)
            return;

        logger.LogWarning(
            "Endpoint '{Endpoint}' sets `HttpChain.{Property}`, which only Wolverine's native API versioning "
                + "(`UseApiVersioning()`) reads, so the Asp.Versioning integration (`UseAspVersioning()`) ignores it. "
                + "Declare versions with attributes such as [ApiVersion] and [ApiVersionNeutral], and sunset or "
                + "deprecation policies with `AddApiVersioning(options => options.Policies...)`.",
            chain.DisplayName, property);
    }

    // Asp.Versioning's HasApiVersion() and HasDeprecatedApiVersion() add the version to what the route reports, but
    // an endpoint that is mapped to versions, as this policy maps one with version attributes, serves only those
    private static void warnAboutUnservedVersions(HttpChain chain, IList<object> metadata, ILogger logger)
    {
        // Asp.Versioning ignores every version of a neutral endpoint, mapped or not
        if (metadata.OfType<IApiVersionNeutral>().Any())
            return;

        var providers = metadata.OfType<IApiVersionProvider>().ToList();
        var served = providers
            .Where(p => p.Options == ApiVersionProviderOptions.Mapped)
            .SelectMany(p => p.Versions)
            .ToHashSet();

        if (served.Count == 0)
            return;

        // A method can't have both attributes
        var advice = chain.Method.Method.IsDefined(typeof(MapToApiVersionAttribute), inherit: false)
            ? "Declare it with [ApiVersion] on the class and list it in the method's [MapToApiVersion] instead."
            : "Declare it with [ApiVersion] instead.";

        // An attribute can declare a version that its method is not mapped to, which is not a mistake
        foreach (var provider in providers.Where(p => p is not Attribute))
        {
            var (method, role) = provider.Options switch
            {
                ApiVersionProviderOptions.None => ("HasApiVersion", "supported"),
                ApiVersionProviderOptions.Deprecated => ("HasDeprecatedApiVersion", "deprecated"),
                _ => (null, null)
            };

            if (method is null)
                continue;

            foreach (var version in provider.Versions.Where(v => !served.Contains(v)))
            {
                logger.LogWarning(
                    "Endpoint '{Endpoint}' declares version {Version} with Asp.Versioning's `{Method}()`, but the "
                        + "Asp.Versioning integration (`UseAspVersioning()`) reads versions from attributes only. The "
                        + "version is reported as {Role}, but the endpoint does not answer requests for it. {Advice}",
                    chain.DisplayName, version, method, role, advice);
            }
        }
    }

    // Route grouping key: OrdinalIgnoreCase after trimming leading/trailing slashes. A null, empty,
    // or whitespace route — and the root route "/" — all normalize to the empty string.
    private static string normalizeRoute(string? rawRoutePattern) =>
        string.IsNullOrWhiteSpace(rawRoutePattern) ? string.Empty : rawRoutePattern.Trim('/');

    // Asp.Versioning's fluent calls throw unless the version set is already in the metadata, and a
    // ConfigureEndpoints() registered before UseAspVersioning() has already added its own
    private sealed class LeadingConventions(HttpChain chain) : IEndpointConventionBuilder
    {
        public void Add(Action<EndpointBuilder> convention) => chain.AddFirst(convention);

        public void Finally(Action<EndpointBuilder> finallyConvention) => chain.Finally(finallyConvention);
    }
}
