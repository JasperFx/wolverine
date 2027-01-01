# Multi-Tenancy and gRPC

::: tip
For an overview of multi-tenancy across all of Wolverine, see the [Multi-Tenancy Tutorial](/tutorials/multi-tenancy).
The equivalent feature for HTTP endpoints is described in [Multi-Tenancy and ASP.Net Core](/guide/http/multi-tenancy).
:::

::: info
Server-side tenant id detection for Wolverine.Grpc was added for
[GH-3368](https://github.com/JasperFx/wolverine/issues/3368). It mirrors the
`ITenantDetectionPolicies` API that Wolverine.HTTP has had since 1.7.0.
:::

The first part of any multi-tenancy approach in gRPC services is detecting which tenant should be
active for the current call. Wolverine.Grpc calls this "tenant id detection," and it works the same
way as [Wolverine.HTTP's version](/guide/http/multi-tenancy): you configure one or more detection
strategies, Wolverine weaves a detection step into the *generated* service wrapper for every
Wolverine-managed gRPC service (proto-first, code-first, and hand-written delegation wrappers
alike), and the detected tenant id:

1. Is assigned to the scoped `IMessageBus.TenantId` **before** the RPC forwards to
   `InvokeAsync`/`StreamAsync`, so the envelope carries the right tenant, and so does any
   Marten/Polecat tenant-scoped session the handler uses.
2. Declares the same `tenantId` code-generation variable that Marten's and Polecat's
   session-opening frames look for, so persistence middleware woven into the gRPC chain itself
   gets the tenant from the generated code, without relying on the ambient `IMessageContext`.

## Tenant Id Detection

Configure detection on `WolverineGrpcOptions.TenantId` inside `AddWolverineGrpc()`:

```csharp
builder.Services.AddWolverineGrpc(grpc =>
{
    // The tenant detection is fall through, so the first strategy
    // that finds anything wins!

    // Use the value of a named request metadata header
    // (matched case-insensitively)
    grpc.TenantId.IsRequestHeaderValue("tenant-id");

    // Detect the tenant id from an expected claim on the
    // authenticated ClaimsPrincipal of the current call
    grpc.TenantId.IsClaimTypeNamed("tenant-id");

    // If the tenant id cannot be detected otherwise, fall back
    // to a designated tenant id
    grpc.TenantId.DefaultIs("default_tenant");
});
```

The built-in strategies are:

| Strategy                          | Reads from                                                                                    |
|-----------------------------------|-----------------------------------------------------------------------------------------------|
| `IsRequestHeaderValue(headerKey)` | Inbound request metadata (`ServerCallContext.RequestHeaders`), case-insensitive               |
| `IsClaimTypeNamed(claimType)`     | The authenticated `ClaimsPrincipal` (`context.GetHttpContext().User`, where grpc-aspnetcore surfaces authentication results) |
| `DefaultIs(tenantId)`             | Nothing. It always returns the fallback value, so register it last.                           |

There are no gRPC equivalents of HTTP's route-argument, query-string, or sub-domain strategies,
because those concepts don't exist on a gRPC call. Metadata headers and claims are the usual carriers,
and anything else can be plugged in with a custom strategy.

## Trusting the `tenant-id` Header <Badge type="warning" text="7.0" />

Any gRPC client can put any value in a `tenant-id` metadata header. Since 7.0 (GH-5196), Wolverine does **not**
trust that header unless you say so: with no detection configured on `WolverineGrpcOptions.TenantId`, the header is
ignored, both by the generated service wrappers and by the runtime
[`WolverineGrpcServicePropagationInterceptor`](./client#envelope-header-propagation), and the call runs untenanted.

To read the tenant from the header, configure the detection explicitly, and refuse calls that carry none:

<!-- snippet: sample_grpc_trusting_the_tenant_id_header_explicitly -->
<a id='snippet-sample_grpc_trusting_the_tenant_id_header_explicitly'></a>
```cs
await using var host = await TenantDetectionHost.StartAsync(o =>
{
    // 7.0 ignores the client's tenant-id header unless you opt in. Name the header
    // explicitly, and refuse a call that carries none
    o.TenantId.IsRequestHeaderValue("tenant-id");
    o.TenantId.AssertExists();
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Wolverine.Grpc.Tests/MultiTenancy/tenant_detection_tests.cs#L256-L264' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_grpc_trusting_the_tenant_id_header_explicitly' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or, better when the caller is authenticated, take the tenant from a claim with `IsClaimTypeNamed(...)`.

Between your own services on a private network, you can trust the header again:

```csharp
builder.Services.AddWolverineGrpc(grpc =>
{
    // Trust the tenant-id header stamped by the Wolverine gRPC client,
    // the 6.x behavior
    grpc.TrustTenantIdHeader = true;
});
```

`TrustTenantIdHeader` is a `bool?`. Null, the default, means not trusted, and trusted after
`opts.RestoreV6Defaults()`. An explicit `true` or `false` wins over both.

## Zero-Config Default

When the header is trusted (`TrustTenantIdHeader`, above), you never configure `TenantId`, and
`WolverineGrpcOptions.PropagateEnvelopeHeaders` is `true` (its default), Wolverine automatically detects the tenant
from the `tenant-id` request metadata header. That's the same header that
[`AddWolverineGrpcClient<T>()`](./client)'s propagation interceptor stamps on outgoing calls from
`IMessageContext.TenantId`. So a gRPC call from one Wolverine service to another carries the tenant id with no other
server configuration:

```
caller handler (TenantId = "tenant1")
  → Wolverine gRPC client stamps 'tenant-id: tenant1' metadata
    → generated server wrapper detects it and sets bus.TenantId = "tenant1"
      → server handler + tenant-scoped sessions run as "tenant1"
```

Configuring any `TenantId` strategy yourself replaces the zero-config default (register
`grpc.TenantId.IsRequestHeaderValue("tenant-id")` yourself if you want it *in addition to* your
own strategies), and setting `PropagateEnvelopeHeaders = false` turns it off entirely.

Note that the zero-config default overlaps with the runtime
[`WolverineGrpcServicePropagationInterceptor`](./client#envelope-header-propagation), which, when the header is
trusted, also copies the `tenant-id` header onto the scoped `IMessageContext`. The two work together: the
interceptor covers *every* mapped gRPC service (including services Wolverine didn't generate)
at runtime, while the detection frame makes the tenant part of the generated code. There it's
visible in `codegen preview`, available to persistence frames as the `tenantId` variable, and
independent of the ambient message context.

## Custom Tenant Detection

For anything beyond headers and claims, implement `IGrpcTenantDetection`:

```csharp
public class MyCustomDetection : IGrpcTenantDetection
{
    // Return the tenant id, or null for "not found" so the
    // next strategy gets a chance
    public ValueTask<string?> DetectTenant(ServerCallContext context)
    {
        var value = context.RequestHeaders
            .FirstOrDefault(e => e.Key == "x-account-key")?.Value;

        return new ValueTask<string?>(value is null ? null : Lookup(value));
    }
}
```

and register it either as an instance or by type:

```csharp
builder.Services.AddWolverineGrpc(grpc =>
{
    // Direct instance
    grpc.TenantId.DetectWith(new MyCustomDetection());

    // Or by type — the instance is built from your application's
    // IoC container during bootstrapping, with singleton scoping
    grpc.TenantId.DetectWith<MyCustomDetection>();
});
```

## Requiring a Tenant Id

To make the tenant id mandatory, add `AssertExists()`:

```csharp
builder.Services.AddWolverineGrpc(grpc =>
{
    grpc.TenantId.IsRequestHeaderValue("tenant-id");
    grpc.TenantId.AssertExists();
});
```

When no strategy detects a tenant id, the generated service throws an `RpcException` with status
`InvalidArgument` and the detail message
`"No mandatory tenant id could be detected for this gRPC call"` before the call ever reaches a
Wolverine handler. `InvalidArgument` is the [canonical gRPC mapping](https://google.aip.dev/193)
of the **400 Bad Request** that Wolverine.HTTP's `AssertExists()` returns for the same condition:
the caller sent a structurally incomplete request. If your security model treats a missing tenant
as an authentication failure instead, skip `AssertExists()` and enforce the claim through ASP.NET
Core authorization, which shows up as `Unauthenticated`/`PermissionDenied`.

::: warning `AssertExists()` doesn't cover every method
The check is part of the detection, so `AssertExists()` does nothing without a strategy. You configure one yourself, or
Wolverine adds one for the `tenant-id` header when you [trust it](#trusting-the-tenant-id-header). A method without detection
doesn't have the check either. **Such a call isn't refused, and runs without a tenant**, unless it carries
a trusted `tenant-id` header. That goes for:

- a server-streaming method of a code-first contract
- any streaming method of a hand-written service class
- a method of a hand-written service class without a `CallContext` parameter
- a service that Wolverine maps without a generated wrapper, such as a concrete class over a proto-generated base class

Wolverine logs a warning for each of these when the application starts, and also if there is no strategy at all.
Where the tenant matters on one of these, enforce the claim through authorization, or read the tenant id from the
metadata of the call in an RPC method of your own. The message handler is too late: without detection it doesn't see the
tenant id that the caller sent, unless the header is trusted. With a strategy configured, every method of a proto-first stub
is covered.
:::

## Scope and Limitations

- Detection is woven into Wolverine-*generated* service wrappers only: proto-first stubs,
  code-first `[WolverineGrpcService]` contracts, and hand-written service classes that receive a
  generated delegation wrapper. Services you map directly with `MapGrpcService<T>()` (without a
  Wolverine wrapper) are still covered by the runtime propagation interceptor for the `tenant-id`
  header when [that header is trusted](#trusting-the-tenant-id-header), but don't run any of your detection
  strategies, so read the tenant yourself there
- For **hand-written** services, detection requires the RPC method to declare a
  `CallContext` parameter, because that's the only route to the underlying `ServerCallContext` and its
  request metadata. Methods without one fall back to the runtime interceptor, which only reads a trusted
  `tenant-id` header
- Code-first **server-streaming** methods, and the streaming methods of a hand-written class, return
  `IAsyncEnumerable<T>` directly and can't host the async detection step, so they fall back to the
  interceptor as well. The other code-first methods return `Task<TResponse>`, so detection is woven into them.
  Proto-first server-streaming, client-streaming, and bidirectional methods are fully covered,
  because every proto-first RPC shape ends with a `ServerCallContext` parameter, which is all detection
  needs
