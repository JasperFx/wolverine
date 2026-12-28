# HTTP API Versioning <Badge type="tip" text="5.36" />

Wolverine.Http provides native API versioning support that lets you evolve your HTTP services over time without
breaking existing clients. Versioned endpoints coexist at separate URL prefixes (e.g. `/v1/orders` and `/v2/orders`),
carry the correct OpenAPI metadata, and can emit RFC 9745 `Deprecation` and RFC 8594 `Sunset` response headers to
signal planned end-of-life to callers.

The feature depends on the `Asp.Versioning.Abstractions` NuGet package (10.x or 11.x) -- the thin, framework-neutral abstraction
layer. It does **not** require `Asp.Versioning.Http` (the ASP.NET Core-specific middleware pack). Wolverine drives
versioning entirely through its own `IHttpPolicy` pipeline, so there is no conflict with an existing
`AddApiVersioning()` registration, and no additional ASP.NET Core middleware is needed.

::: info
This release supports **URL-segment versioning** (e.g. `/v1/...`, `/v2/...`) and multi-version handlers
via repeated `[ApiVersion]` attributes or `[MapToApiVersion]`. See [Multi-version handlers](#multi-version-handlers).
:::

If you need the full `Asp.Versioning.Http` feature set -- its request-time matcher, version reporter, and
API explorer -- or you are migrating an existing Asp.Versioning integration to Wolverine, use the
`WolverineFx.Http.AspVersioning` bridge instead. See
[Asp.Versioning.Http Package Support](#asp-versioning-http-package-support).

## Quick Start

**1. Add the package** (if not already present via `WolverineFx.Http`):

```bash
dotnet add package Asp.Versioning.Abstractions
```

**2. Decorate your endpoint class or method:**

```csharp
using Asp.Versioning;
using Wolverine.Http;

[ApiVersion("1.0")]
public static class OrdersV1Endpoint
{
    [WolverineGet("/orders", OperationId = "OrdersV1Endpoint.Get")]
    public static OrdersV1Response Get() => new(["order-a", "order-b"]);
}

public record OrdersV1Response(IReadOnlyList<string> Orders);
```

**3. Enable versioning inside `MapWolverineEndpoints`:**

```csharp
app.MapWolverineEndpoints(opts =>
{
    opts.UseApiVersioning(v =>
    {
        // All options are optional — the defaults work out of the box.
        v.UnversionedPolicy = UnversionedPolicy.PassThrough;
    });
});
```

With these two pieces in place Wolverine will rewrite the route to `/v1/orders` and attach the appropriate
`ApiVersionMetadata` and OpenAPI group name automatically.

## Declaring Versions

### Attribute placement

Apply `[ApiVersion]` to the endpoint class or to the handler method. **Method-level wins over class-level:**
if both declare a version, the method attribute is used.

```csharp
// Class-level — all methods in this class are v2.
[ApiVersion("2.0")]
public static class OrdersV2Endpoint
{
    [WolverineGet("/orders")]
    public static OrdersV2Response Get() => new("ok", ["v2-a", "v2-b"]);
}
```

### Multi-version handlers

A single handler method can serve multiple API versions by repeating `[ApiVersion]` attributes either at the
method or class level. Wolverine expands the chain at bootstrap into one HTTP endpoint per declared version,
with the URL-segment prefix, sunset / deprecation policies, OpenAPI group name, and `ApiVersionMetadata`
applied per clone. Duplicate-route detection runs across the *expanded* set so two handlers serving the same
`(verb, route, version)` triple still fail fast with a descriptive error.

#### Method-level multi-version

```csharp
public static class OrdersHandler
{
    [WolverineGet("/orders")]
    [ApiVersion("1.0")]
    [ApiVersion("2.0")]
    public static OrdersResponse Get() => new(["a", "b"]);
}
```

This produces both `/v1/orders` and `/v2/orders` and registers both in the OpenAPI documents.

#### Class-level multi-version

```csharp
[ApiVersion("1.0", Deprecated = true)]
[ApiVersion("2.0")]
[ApiVersion("3.0")]
public static class CustomersEndpoint
{
    [WolverineGet("/customers")]
    public static CustomersResponse Get() => new(["alice", "bob"]);
}
```

Per-version deprecation propagates to the matching clone only: in this example `/v1/customers` carries the
`Deprecation` response header while `/v2/customers` and `/v3/customers` do not.

#### `[MapToApiVersion]` -- opt a method into a subset of class versions

When a class declares many versions but a particular method only applies to a subset, decorate the method
with `[MapToApiVersion]` instead of redeclaring `[ApiVersion]`:

```csharp
[ApiVersion("1.0")]
[ApiVersion("2.0")]
[ApiVersion("3.0")]
public static class CustomersEndpoint
{
    // Lives at /v2/customers/v2-only — v1 and v3 are NOT registered for this method.
    [WolverineGet("/customers/v2-only")]
    [MapToApiVersion("2.0")]
    public static CustomersResponse Get() => new(["v2-only"]);
}
```

Resolution rules:

- **Method-level `[ApiVersion]` overrides class-level entirely.** If both are present, only the method
  attribute is read; class-level versions are ignored for that method.
- **Method-level `[MapToApiVersion]` filters class-level versions.** Every version listed must also appear
  at class level, otherwise startup fails fast with an exception naming both the method and the class.
- **A method may not carry both `[ApiVersion]` and `[MapToApiVersion]`.** Pick one -- `[ApiVersion]` declares
  versions independently of the class, `[MapToApiVersion]` selects from them. Mixing the two on one method
  triggers a startup exception.

#### Per-version metadata semantics

When a chain is expanded into clones, every per-version policy is applied to its respective clone:

| Per-clone state | Source |
|---|---|
| `RoutePattern` | Rewritten with `UrlSegmentPrefix` for that clone's version |
| `ApiVersionMetadata` | Built per clone: `DeclaredApiVersions` is the single clone version; `SupportedApiVersions` and `DeprecatedApiVersions` are the union of all sibling clones at the same `(verb, route-without-version-prefix)` |
| `OperationId` | Inherited from the source chain plus a `_v{sanitised-version-string}` suffix -- every non-alphanumeric character is replaced with `_`, so `2.0` → `_v2_0` and date-based versions like `2024-01-01` → `_v2024_01_01` |
| `IEndpointGroupNameMetadata` | `OpenApi.DocumentNameStrategy(clone.ApiVersion)` |
| `DeprecationPolicy` | `[ApiVersion(..., Deprecated = true)]` for that version, or `Deprecate("X.Y")` from options |
| `SunsetPolicy` | `Sunset("X.Y")` from options |
| Response headers (`Deprecation`, `Sunset`, `Link`, `api-supported-versions`) | Per the policies attached to that clone |
| `Endpoint.Metadata` `[ApiVersion]` / `[MapToApiVersion]` | Filtered to only the clone's own version -- sibling-version attributes are scrubbed so OpenAPI tooling reports each clone as implementing exactly one declared version |

### Marking a version as deprecated via attribute

The `Deprecated` property on `[ApiVersion]` is honoured and will automatically attach a deprecation policy to
the chain:

```csharp
[ApiVersion("1.0", Deprecated = true)]
public static class LegacyOrdersEndpoint
{
    [WolverineGet("/orders")]
    public static OrdersV1Response Get() => new([]);
}
```

When this attribute is present, Wolverine emits a `Deprecation: true` response header (RFC 9745) and marks the
OpenAPI operation as deprecated without any additional configuration.

## URL-Segment Versioning

### Default behaviour

By default, Wolverine prepends `v{major}` to every versioned route. Given `[ApiVersion("2.0")]` and the route
`/orders`, the live URL becomes `/v2/orders`.

### Customising the URL segment prefix

The prefix template is controlled by `UrlSegmentPrefix` (default `"v{version}"`). The `{version}` token is
**required** -- omitting it causes a startup exception (see [Troubleshooting](#troubleshooting)):

```csharp
opts.UseApiVersioning(v =>
{
    // Changes /v2/orders → /api/v2/orders
    v.UrlSegmentPrefix = "api/v{version}";
});
```

Set `UrlSegmentPrefix = null` to disable URL-segment versioning entirely. In that case the original route is
kept unchanged and no prefix is injected.

### Version format in the URL

The `UrlSegmentVersionFormatter` callback controls how an `ApiVersion` is turned into the string substituted
into the prefix. The default formats `ApiVersion(2, 0)` as `"2"` (major-only), giving clean URLs like `/v2/`.

Override it to emit `major.minor` format:

```csharp
opts.UseApiVersioning(v =>
{
    // Produces /v2.0/orders instead of /v2/orders
    v.UrlSegmentVersionFormatter = apiVersion =>
        apiVersion.MajorVersion.HasValue
            ? $"{apiVersion.MajorVersion}.{apiVersion.MinorVersion ?? 0}"
            : apiVersion.ToString();
});
```

For date-based versions where `MajorVersion` is `null`, the default formatter falls back to `ApiVersion.ToString()`,
which may include hyphens (e.g. `2024-01-01`). Override the formatter if your URL scheme needs a different shape.

## Unversioned-Endpoint Policy

When `UseApiVersioning` is active, every endpoint that lacks an `[ApiVersion]` attribute is subject to the
`UnversionedPolicy`. Three behaviours are available:

| Policy | Behaviour |
|---|---|
| `PassThrough` *(default)* | Unversioned endpoints stay at their declared route with no version metadata. They coexist alongside versioned endpoints. |
| `RequireExplicit` | Bootstrap throws an `InvalidOperationException` if any endpoint is missing `[ApiVersion]`. Recommended for greenfield APIs that should be fully versioned from day one. |
| `AssignDefault` | All unversioned endpoints are silently promoted to `DefaultVersion`. Set `DefaultVersion` when using this mode. |

```csharp
// RequireExplicit — every endpoint must carry [ApiVersion]
opts.UseApiVersioning(v =>
{
    v.UnversionedPolicy = UnversionedPolicy.RequireExplicit;
});

// AssignDefault — migrate an existing unversioned API to a v1 baseline
opts.UseApiVersioning(v =>
{
    v.UnversionedPolicy = UnversionedPolicy.AssignDefault;
    v.DefaultVersion = new ApiVersion(1, 0);
});
```

## Version-Neutral Endpoints <Badge type="tip" text="5.36" />

Some endpoints -- health checks, webhooks, metrics, infrastructure utilities -- are intentionally outside the
versioning lifecycle. Mark them with `[ApiVersionNeutral]` to opt out explicitly:

- The chain keeps its declared route -- no `/v1`, `/v2`, etc. prefix is injected.
- No `Deprecation`, `Sunset`, `Link`, or `api-supported-versions` headers are emitted.
- The chain is excluded from duplicate-detection on the version axis (a neutral chain at the same
  `(verb, route)` as a versioned chain does **not** collide).
- The chain satisfies `UnversionedPolicy.RequireExplicit` -- neutrality is treated as an explicit choice,
  not a missing annotation.

### Class-level neutrality

```csharp
[ApiVersionNeutral]
public static class HealthCheckEndpoint
{
    [WolverineGet("/health")]
    public static HealthCheckResponse Get() => new("ok");
}
```

### Method-level neutrality

A single utility method on an otherwise versioned controller can opt out without affecting its siblings.
Method-level `[ApiVersionNeutral]` overrides the class-level `[ApiVersion]` for that method only:

```csharp
[ApiVersion("1.0")]
public static class CustomersEndpoint
{
    // Versioned at v1.0, lives at /v1/customers
    [WolverineGet("/customers")]
    public static CustomerList GetCustomers() => /* ... */;

    // Version-neutral; lives at /customers/ping with no version-related headers
    [ApiVersionNeutral]
    [WolverineGet("/customers/ping")]
    public static string Ping() => "pong";
}
```

Combining `[ApiVersion]` and `[ApiVersionNeutral]` on **the same target** (same method or same class) is
contradictory and fails fast at startup with an `InvalidOperationException`.

### OpenAPI integration

Neutral chains receive `Asp.Versioning.ApiVersionMetadata.Neutral` (so `IsApiVersionNeutral` is `true` on
the metadata), but they deliberately get no `IEndpointGroupNameMetadata`. Without a group name they do not
match the default Swashbuckle partitioning (`api.GroupName == doc`), so by default they will not appear in
any versioned document.

#### Recommended: surface neutral endpoints only in a dedicated `default` document

The conservative default -- and the pattern the WolverineWebApi sample uses -- is to keep a separate
`default` Swagger document for unversioned/neutral endpoints and route them there only.

Note: chains that pass through `UnversionedPolicy.PassThrough` (no `[ApiVersion]`, not `[ApiVersionNeutral]`)
also land in `default` since they share the null `GroupName` with neutral chains, so the predicate below
treats both alike:

```csharp
builder.Services.AddSwaggerGen(x =>
{
    x.SwaggerDoc("default", new OpenApiInfo { Title = "Internal & Neutral", Version = "default" });
    x.SwaggerDoc("v1", new OpenApiInfo { Title = "API v1", Version = "v1" });
    x.SwaggerDoc("v2", new OpenApiInfo { Title = "API v2", Version = "v2" });

    // Neutral chains have no GroupName — show them only in the "default" document.
    x.DocInclusionPredicate((docName, api) =>
        (docName == "default" && api.GroupName is null) || api.GroupName == docName);

    x.OperationFilter<WolverineApiVersioningSwaggerOperationFilter>();
});
```

This keeps `/swagger/v1` and `/swagger/v2` clean: only endpoints that explicitly belong to a public
version appear there. Health checks, webhook receivers, internal admin endpoints, and other neutral
chains stay out of the consumer-facing contract.

#### Alternative: include neutral endpoints in every versioned document

If a neutral endpoint really is part of every public version's contract (a global ping or `/whoami`
endpoint, for example), broaden the predicate to include neutral chains in every doc as well:

```csharp
x.DocInclusionPredicate((docName, api) =>
    api.GroupName is null || api.GroupName == docName);
```

Trade-off: every neutral endpoint will now appear in **every** versioned document. That is rarely what
you want for things like webhook receivers or internal-only endpoints, since publishing them in `v1` and
`v2` invites consumers to call them under those versions and creates an implicit compatibility promise
you did not intend to make. Prefer the `default`-only pattern unless you are certain the endpoint is a
true cross-version concern.

#### Combining the two

You can mix both: surface most neutral endpoints in `default` only, and use a per-endpoint convention
(for instance, an attribute or a marker tag) to selectively include the genuinely cross-version ones in
every document. The `DocInclusionPredicate` receives the full `ApiDescription`, so you can branch on
metadata you attach yourself.

## Sunset and Deprecation Policies

Beyond the attribute-driven `Deprecated = true` flag, you can configure per-version sunset and deprecation
policies with dates and RFC 8288 link references directly in the options:

```csharp
opts.UseApiVersioning(v =>
{
    // Announce that v1.0 is deprecated as of a specific date with a migration link.
    v.Deprecate("1.0")
        .On(DateTimeOffset.Parse("2026-12-31T00:00:00Z"))
        .WithLink(new Uri("https://example.com/migration-guide"));

    // Announce that v3.0 will sunset (be removed) on a future date.
    v.Sunset("3.0")
        .On(DateTimeOffset.Parse("2027-01-01T00:00:00Z"))
        .WithLink(new Uri("https://example.com/migrate-from-v3"), "Migration guide", "text/html");
});
```

### Response headers

When a versioned endpoint is matched, Wolverine emits response headers according to the applicable RFCs:

| Header | RFC | When emitted |
|---|---|---|
| `api-supported-versions` | n/a | All versioned endpoints (toggleable via `EmitApiSupportedVersionsHeader`) |
| `Deprecation` | RFC 9745 | Endpoints with a deprecation policy |
| `Sunset` | RFC 8594 | Endpoints with a sunset date configured |
| `Link` | RFC 8288 | Endpoints with link references on either policy |

Headers are emitted on **every framework-produced response**, regardless of HTTP status code. That
includes:

- 2xx success responses
- 4xx responses returned via `Results.NotFound()`, `Results.Unauthorized()`, etc.
- 400 validation `ProblemDetails` responses produced by FluentValidation or DataAnnotations middleware
- Middleware short-circuits that return an `IResult` (e.g. an authentication guard returning `Results.Unauthorized()`)

Internally, Wolverine registers the headers via `HttpResponse.OnStarting(...)` from the very first
frame of the chain's middleware list, so emission is correct even when a downstream frame returns
out of the generated handler before the success path completes.

::: warning Exception path is out of scope
Responses produced by the global ASP.NET Core exception handler (e.g. an unhandled exception caught
by `UseExceptionHandler` or `UseDeveloperExceptionPage`) bypass the chain's pipeline entirely, so the
versioning headers are **not** emitted on those responses. If you need them on 5xx, attach a small
ASP.NET Core middleware on the exception path that reads the matched endpoint's
`ApiVersionEndpointHeaderState` metadata and delegates header emission to the registered
`ApiVersionHeaderWriter` so the source of truth (RFC formatting, options toggles) stays in one place:

```csharp
using Microsoft.Extensions.DependencyInjection;

app.Use(async (ctx, next) =>
{
    ctx.Response.OnStarting(static state =>
    {
        var c = (HttpContext)state;
        if (c.Response.StatusCode < 500) return Task.CompletedTask;

        var endpointState = c.GetEndpoint()?.Metadata.GetMetadata<ApiVersionEndpointHeaderState>();
        if (endpointState is null) return Task.CompletedTask;

        var writer = c.RequestServices.GetRequiredService<ApiVersionHeaderWriter>();
        writer.WriteVersioningHeadersTo(c, endpointState);
        return Task.CompletedTask;
    }, ctx);
    await next();
});
```
:::

Toggle the headers globally:

```csharp
opts.UseApiVersioning(v =>
{
    v.EmitApiSupportedVersionsHeader = false; // suppress the supported-versions header
    v.EmitDeprecationHeaders = false;          // suppress Deprecation/Sunset/Link headers
});
```

## OpenAPI Integration

Wolverine attaches two pieces of metadata to every versioned chain during bootstrapping:

- `IEndpointGroupNameMetadata` -- the document name string (e.g. `"v1"`, `"v2"`) used by Swashbuckle, Scalar,
  and Microsoft.AspNetCore.OpenApi to partition the OpenAPI output.
- `Asp.Versioning.ApiVersionMetadata` -- the typed version model consumed by `Asp.Versioning.Http` tooling if
  it is also present in the application.

### Customising the document name strategy

The default strategy maps `ApiVersion(2, 0)` → `"v2"`. Override it via:

```csharp
opts.UseApiVersioning(v =>
{
    // Use "api-v2" as the Swashbuckle document name for version 2.x
    v.OpenApi.DocumentNameStrategy = apiVersion =>
        apiVersion.MajorVersion.HasValue
            ? $"api-v{apiVersion.MajorVersion}"
            : apiVersion.ToString();
});
```

### Swashbuckle multi-document setup

Register one `SwaggerDoc` per version. Use `DocInclusionPredicate` to route each endpoint to the correct document
via the group name Wolverine has set. Register `WolverineApiVersioningSwaggerOperationFilter` to surface sunset
and deprecation state in the OpenAPI output:

```csharp
builder.Services.AddSwaggerGen(x =>
{
    x.SwaggerDoc("v1", new OpenApiInfo { Title = "API v1", Version = "v1" });
    x.SwaggerDoc("v2", new OpenApiInfo { Title = "API v2", Version = "v2" });

    // Route each endpoint to the document whose name matches the endpoint group name.
    x.DocInclusionPredicate((doc, api) => api.GroupName == doc);

    // Surfaces deprecation / sunset state in the OpenAPI output.
    x.OperationFilter<WolverineApiVersioningSwaggerOperationFilter>();
});
```

`WolverineApiVersioningSwaggerOperationFilter` is **not distributed as a NuGet library**. Copy it from the sample
app (`src/Http/WolverineWebApi/ApiVersioning/WolverineApiVersioningSwaggerOperationFilter.cs`) into your own
project and register it as shown above.

### SwaggerUI version dropdown

Use `DescribeWolverineApiVersions()` to enumerate the discovered versions and wire each into the SwaggerUI
endpoint list:

```csharp
app.UseSwagger();
app.UseSwaggerUI(c =>
{
    // Wire in non-versioned endpoints under a "default" document if you have them.
    c.SwaggerEndpoint("/swagger/default/swagger.json", "default");

    foreach (var description in app.DescribeWolverineApiVersions())
    {
        c.SwaggerEndpoint(
            $"/swagger/{description.DocumentName}/swagger.json",
            description.DisplayName);
    }
});
```

`DescribeWolverineApiVersions()` returns an empty list when versioning is not configured or no versioned
endpoints have been discovered, so the loop is always safe to call.

### Scalar integration

Scalar follows the same pattern. Register one document per version, then iterate `DescribeWolverineApiVersions()`:

```csharp
app.MapScalarApiReference(opts =>
{
    opts.Title = "My API";
    foreach (var description in app.DescribeWolverineApiVersions())
        opts.AddDocument(description.DocumentName, description.DisplayName);
});
```

### Microsoft.AspNetCore.OpenApi

When using the built-in `Microsoft.AspNetCore.OpenApi` package, Wolverine's group name is surfaced as
`ApiDescription.GroupName` in `ApiDescriptionGroupCollection`. The standard ASP.NET Core document filter
mechanism can be used to partition endpoints by group name in exactly the same way as Swashbuckle's
`DocInclusionPredicate`.

## Troubleshooting

**`UrlSegmentPrefix` is set but the route is unchanged.**
Check that the prefix string contains the literal `{version}` token. If no `{version}` is present and there are
versioned endpoints, Wolverine throws at startup:

> `WolverineApiVersioningOptions.UrlSegmentPrefix is set to 'myprefix' which does not contain the required '{version}' token. ... Set UrlSegmentPrefix to null to disable URL-segment versioning, or include '{version}' in the prefix template.`

**All my existing endpoints stopped resolving after I turned on `RequireExplicit`.**
`RequireExplicit` means every endpoint, including infrastructure or health-check endpoints discovered by Wolverine's
assembly scan, must carry `[ApiVersion]`. Switch to `PassThrough` (the default) for any endpoints that should
remain unversioned, or add the attribute. The exception message lists the offending endpoint by its display name.

**Multiple `[ApiVersion]` attributes on the same method.**
Wolverine expands the chain at bootstrap into one HTTP endpoint per declared version. See
[Multi-version handlers](#multi-version-handlers). Duplicate detection still applies across the expanded set
and rejects any `(verb, route, version)` triple that appears more than once.

**`[MapToApiVersion]` lists a version that the class does not declare.**
Startup throws an `InvalidOperationException` naming both the method and the declaring class. Add the missing
version to the class-level `[ApiVersion]` list, or remove it from `[MapToApiVersion]`.

**Both `[ApiVersion]` and `[MapToApiVersion]` on the same method.**
Startup throws. Use only one: `[ApiVersion]` declares versions independently of the class; `[MapToApiVersion]`
selects from class-level versions.

## Asp.Versioning.Http Package Support <Badge type="tip" text="6.17" />

Everything above is Wolverine's **native** versioning, which depends only on `Asp.Versioning.Abstractions`
and supports URL-segment versioning with minimal runtime overhead. If you'd prefer to version your
endpoints using [`Asp.Versioning.Http`](https://github.com/dotnet/aspnet-api-versioning) or are migrating
an existing Asp.Versioning codebase, Wolverine offers a dedicated `WolverineFx.Http.AspVersioning` bridge
package to support that integration. Read [Differences from a minimal API](#differences-from-a-minimal-api)
before you migrate.

::: warning
This integration currently requires **.NET 10 or later** -- the `WolverineFx.Http.AspVersioning` package
targets `net10.0` only.
:::

::: tip Prefer native versioning unless you need the full Asp.Versioning feature set
`Asp.Versioning.Http` registers a request-time `ApiVersionMatcherPolicy` and wraps every matched
endpoint's delegate with response decorators, so it carries real per-request cost. Wolverine's native
[`UseApiVersioning`](#quick-start) does not register the `Asp.Versioning.Http` runtime stack, so it
generally performs better and should be favored by teams that do not require full Asp.Versioning
functionality.
:::

### Decision Matrix

|                     | Native `UseApiVersioning()`                     | Bridge `UseAspVersioning()`                          |
|---------------------|-------------------------------------------------|------------------------------------------------------|
| Dependency          | `Asp.Versioning.Abstractions` only              | full `Asp.Versioning.Http`                           |
| Target frameworks   | net10.0 / net11.0                               | **net10.0 only**                                     |
| Version readers     | URL-segment only                                | query, header, media-type, URL-segment, combined     |
| URL-segment routes  | auto-rewrites `/orders` → `/v1/orders`          | you author `{version:apiVersion}` (no auto prefix)   |
| Runtime cost        | no request-time matcher or response decorators  | Asp.Versioning matcher policy + response decorators  |
| Configured via      | `opts.UseApiVersioning(v => …)`                 | your own `AddApiVersioning(…)`                       |

In short: prefer native for URL-segment versioning at the lowest overhead; reach for
the bridge when you need header/query/media-type readers, or when you want Asp.Versioning's own request
matching, error responses and version reporting for your Wolverine endpoints.

### Basic Usage

**1. Install the package:**

```bash
dotnet add package WolverineFx.Http.AspVersioning
```

**2. Register Asp.Versioning and enable the bridge.** Unlike native versioning, you register
`AddApiVersioning(...)` yourself -- the bridge delegates entirely to *your* Asp.Versioning configuration
(version reader, reporting, sunset policies, and so on):

```csharp
using Wolverine.Http.AspVersioning;

// Your own Asp.Versioning configuration — reader, reporting, defaults, etc.
builder.Services.AddApiVersioning(options =>
{
    options.ReportApiVersions = true;
});

builder.Services.AddWolverineHttp();

// ...

app.MapWolverineEndpoints(opts => opts.UseAspVersioning());
```

::: warning
Wolverine will throw an exception if `UseApiVersioning()` and `UseAspVersioning()` are both used in
the same application -- choose one or the other.
:::

**3. Version your endpoints with the usual attributes.** The bridge understands `[ApiVersion]`,
`[MapToApiVersion]`, `[AdvertiseApiVersions]`, and `[ApiVersionNeutral]` with the same
method-overrides-class precedence as native versioning:

```csharp
[ApiVersion("1.0")]
public static class OrdersV1Endpoint
{
    [WolverineGet("/orders")]
    public static OrdersV1Response Get() => new(["order-a", "order-b"]);
}

[ApiVersion("2.0")]
public static class OrdersV2Endpoint
{
    // Same route as v1 — Asp.Versioning selects between them by the requested version.
    [WolverineGet("/orders")]
    public static OrdersV2Response Get() => new("ok", ["v2-a", "v2-b"]);
}
```

With this configuration `GET /orders?api-version=1.0` reaches the v1 endpoint and
`GET /orders?api-version=2.0` reaches the v2 endpoint.

### Naming an API <Badge type="tip" text="7.5" />

A minimal API usually declares one version set for a whole API, with `app.NewVersionedApi("Orders")`. The
bridge treats every route on its own until you tell it which API the endpoints belong to. Name the API with
`[ApiName]` on the endpoint class:

```csharp
[ApiName("Orders")]
[ApiVersion("1.0")]
public static class OrdersV1Endpoint
{
    [WolverineGet("/orders")]
    public static OrdersV1Response Get() => new(["order-a", "order-b"]);
}
```

or for every endpoint in a namespace and its child namespaces:

```csharp
app.MapWolverineEndpoints(opts =>
{
    opts.UseAspVersioning(versioning =>
    {
        versioning.ApiName("Orders", forEndpointsInNamespace: "MyApp.Orders");
    });
});
```

As with [route prefixes](/guide/http/routing#route-prefixes), the attribute wins over a namespace, and the
most specific (longest) matching namespace wins over the others. Names are compared without regard to case.

Naming an API does three things to its versioned endpoints:

- **Policies keyed by the name apply**, such as `options.Policies.Sunset("Orders")`.
- **Every route reports all of the API's versions** in `api-supported-versions` and
  `api-deprecated-versions`. A version the route declares itself keeps its role there: if `/orders`
  deprecates 1.0, it reports 1.0 as deprecated even when another route of the API still supports it.
- **The endpoints get an OpenAPI tag** with the name, as they do with `NewVersionedApi("Orders")`.

It does not change which versions a route serves. An endpoint with no version attributes stays unversioned,
named or not. The versioned endpoints on one route have to agree on the name, or Wolverine throws an
[`InvalidApiVersioningException`](/errors/invalid-api-versioning-exception) at startup.

::: warning
If you set `AssumeDefaultVersionWhenUnspecified` together with `CurrentImplementationApiVersionSelector` or
`LowestImplementedApiVersionSelector`, naming an API can change where a request **without a version** goes.
Asp.Versioning's selectors choose from every version the route reports, so they can pick one that only another
route of the API serves, and the request gets a 400. The same happens with `NewVersionedApi()`. The default
selector, which always picks `DefaultApiVersion`, is not affected.
:::

### Differences from a minimal API

The bridge reads versions from attributes only, and builds one `ApiVersionSet` for each route. All of the
endpoints on a route share its set, whatever their HTTP verb. Asp.Versioning's request matching, errors and
headers then behave as they do for a minimal API that declares its sets that way, except for these
differences:

- **Without an API name, version reporting is per route and named policies do not apply.** The headers list
  the versions declared on the requested route only, and a policy such as
  `options.Policies.Sunset("Orders")` is never matched to a Wolverine endpoint.
  [Name the API](#naming-an-api), or key the policy by version: `options.Policies.Sunset(new ApiVersion(1.0))`.
- **With an API name, every route reports the same API-wide versions**, apart from the roles it declares
  itself. In a minimal API that declares versions on the endpoints of a `NewVersionedApi()`, what a route
  reports can depend on the order the endpoints are registered in.
- **Fluent version declarations are not supported.** Do not call Asp.Versioning's endpoint conventions, such
  as `HasApiVersion(2.0)`, on a chain in `ConfigureEndpoints()`. On an endpoint that also has version
  attributes, the version is reported as supported but requests for it are rejected. Wolverine logs a warning at
  startup naming the endpoint and the version. <Badge type="tip" text="7.5" />

Wolverine's own `HttpChain.ApiVersion`, `IsApiVersionNeutral`, `SunsetPolicy` and `DeprecationPolicy`
properties belong to native versioning. Setting one of them, directly or through `HasApiVersion()` or
`MarkDeprecated()`, does nothing when the bridge is enabled, so Wolverine logs a warning at startup naming
the endpoint and the property. <Badge type="tip" text="7.5" /> Use the versioning attributes instead, and
`AddApiVersioning(options => options.Policies...)` for sunset and deprecation policies.

### URL-segment versioning

URL-segment versioning works exactly as it does in a vanilla Asp.Versioning minimal API: author the
version as a `{version:apiVersion}` route parameter and configure a URL-segment (or combined) reader via
`AddApiVersioning`. Unlike native versioning, the bridge does **not** synthesize a `/v1/` prefix -- you
write the segment yourself, and endpoints declaring different versions share the one template:

```csharp
[ApiVersion("1.0")]
public static class OrdersV1Endpoint
{
    [WolverineGet("/v{version:apiVersion}/orders")]
    public static OrdersV1Response Get() => new(["order-a", "order-b"]);
}

[ApiVersion("2.0")]
public static class OrdersV2Endpoint
{
    [WolverineGet("/v{version:apiVersion}/orders")]
    public static OrdersV2Response Get() => new("ok", ["v2-a", "v2-b"]);
}
```

`GET /v1/orders` reaches the v1 endpoint and `GET /v2/orders` the v2 endpoint. Set
`AddApiExplorer(o => o.SubstituteApiVersionInUrl = true)` to render concrete versions (`/v1/orders`) in
the generated OpenAPI documents.

### OpenAPI

Asp.Versioning's API explorer is offered as a separate package (`Asp.Versioning.Mvc.ApiExplorer`)
and is not included as a dependency of `WolverineFx.Http.AspVersioning`. Once added to your project,
it can be configured exactly as if you were building a minimal API. For example:

```csharp
builder.Services
    .AddApiVersioning(options => options.ReportApiVersions = true)
    .AddApiExplorer(options =>
    {
        options.GroupNameFormat = "'v'VVV";
        options.SubstituteApiVersionInUrl = false;
    });
```

To generate the documents with `Microsoft.AspNetCore.OpenApi`, add the `Asp.Versioning.OpenApi` package too. Call
its `AddOpenApi()` on the versioning builder, in place of `builder.Services.AddOpenApi()`, and
`WithDocumentPerVersion()` where the documents are mapped: <Badge type="tip" text="7.5" />

```csharp
builder.Services
    .AddApiVersioning()
    .AddApiExplorer(options => options.GroupNameFormat = "'v'VVV")
    .AddOpenApi();

// ...

app.MapWolverineEndpoints(opts => opts.UseAspVersioning());
app.MapOpenApi().WithDocumentPerVersion();
```

This serves one document per API version, named by `GroupNameFormat`: `/openapi/v1.json`, `/openapi/v2.json` and so
on. When the application is built with `<GenerateDocumentationFile>true</GenerateDocumentationFile>`, the summaries,
remarks and parameter descriptions in your endpoints' XML comments are added to the documents.

::: warning
Before Wolverine 7.5, the document request fails with a `NullReferenceException` in `XmlCommentsTransformer` when the
XML comments are present and an endpoint takes a `PageRequest`, uses `[ConditionalRequest]` or `[ValidateOnly]`, binds a
strong-typed identifier from the query string or a header, or has an `After` method that reads one of either.
:::

::: warning
Do not mix in the native [document-name strategy](#openapi-integration) or `DescribeWolverineApiVersions()`;
those belong to the native versioning path described above.
:::
