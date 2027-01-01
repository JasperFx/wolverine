# gRPC Services with Wolverine

The `WolverineFx.Grpc` package lets you expose Wolverine handlers as ASP.NET Core gRPC services with a
few lines of setup. It supports both the **code-first**
([protobuf-net.Grpc](https://protobuf-net.github.io/protobuf-net.Grpc/)) and **proto-first**
([Grpc.Tools](https://learn.microsoft.com/en-us/aspnet/core/grpc/)) styles.

## Why gRPC?

If you already use Wolverine for message handlers, sagas and HTTP endpoints, gRPC is one more protocol
in front of the same handlers. What you get:

- **Strongly typed contracts**, shared across .NET and non-.NET services as `.proto` files, or written
  code-first so they never leave C#
- **Streaming.** Server and bidirectional streaming use Wolverine's
  [`IMessageBus.StreamAsync<T>`](/guide/messaging/message-bus.html#streaming-responses), and client
  streaming uses [`IMessageBus.StreamAsync`](/guide/messaging/message-bus.html#streaming-requests)
- **The same handler** can back a REST endpoint, an async message and a gRPC call, so it's only written once
- **An ordinary .NET exception** thrown by a handler is mapped to the right gRPC `StatusCode` for you,
  following [Google AIP-193](https://google.aip.dev/193)

## What's in this section

Start with [Getting Started](#getting-started) below, then go to the page for what you're building:

- [How gRPC Handlers Work](./handlers): the flow from service to `IMessageBus` to handler, how it
  differs from HTTP and messaging handlers, gRPC-only middleware and chain policies, and how one
  OpenTelemetry trace covers the whole call
- [Code-First and Proto-First Contracts](./contracts): the two contract styles side by side, so you
  can pick one or mix them
- [Error Handling](./errors): the default AIP-193 table from exception to `StatusCode`, and the
  opt-in `google.rpc.Status` pipeline for structured error details
- [Idempotency Keys](./deduplication): `[Deduplicated]`, which refuses a repeat of a call that a client
  sent twice
- [Streaming](./streaming): server, client and bidirectional streaming, and what happens when a call
  is cancelled
- [Typed gRPC Clients](./client): `AddWolverineGrpcClient<T>()`, which wraps `Grpc.Net.ClientFactory`
  so the calling side passes envelope headers along and turns an `RpcException` into a typed exception
- [Multi-Tenancy](./multi-tenancy): server-side tenant id detection (metadata headers, claims or
  custom strategies) that mirrors Wolverine.HTTP's `TenantId` API, and when to trust the client's
  `tenant-id` header between two Wolverine services
- [Integration with Sagas](./sagas): starting and continuing a Wolverine saga from a gRPC call when
  the message carries the saga's identity, and the one identity model that a gRPC call doesn't carry
- [Hosting and Testing](./hosting-and-testing): HTTP/2 without TLS, deadlines, servers that hang, and
  testing in memory or on a real port
- [Samples](./samples): runnable end-to-end samples, with pointers to the equivalent official
  [grpc-dotnet examples](https://github.com/grpc/grpc-dotnet/tree/master/examples) for comparison

The same package also has a small point to point [gRPC message transport](/guide/messaging/transports/grpc) for sending
Wolverine messages between nodes. It is a different feature from the services above, and it is never durable.

## Getting Started

Add the integration package and register it next to the usual Wolverine setup. `AddWolverineGrpc`
does **not** register a gRPC host, because it's up to you whether that's code-first, proto-first or both:

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Host.UseWolverine(opts =>
{
    opts.ApplicationAssembly = typeof(Program).Assembly;
});

// Pick one (or both):
builder.Services.AddCodeFirstGrpc();   // protobuf-net.Grpc — code-first
builder.Services.AddGrpc();            // Grpc.AspNetCore — proto-first

// Wolverine's gRPC adapter (exception interceptor, discovery, codegen pipeline)
builder.Services.AddWolverineGrpc();

var app = builder.Build();
app.UseRouting();

// Discovers every '*GrpcService' / [WolverineGrpcService] type and maps it for you.
// Proto-first stubs generate a concrete wrapper on the fly.
app.MapWolverineGrpcServices();

app.Run();
```

[How gRPC Handlers Work](./handlers) explains what `MapWolverineGrpcServices` sets up, and why a gRPC
handler is just an ordinary Wolverine handler with a thin service shim in front of it.

::: warning
If you serve gRPC without TLS, its port has to be set to HTTP/2, or every call fails. See
[HTTP/2 without TLS](./hosting-and-testing#http-2-without-tls).
:::

::: tip Runnable Samples
Eight end-to-end samples live in the [CritterStackSamples](https://github.com/JasperFx/CritterStackSamples)
repository. Most have three parts (server, client and shared messages). `OrderChainWithGrpc` has
four, because it shows a chain between two Wolverine servers. `dotnet run` them side by side. See
[Samples](./samples) for full walkthroughs and comparisons to the official `grpc-dotnet` examples.

| Sample | Shape | What to copy |
|--------|-------|--------------|
| [PingPongWithGrpc](https://github.com/JasperFx/CritterStackSamples/tree/main/PingPongWithGrpc)                     | Code-first **unary** | `[ServiceContract]` and `WolverineGrpcServiceBase`, forwarding to a plain handler |
| [PingPongWithGrpcStreaming](https://github.com/JasperFx/CritterStackSamples/tree/main/PingPongWithGrpcStreaming)   | Code-first **server streaming** | Handler returning `IAsyncEnumerable<T>`, forwarded via `Bus.StreamAsync<T>` |
| [GreeterCodeFirstGrpc](https://github.com/JasperFx/CritterStackSamples/tree/main/GreeterCodeFirstGrpc)             | Code-first **generated implementation** | `[ServiceContract]` interface registered with `IncludeCodeFirstContract<T>()`. Wolverine generates the service class, so there's no concrete class to write and no Wolverine reference in the contracts project |
| [GreeterProtoFirstGrpc](https://github.com/JasperFx/CritterStackSamples/tree/main/GreeterProtoFirstGrpc)           | **Proto-first** unary, server streaming, client streaming and exception mapping | Abstract `[WolverineGrpcService]` stub subclassing a generated `*Base`, and its handlers |
| [RacerWithGrpc](https://github.com/JasperFx/CritterStackSamples/tree/main/RacerWithGrpc)                           | Code-first **bidirectional streaming** | Per-update bridge: `Bus.StreamAsync<TResp>` for each item of the client's `IAsyncEnumerable<TReq>` |
| [GreeterWithGrpcErrors](https://github.com/JasperFx/CritterStackSamples/tree/main/GreeterWithGrpcErrors)           | Code-first **rich error details** | FluentValidation failures as `BadRequest` and an inline `MapException` for `PreconditionFailure`, with a client that unpacks both |
| [ProgressTrackerWithGrpc](https://github.com/JasperFx/CritterStackSamples/tree/main/ProgressTrackerWithGrpc)       | Code-first **server streaming and cancellation** | Realistic job-progress stream: the handler yields `JobProgress` updates and the client cancels mid-stream |
| [OrderChainWithGrpc](https://github.com/JasperFx/CritterStackSamples/tree/main/OrderChainWithGrpc)                 | **Chain of two Wolverine servers** via `AddWolverineGrpcClient<T>()` | Typed client injected into a handler. Envelope headers go out and the typed exception comes back, with no code of your own |
:::

## API Reference

In this table, `grpc` is the `WolverineGrpcOptions` you configure in `AddWolverineGrpc(grpc => ...)`, and `opts` is the
`WolverineOptions` you configure in `UseWolverine(opts => ...)`.

| Type / Member                              | Purpose                                                           |
|--------------------------------------------|-------------------------------------------------------------------|
| `AddWolverineGrpc()`                       | Registers the interceptor, proto-first discovery graph, and codegen pipeline. |
| `MapWolverineGrpcServices()`               | Discovers and maps all gRPC services (code-first and proto-first). |
| `WolverineGrpcServiceBase`                 | Optional base class exposing an `IMessageBus` property `Bus`.     |
| `[WolverineGrpcService]`                   | On a `[ServiceContract]` **interface**: Wolverine generates the service class. On an **abstract proto-first stub**: always required, whatever the stub's name. Without it the service isn't mapped, and its callers get `Unimplemented`. On a **hand-written code-first class**: only needed when the name doesn't end in `GrpcService`. |
| `grpc.IncludeCodeFirstContract<T>()` / `IncludeCodeFirstContract(Type)` | Register a `[ServiceContract]` interface for the generated-implementation path without `[WolverineGrpcService]` on it, so a shared contracts assembly needs only `protobuf-net.Grpc`. See [Registering a contract without the attribute](./contracts#registering-a-contract-without-the-attribute). |
| `grpc.AddMiddleware<T>(filter?)`           | Register a middleware type applied to all Wolverine-managed gRPC chains (proto-first, code-first generated, and hand-written) at codegen time. An optional `Func<IChain, bool>` narrows which chains get it: pattern-match on `GrpcServiceChain`, `CodeFirstGrpcServiceChain` or `HandWrittenGrpcServiceChain` to target one kind. See [Middleware and Policies](./handlers#middleware-and-policies). |
| `grpc.AddPolicy<T>()` / `AddPolicy(policy)` | Register an `IGrpcChainPolicy` to change the chains themselves. It receives all three chain kinds as typed lists. See [Middleware and Policies](./handlers#middleware-and-policies). |
| `IGrpcChainPolicy`                         | Interface for gRPC chain policies. `Apply(protoFirst, codeFirst, handWritten, rules, container)` gets all three chain kinds as typed lists, so there's nothing to cast. |
| `grpc.ConfigureEndpoints(chain => ...)`    | Apply an ASP.NET endpoint convention to every Wolverine-managed gRPC chain. See [Endpoint metadata and `[Authorize]`](./handlers#endpoint-metadata-and-authorize). |
| `grpc.RequireAuthorizeOnAll(policies?)`    | `RequireAuthorization()` on every Wolverine-managed gRPC endpoint, so `AuthorizationMiddleware` is the enforcer. |
| `grpc.TenantId`                            | How the tenant id of a call is detected: `IsRequestHeaderValue()`, `IsClaimTypeNamed()`, `DetectWith()`, `DefaultIs()` and `AssertExists()`. See [Multi-Tenancy](./multi-tenancy). |
| `grpc.TrustTenantIdHeader`                 | Whether to take the tenant id from the caller's `tenant-id` header. Not by default since 7.0. See [Trusting the `tenant-id` header](./multi-tenancy#trusting-the-tenant-id-header). |
| `[Deduplicated]`                           | Refuses a repeat of a call by its `idempotency-key`. See [Idempotency Keys](./deduplication). |
| `[AskActor]`                               | On a unary method of a code-first contract that Wolverine generates the service for: asks the actor the request is for. It's ignored with a hand-written service class, and a streaming method with it fails at startup. See [gRPC and actors](./handlers#grpc-and-actors). |
| `IGrpcChain`                               | What the three chain kinds share for conventions: an `IChain`, an `IEndpointConventionBuilder`, and `ServiceType` / `GeneratedType`. |
| `ModifyGrpcServiceChainAttribute`          | Abstract attribute for per-chain customization of proto-first chains. Apply to the stub class. |
| `ModifyHandWrittenGrpcServiceChainAttribute` | Abstract attribute for per-chain customization of hand-written code-first service chains. Apply to the service class. |
| `ModifyCodeFirstGrpcServiceChainAttribute` | Abstract attribute for per-chain customization of generated code-first service chains. Apply to the `[ServiceContract]` interface. |
| `WolverineGrpcExceptionMapper.Map(ex)`     | The public mapping table, for use in custom interceptors.         |
| `WolverineGrpcExceptionInterceptor`        | The registered gRPC interceptor, exposed for diagnostics.         |
| `grpc.MapException<T>(StatusCode)`         | Override the server-side mapping from one exception type to a `StatusCode`. See [Error Handling](./errors#overriding-the-default-table). |
| `opts.UseGrpcRichErrorDetails(...)`        | Opts in to the `google.rpc.Status` pipeline. See [Error Handling](./errors). |
| `opts.UseFluentValidationGrpcErrorDetails()` | Turns a `ValidationException` into a `BadRequest` (from `WolverineFx.FluentValidation.Grpc`). |
| `IGrpcStatusDetailsProvider`               | Implement this to build `google.rpc.Status` from an exception yourself. |
| `IValidationFailureAdapter`                | Implement this to turn a validation library's exceptions into `BadRequest.FieldViolation`s. |
| `AddWolverineGrpcClient<T>()`              | Registers a typed gRPC client wrapped by Wolverine. See [Typed gRPC Clients](./client). |
| `WolverineGrpcClientOptions`               | Named options for a typed client: `Address`, `PropagateEnvelopeHeaders`, `MapRpcException`. |
| `WolverineGrpcExceptionMapper.MapToException(rpc)` | Inverse of `Map`: the client-side table from `RpcException` to a typed .NET exception. |

## Current Limitations

- **Code-first bidirectional streaming isn't generated.** All four RPC shapes are code-generated for
  proto-first stubs, and unary, server-streaming and client-streaming are code-generated for
  code-first (protobuf-net.Grpc) contracts, but a code-first method with both an
  `IAsyncEnumerable<TRequest>` parameter and an `IAsyncEnumerable<TResponse>` return is skipped.
  Implement a bidi method on a hand-written service class against `IMessageBus.StreamAsync` instead.
  See [Streaming](./streaming), and [Supported method signatures](./contracts#supported-method-signatures) for the
  rest of what a code-first contract can declare
- **One type can't be an HTTP endpoint, a gRPC service and a message handler all at once.** The
  [hybrid HTTP/message handler](/guide/http/endpoints#http-endpoint-message-handler-combo) shape works for HTTP and
  messaging today, but not with gRPC as a third protocol on the same type
