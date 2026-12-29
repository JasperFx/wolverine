# Typed gRPC Clients

`AddWolverineGrpcClient<T>()` is a thin Wolverine-flavored wrapper over the Microsoft gRPC client factory
(`Grpc.Net.ClientFactory.AddGrpcClient<T>()`). It layers three conveniences onto the standard path without
replacing it:

1. **Envelope-header propagation** -- a call from a message handler carries that message's `correlation-id`,
   `tenant-id`, `parent-id`, `conversation-id` and `id`. Other calls carry
   [fewer of them](#envelope-header-propagation). The wire vocabulary is the same [`EnvelopeConstants`](https://github.com/JasperFx/wolverine/blob/main/src/Wolverine/EnvelopeConstants.cs)
   every other Wolverine transport uses, so a call routed through the gRPC client preserves the same
   correlation identity a message-bus hop would.
2. **`RpcException` → typed-exception translation** -- the client-side inverse of
   [`WolverineGrpcExceptionInterceptor`](./errors). An inbound `RpcException` with `StatusCode.NotFound`
   surfaces as `KeyNotFoundException`, `InvalidArgument` as `ArgumentException`, and so on -- with the
   original `RpcException` preserved on `InnerException` so rich error details (trailers, status-detail
   payloads) are never lost.
3. **Uniform registration for both contract styles** -- a single entry point handles
   `protobuf-net.Grpc` code-first `[ServiceContract]` interfaces *and* proto-first `Grpc.Tools`-generated
   concrete clients. Wolverine detects the style automatically and routes each through the correct
   substrate.

::: tip Still-supported alternative
Raw `GrpcChannel` + generated stubs -- the pattern used by the samples in this section -- remains a
first-class path. `AddWolverineGrpcClient<T>()` is adoption-driven sugar, not a replacement. If a
`GrpcChannel` in `Program.cs` works for your project, you can keep it.
:::

## Registration

Call `AddWolverineGrpcClient<T>()` against an `IServiceCollection` and set, at a minimum, the
`Address`. The extension returns a `WolverineGrpcClientBuilder` that exposes further configuration
without revealing which substrate was chosen:

```csharp
builder.Services.AddWolverineGrpcClient<IPingService>(o =>
{
    o.Address = new Uri("https://ponger.example");
});
```

From there, inject the typed client into any Wolverine handler, minimal-API endpoint, or background
service the same way you would a generated client:

```csharp
public static async Task<PongReply> Handle(PingRequest request, IPingService ping, CancellationToken ct)
{
    return await ping.Ping(request);
}
```

::: info
Both kinds of typed client are registered through a factory lambda, which Wolverine's code generation
can't build inline, so a handler that takes one has to resolve it through
[service location](/guide/codegen). `AddWolverineGrpcClient<T>()` opts the client into that for you --
there's no need to call `opts.CodeGeneration.AlwaysUseServiceLocationFor<T>()` yourself, even with the
default `ServiceLocationPolicy.NotAllowed` in effect.
:::

### Code-first vs proto-first

`IsCodeFirstContract` classifies `TClient` by whether it is an interface decorated with
`[ServiceContract]` (the `protobuf-net.Grpc` convention). The two cases route differently:

| Kind         | Detected when `TClient` is…                                | Substrate                                                         |
|--------------|------------------------------------------------------------|-------------------------------------------------------------------|
| `CodeFirst`  | an interface with `[ServiceContract]`                      | Wolverine's own channel factory (`WolverineGrpcCodeFirstChannelFactory`) |
| `ProtoFirst` | a concrete class (e.g. the generated `Greeter.GreeterClient`) | `Grpc.Net.ClientFactory.AddGrpcClient<T>()` (Microsoft's factory)    |

Proto-first registrations also expose the underlying `IHttpClientBuilder` via
`builder.HttpClientBuilder` so you can wire Polly, `IHttpMessageHandlerBuilderFilter`, or any other
`IHttpClientFactory` extension point. Code-first registrations do not ride on `IHttpClientFactory`,
so `builder.HttpClientBuilder` is `null` -- use `ConfigureChannel` instead.

### The address is required

`WolverineGrpcClientOptions.Address` is intentionally nullable at the type level so the builder can
compose across multiple `Configure(...)` calls. Resolution-time validation throws a clear
`InvalidOperationException` if it was never set by the time a client is pulled out of the container,
naming the contract type. This mirrors the server-side AIP-193 mapping philosophy -- loud, early
errors over silent misconfiguration.

## Envelope-header propagation

`WolverineGrpcClientPropagationInterceptor` runs on every call shape (unary, server-streaming,
client-streaming, duplex-streaming, blocking unary). It reads the `IMessageContext` of the scope the client
was resolved from, and stamps these envelope identifiers onto the outgoing call's `Metadata`:

| Header             | Source                                     |
|--------------------|--------------------------------------------|
| `correlation-id`   | `IMessageContext.CorrelationId`            |
| `tenant-id`        | `IMessageContext.TenantId`                 |
| `id`               | `IMessageContext.Envelope.Id`              |
| `parent-id`        | `IMessageContext.Envelope.ParentId`        |
| `conversation-id`  | `IMessageContext.Envelope.ConversationId`  |

What a call sends depends on where its client came from:

| The client comes from                                    | Headers stamped                                      |
|----------------------------------------------------------|------------------------------------------------------|
| a message handler's parameter                            | all five, where the message has them                 |
| another scope, such as an HTTP request or one you create | `correlation-id`, and `tenant-id` if a tenant is set |
| a singleton, such as a `BackgroundService`               | `correlation-id` only                                |

Outside a handler, `correlation-id` starts as the current trace's root id, or a new GUID. Nothing is
stamped when Wolverine is not registered.

A singleton's client doesn't know about the current message, even when a handler calls that singleton. Take
the client as a parameter of the handler instead. To send a tenant from a singleton, set the `tenant-id`
header on the call, or create a scope, set `IMessageContext.TenantId` in it and resolve the client from that
scope.

The design notes worth knowing:

- The interceptor **never overwrites** a header the caller stamped themselves. Per-call
  `Metadata` passed through `CallOptions` wins. This keeps explicit overrides (e.g. impersonating
  a specific tenant for a background job) idiomatic.
- Propagation can be **disabled per client** by setting
  `WolverineGrpcClientOptions.PropagateEnvelopeHeaders = false`. Rarely needed, but occasionally
  useful when the server is a third-party service that does not understand Wolverine's metadata
  vocabulary.

```csharp
builder.Services.AddWolverineGrpcClient<IPingService>(o =>
{
    o.Address = new Uri("https://ponger.example");
    o.PropagateEnvelopeHeaders = false; // opt out
});
```

On the server side of a Wolverine→Wolverine hop, propagation is fully **round-trip** -- two
complementary server-side mechanisms read the stamped headers back in:

1. `WolverineGrpcServicePropagationInterceptor` (registered automatically by `AddWolverineGrpc()`)
   reads the `correlation-id` header, and the `tenant-id` header when
   [it is trusted](./multi-tenancy#trusting-the-tenant-id-header) (not by default since 7.0), off the inbound call
   and applies them to the ambient `IMessageContext` before the service method runs. Only those two identifiers round-trip
   this way -- `parent-id` and `conversation-id` live on an `Envelope`, and there is no envelope yet
   at this point in the pipeline (`IMessageContext.Envelope` is null outside of message handling).
   Once the service method calls `Bus.InvokeAsync(...)`, Wolverine copies the now-set
   `CorrelationId`/`TenantId` onto the freshly created envelope automatically, and Marten/Polecat
   tenant-scoped session frames pick it up the same way they would for any other transport -- no
   further wiring needed.
2. For the tenant id specifically, Wolverine-generated gRPC service wrappers additionally run
   [server-side tenant id detection](./multi-tenancy) as part of the generated code. With no
   other configuration and `WolverineGrpcOptions.TrustTenantIdHeader = true`, the detection defaults to reading the
   same `tenant-id` header the client interceptor stamps, assigning it to the scoped `IMessageBus.TenantId` and to the `tenantId`
   code-generation variable that persistence middleware consumes -- structurally, without relying
   on the ambient context. Custom detection (other headers, claims, your own strategy) is
   configured on `WolverineGrpcOptions.TenantId`.

Cross-process parent/trace correlation for gRPC hops is handled separately by OpenTelemetry
`Activity` propagation over HTTP/2 (W3C traceparent) -- see [How gRPC Handlers Work](./handlers).
The `parent-id`/`conversation-id` headers still go out on the wire for diagnostic/non-Wolverine
consumers, but nothing on the Wolverine side reads them back in.

Server-side propagation can be disabled with `WolverineGrpcOptions.PropagateEnvelopeHeaders =
false`, the counterpart to the client-side `PropagateEnvelopeHeaders` option above. Disabling it
turns off both the server interceptor and the zero-config `tenant-id` detection default -- though
explicitly configured tenant detection strategies keep working (see
[Multi-Tenancy and gRPC](./multi-tenancy)).

## `RpcException` → typed-exception translation

`WolverineGrpcClientExceptionInterceptor` catches `RpcException` before it surfaces to your handler
code and substitutes a typed .NET exception using the inverse of the server-side AIP-193 table:

| gRPC Status Code                           | .NET Exception                       |
|--------------------------------------------|--------------------------------------|
| `Cancelled`                                | `OperationCanceledException`         |
| `DeadlineExceeded`                         | `TimeoutException`                   |
| `InvalidArgument`                          | `ArgumentException`                  |
| `NotFound`                                 | `KeyNotFoundException`               |
| `PermissionDenied`, `Unauthenticated`      | `UnauthorizedAccessException`        |
| `FailedPrecondition`                       | `InvalidOperationException`          |
| `Aborted`                                  | `JasperFx.ConcurrencyException` <Badge type="tip" text="7.0" /> |
| `Unimplemented`                            | `NotImplementedException`            |
| *anything else* (`Internal`, `Unknown`, …) | *original `RpcException`, unchanged* |

The original `RpcException` is always preserved on `InnerException` so `grpc-status-details-bin`
trailers, `Status.Detail`, and the full gRPC diagnostic surface remain reachable:

```csharp
try
{
    var reply = await client.GetOrder(new GetOrderRequest { Id = 42 });
}
catch (KeyNotFoundException ex)
{
    // ex.Message   → Status.Detail from the server
    // ex.InnerException is RpcException — inspect trailers / rich details here
    var rpc = (RpcException)ex.InnerException!;
}
```

Streaming responses are translated per `MoveNextAsync`: an `RpcException` raised after the first
yielded item surfaces as the typed exception from inside the `await foreach` loop, not from the
outer `client.StreamCall(...)` invocation.

### Per-client override

Some integrations need bespoke mapping -- translating a specific `StatusCode` to a domain-specific
exception, or mapping trailers onto a richer exception type. Supply a
`MapRpcException` callback on the options:

```csharp
builder.Services.AddWolverineGrpcClient<ITenantService>(o =>
{
    o.Address = new Uri("https://tenant.example");
    o.MapRpcException = ex => ex.StatusCode == StatusCode.NotFound
        ? new TenantNotFoundException(ex.Status.Detail, ex)
        : null;  // null → fall through to the default table
});
```

The override is consulted first; returning `null` forwards to the default mapping so you only need
to cover the status codes you care about.

## Escape hatches

### `ConfigureChannel`

For any knob exposed by `GrpcChannelOptions` but not by `WolverineGrpcClientOptions`:

```csharp
builder.Services
    .AddWolverineGrpcClient<IPingService>(o => o.Address = new Uri("https://ponger.example"))
    .ConfigureChannel(channel =>
    {
        channel.MaxReceiveMessageSize = 16 * 1024 * 1024;
        channel.Credentials = ChannelCredentials.SecureSsl;
    });
```

`ConfigureChannel` works across both code-first and proto-first registrations -- for proto-first it
is applied via the factory's `ChannelOptionsActions`; for code-first it is applied when Wolverine
materializes the channel inside `WolverineGrpcCodeFirstChannelFactory`.

### `HttpClientBuilder` (proto-first only)

If you need `IHttpClientFactory` extension points directly -- Polly resilience, primary handler
replacement, per-environment message handlers -- `builder.HttpClientBuilder` is non-null on the
proto-first path:

```csharp
builder.Services
    .AddWolverineGrpcClient<Greeter.GreeterClient>(o => o.Address = new Uri("https://greeter.example"))
    .HttpClientBuilder!
    .AddStandardResilienceHandler();
```

The Wolverine exception interceptor is registered *outermost* in the pipeline on purpose: when you
add `AddStandardResilienceHandler` (or other Polly-based handlers), retries run *inside* the
exception catch, so the exception your code sees is the outcome of the last try.

::: warning
`AddStandardResilienceHandler` sees HTTP responses, not gRPC statuses. It retries a refused connection or an
HTTP 503, but not a call that fails with a status such as `Unavailable`, because gRPC sends that status in an
HTTP 200. To retry by status, set a [gRPC retry policy](https://learn.microsoft.com/aspnet/core/grpc/retries)
on `ServiceConfig` in `ConfigureChannel`, which works for both kinds of client.
:::

## Ordering and composition

The interceptor stack is constructed so that:

1. **Exception translation** is the outermost concern. Retries and other Polly policies live
   underneath, and their final outcome is what the typed-exception mapper sees.
2. **Propagation** sits inside the exception interceptor and above the HTTP handlers. It stamps a call
   once, so every retry from a resilience handler sends the same headers.

If you add your own interceptor via `builder.HttpClientBuilder!.AddInterceptor(...)` (proto-first)
it lands inside both Wolverine interceptors, which is what you almost always want.

## API Reference

| Type / Member                                         | Purpose                                                                                |
|-------------------------------------------------------|----------------------------------------------------------------------------------------|
| `AddWolverineGrpcClient<TClient>()`                   | Registers a typed gRPC client with Wolverine propagation + exception translation.      |
| `WolverineGrpcClientOptions`                          | Named options for a registered client -- `Address`, `PropagateEnvelopeHeaders`, `MapRpcException`. |
| `WolverineGrpcClientBuilder`                          | Return value: `Kind`, `HttpClientBuilder` (proto-first only), `ConfigureChannel(...)`. |
| `WolverineGrpcClientKind`                             | `CodeFirst` / `ProtoFirst` -- exposed on the builder for discovery.                     |
| `WolverineGrpcClientPropagationInterceptor`           | Stamps envelope headers on each call.                                                  |
| `WolverineGrpcClientExceptionInterceptor`             | Translates `RpcException` to typed .NET exceptions per `MapRpcException` + the default table. |
| `WolverineGrpcExceptionMapper.MapToException(rpc)`    | Public default mapping table; use from custom interceptors if needed.                  |
| `WolverineGrpcServicePropagationInterceptor`          | Server-side counterpart -- reads `correlation-id`/`tenant-id` off inbound calls onto `IMessageContext`. Registered by `AddWolverineGrpc()`. |
| `WolverineGrpcOptions.PropagateEnvelopeHeaders`       | Server-side off-switch for the interceptor above. Defaults to `true`.                  |

## See also

- [Error Handling](./errors) -- the server-side mapping the client-side `MapToException` table mirrors.
- [Multi-Tenancy and gRPC](./multi-tenancy) -- how the server uses the `tenant-id` header, and when to trust it.
