# Typed gRPC Clients

`AddWolverineGrpcClient<T>()` is a thin wrapper over the Microsoft gRPC client factory
(`Grpc.Net.ClientFactory.AddGrpcClient<T>()`). It adds three things to the standard path without
replacing it:

1. **Envelope headers go along.** A call from a message handler carries that message's `correlation-id`,
   `tenant-id`, `parent-id`, `conversation-id` and `id`. Other calls carry
   [fewer of them](#envelope-header-propagation). The header names are the same [`EnvelopeConstants`](https://github.com/JasperFx/wolverine/blob/main/src/Wolverine/EnvelopeConstants.cs)
   every other Wolverine transport uses, so a call through the gRPC client keeps the same
   correlation identity a message-bus hop would
2. **An `RpcException` becomes a typed exception.** This is the client-side inverse of
   [`WolverineGrpcExceptionInterceptor`](./errors). An inbound `RpcException` with `StatusCode.NotFound`
   surfaces as `KeyNotFoundException`, `InvalidArgument` as `ArgumentException`, and so on. The
   original `RpcException` is kept on `InnerException`, so rich error details (trailers, status-detail
   payloads) are never lost
3. **One registration covers both contract styles.** A single entry point handles
   `protobuf-net.Grpc` code-first `[ServiceContract]` interfaces *and* proto-first `Grpc.Tools`-generated
   concrete clients. Wolverine detects the style and sends each through the right factory

::: tip Still-supported alternative
A raw `GrpcChannel` with generated stubs, the pattern the samples in this section use, is still fully
supported. `AddWolverineGrpcClient<T>()` is a convenience, not a replacement. If a
`GrpcChannel` in `Program.cs` works for your project, you can keep it.
:::

## Registration

Call `AddWolverineGrpcClient<T>()` on an `IServiceCollection` and set at least the
`Address`. The extension returns a `WolverineGrpcClientBuilder` that exposes further configuration
without revealing which factory was chosen:

```csharp
builder.Services.AddWolverineGrpcClient<IPingService>(o =>
{
    o.Address = new Uri("https://ponger.example");
});
```

Then inject the typed client into any Wolverine handler, minimal-API endpoint or background
service, the same way you would a generated client:

```csharp
public static async Task<PongReply> Handle(PingRequest request, IPingService ping, CancellationToken ct)
{
    return await ping.Ping(request);
}
```

::: info
Both kinds of typed client are registered through a factory lambda, which Wolverine's code generation
can't build inline, so a handler that takes one has to resolve it through
[service location](/guide/codegen). `AddWolverineGrpcClient<T>()` opts the client into that for you, so
there's no need to call `opts.CodeGeneration.AlwaysUseServiceLocationFor<T>()` yourself, even with the
default `ServiceLocationPolicy.NotAllowed` in effect.
:::

### Code-first vs proto-first

`IsCodeFirstContract` classifies `TClient` by whether it is an interface decorated with
`[ServiceContract]` (the `protobuf-net.Grpc` convention). The two kinds go through different factories:

| Kind         | Detected when `TClient` is…                                | Factory                                                           |
|--------------|------------------------------------------------------------|-------------------------------------------------------------------|
| `CodeFirst`  | an interface with `[ServiceContract]`                      | Wolverine's own channel factory (`WolverineGrpcCodeFirstChannelFactory`) |
| `ProtoFirst` | a concrete class (e.g. the generated `Greeter.GreeterClient`) | `Grpc.Net.ClientFactory.AddGrpcClient<T>()` (Microsoft's factory)    |

Proto-first registrations also expose the underlying `IHttpClientBuilder` via
`builder.HttpClientBuilder` so you can wire Polly, `IHttpMessageHandlerBuilderFilter`, or any other
`IHttpClientFactory` extension point. Code-first registrations don't go through `IHttpClientFactory`,
so `builder.HttpClientBuilder` is `null` for them. Use `ConfigureChannel` instead.

### The address is required

`WolverineGrpcClientOptions.Address` is nullable on purpose, so the builder can be configured
across several `Configure(...)` calls. If it was never set by the time a client is pulled out of the
container, that throws a clear `InvalidOperationException` that names the contract type. It's the
same thinking as the server-side AIP-193 mapping: a loud, early error beats a silent
misconfiguration.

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

What a call sends depends on where its client came from <Badge type="tip" text="7.5" />:

| The client comes from                                    | Headers stamped                                      |
|----------------------------------------------------------|------------------------------------------------------|
| a message handler's parameter                            | all five, where the message has them                 |
| another scope, such as an HTTP request or one you create | `correlation-id`, and `tenant-id` if a tenant is set |
| a singleton, such as a `BackgroundService`               | `correlation-id` only                                |

Outside a handler, `correlation-id` starts as the current trace's root id, or a new GUID. Nothing is
stamped when Wolverine is not registered.

Before 7.5 a proto-first client didn't follow the current message. It kept the `correlation-id` of its first call and
sent that with every later one. A code-first client has always followed it.

A singleton's client doesn't know about the current message, even when a handler calls that singleton. Take
the client as a parameter of the handler instead. To send a tenant from a singleton, set the `tenant-id`
header on the call, or create a scope, set `IMessageContext.TenantId` in it and resolve the client from that
scope.

Two more things to know:

- The interceptor **never overwrites** a header the caller stamped themselves. Per-call
  `Metadata` passed through `CallOptions` wins, so an explicit override still works, such as
  impersonating a specific tenant for a background job
- Propagation can be **disabled per client** by setting
  `WolverineGrpcClientOptions.PropagateEnvelopeHeaders = false`. That's rarely needed, but it helps
  when the server is a third-party service that doesn't understand Wolverine's headers

```csharp
builder.Services.AddWolverineGrpcClient<IPingService>(o =>
{
    o.Address = new Uri("https://ponger.example");
    o.PropagateEnvelopeHeaders = false; // opt out
});
```

On the server side of a call from one Wolverine service to another, the round trip is completed by
two server-side mechanisms that read the stamped headers back in:

1. `WolverineGrpcServicePropagationInterceptor` (registered automatically by `AddWolverineGrpc()`)
   reads the `correlation-id` header, and the `tenant-id` header when
   [it is trusted](./multi-tenancy#trusting-the-tenant-id-header) (not by default since 7.0), off the inbound call
   and applies them to the ambient `IMessageContext` before the service method runs. Only those two identifiers make the
   round trip this way, because `parent-id` and `conversation-id` live on an `Envelope`, and there is no envelope yet
   at this point in the pipeline (`IMessageContext.Envelope` is null outside of message handling).
   Once the service method calls `Bus.InvokeAsync(...)`, Wolverine copies the
   `CorrelationId`/`TenantId` it just set onto the newly created envelope, and Marten/Polecat
   tenant-scoped session frames pick it up the same way they would for any other transport, with
   nothing more to set up.
2. For the tenant id, Wolverine-generated gRPC service wrappers also run
   [server-side tenant id detection](./multi-tenancy) as part of the generated code. With no
   other configuration and `WolverineGrpcOptions.TrustTenantIdHeader = true`, the detection defaults to reading the
   same `tenant-id` header the client interceptor stamps, and assigns it to the scoped `IMessageBus.TenantId` and to the `tenantId`
   code-generation variable that persistence middleware consumes. That happens in the generated code
   itself, without relying on the ambient context. Custom detection (other headers, claims, your own strategy) is
   configured on `WolverineGrpcOptions.TenantId`.

Cross-process parent/trace correlation for gRPC hops is handled separately by OpenTelemetry
`Activity` propagation over HTTP/2 (W3C traceparent). See [How gRPC Handlers Work](./handlers).
The `parent-id`/`conversation-id` headers still go out on the wire for diagnostics and for consumers
that aren't Wolverine, but nothing on the Wolverine side reads them back in.

Server-side propagation can be disabled with `WolverineGrpcOptions.PropagateEnvelopeHeaders =
false`, the counterpart to the client-side `PropagateEnvelopeHeaders` option above. Disabling it
turns off both the server interceptor and the zero-config default for `tenant-id` detection, but
tenant detection strategies you configured yourself keep working (see
[Multi-Tenancy and gRPC](./multi-tenancy)).

## `RpcException` → typed-exception translation

`WolverineGrpcClientExceptionInterceptor` catches an `RpcException` before it reaches your handler
code and replaces it with a typed .NET exception, using the inverse of the server-side AIP-193 table:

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

The original `RpcException` is always kept on `InnerException`, so the `grpc-status-details-bin`
trailers, `Status.Detail` and everything else gRPC reports stay reachable:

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

A call has no deadline unless you set one, see [Deadlines](./hosting-and-testing#deadlines). `DeadlineExceeded` can also mean
that the handler on the server threw a `TimeoutException`.

### Per-client override

Some integrations need a mapping of their own, such as translating a specific `StatusCode` to a
domain-specific exception, or mapping trailers onto a richer exception type. For that, supply a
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

The override is consulted first. Returning `null` falls through to the default mapping, so you only
need to cover the status codes you care about.

## Escape hatches

### `ConfigureChannel`

For any setting on `GrpcChannelOptions` that `WolverineGrpcClientOptions` doesn't expose:

```csharp
builder.Services
    .AddWolverineGrpcClient<IPingService>(o => o.Address = new Uri("https://ponger.example"))
    .ConfigureChannel(channel =>
    {
        channel.MaxReceiveMessageSize = 16 * 1024 * 1024;
        channel.Credentials = ChannelCredentials.SecureSsl;
    });
```

`ConfigureChannel` works for both code-first and proto-first registrations. For proto-first it's
applied via the factory's `ChannelOptionsActions`, and for code-first it's applied when Wolverine
creates the channel inside `WolverineGrpcCodeFirstChannelFactory`.

### `HttpClientBuilder` (proto-first only)

If you need the `IHttpClientFactory` extension points directly (Polly resilience, replacing the
primary handler, message handlers per environment), `builder.HttpClientBuilder` is non-null on the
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

The interceptor stack is built so that:

1. **Exception translation** is outermost. Retries and other Polly policies live
   underneath, and their final outcome is what the typed-exception mapper sees
2. **Propagation** sits inside the exception interceptor and above the HTTP handlers. It stamps a call
   once, so every retry from a resilience handler sends the same headers

If you add your own interceptor via `builder.HttpClientBuilder!.AddInterceptor(...)` (proto-first)
it lands inside both Wolverine interceptors, which is what you almost always want.

## When the server hangs

A typed client can keep calling a server that hangs, even when a TCP load balancer has a healthy server behind the same
address. With a proto-first client that lasts up to two minutes, and with a code-first client for as long as calls keep coming.
[When a server hangs](./hosting-and-testing#when-a-server-hangs) shows how to give a typed client HTTP/2 pings, and what they
don't catch.

## API Reference

| Type / Member                                         | Purpose                                                                                |
|-------------------------------------------------------|----------------------------------------------------------------------------------------|
| `AddWolverineGrpcClient<TClient>()`                   | Registers a typed gRPC client with Wolverine propagation and exception translation.    |
| `WolverineGrpcClientOptions`                          | Named options for a registered client: `Address`, `PropagateEnvelopeHeaders`, `MapRpcException`. |
| `WolverineGrpcClientBuilder`                          | Return value: `Kind`, `HttpClientBuilder` (proto-first only), `ConfigureChannel(...)`. |
| `WolverineGrpcClientKind`                             | `CodeFirst` / `ProtoFirst`, exposed on the builder for discovery.                      |
| `WolverineGrpcClientPropagationInterceptor`           | Stamps envelope headers on each call.                                                  |
| `WolverineGrpcClientExceptionInterceptor`             | Translates `RpcException` to typed .NET exceptions, using `MapRpcException` and then the default table. |
| `WolverineGrpcExceptionMapper.MapToException(rpc)`    | The public default mapping table, for use from custom interceptors.                    |
| `WolverineGrpcServicePropagationInterceptor`          | The server-side counterpart. It reads `correlation-id`/`tenant-id` off inbound calls onto `IMessageContext`. Registered by `AddWolverineGrpc()`. |
| `WolverineGrpcOptions.PropagateEnvelopeHeaders`       | Server-side off-switch for the interceptor above. Defaults to `true`.                  |

## See also

- [Error Handling](./errors): the server-side mapping that the client-side `MapToException` table mirrors
- [Multi-Tenancy and gRPC](./multi-tenancy): how the server uses the `tenant-id` header, and when to trust it
- [Hosting and Testing](./hosting-and-testing): deadlines, servers that hang, and pointing a typed client at a test server
