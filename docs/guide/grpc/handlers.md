# How gRPC Handlers Work

Wolverine's gRPC adapter is deliberately thin: the gRPC service class is a small **shim** that
forwards to `IMessageBus.InvokeAsync` or `IMessageBus.StreamAsync`, and the handler on the other side
is an ordinary Wolverine handler. Everything Wolverine already does for messages (handler discovery,
middleware, codegen, tracing, error mapping) applies unchanged.

This page follows a call through that flow, and compares a gRPC handler to the HTTP and messaging
handlers you already know.

## The service → bus → handler flow

A gRPC RPC takes the following path through Wolverine:

```
┌──────────────┐   RPC     ┌────────────────────┐   InvokeAsync<T>   ┌──────────────┐
│  gRPC client │ ───────►  │ gRPC service shim  │ ─────────────────► │ Wolverine    │
└──────────────┘           │  (code-first or    │                    │  handler     │
                           │   generated proto- │                    │  (Handle /   │
                           │   first wrapper)   │  IAsyncEnumerable  │   Consume)   │
                           └────────────────────┘ ◄───────────────── └──────────────┘
                                    ▲  StreamAsync<T>
                                    │
                           WolverineGrpcExceptionInterceptor
                           (+ optional rich-details providers)
```

Three things to notice:

1. The **service shim** is trivial. In code-first it's a one-line method, and in proto-first Wolverine
   generates the wrapper for you at startup. You don't write business logic there
2. The **handler** never references gRPC. It takes a request DTO and returns a response (or an
   `IAsyncEnumerable<T>`). The same handler can back an HTTP endpoint or an async message
3. **Exceptions travel through an interceptor**, not inside the handler. Throw ordinary .NET
   exceptions and the interceptor turns them into `RpcException` with the right status code. See
   [Error Handling](./errors)

## gRPC and actors <Badge type="tip" text="7.3" />

The generated shim forwards each call with `IMessageBus.InvokeAsync<T>()`, and an invoke runs the handler right away,
in the calling request. For most handlers that's exactly what you want, but an [actor](/guide/durability/actors) only
processes its messages one at a time when they go through its mailbox, and an invoke never does. If a code-first
contract's request type is an actor's own message, every call runs outside the mailbox, unless you say otherwise. A test that makes one call at
a time passes. Overlapping calls to the same actor run side by side, fail the actor's version check, and most of
them reach their callers as `Aborted` with their work undone.

<!-- Jeremy to review -->
If the caller needs the actor's answer, put `[AskActor]` on the method of your code-first contract
<Badge type="tip" text="7.5" />. The generated service then *asks* the actor: the message goes through the actor's
mailbox, on whichever node the actor lives, and the call returns what the actor's handler returns:

<!-- snippet: sample_asking_an_actor_over_grpc -->
<a id='snippet-sample_asking_an_actor_over_grpc'></a>
```cs
// A code-first contract whose implementation Wolverine generates. [AskActor] asks the request's actor through its
// mailbox, where an unmarked method would invoke the request's handler inline
[ServiceContract]
public interface IKettleService
{
    [AskActor]
    Task<KettleReadings> TakeReading(TakeKettleReading request, CallContext context = default);

    // With a timeout of its own, in place of ActorOptions.DefaultAskTimeout
    [AskActor(TimeoutMilliseconds = 500)]
    Task<KettleReadings> Ponder(PonderTheKettle request, CallContext context = default);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Grpc/asking_an_actor_over_grpc_7047.cs#L81-L96' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_asking_an_actor_over_grpc' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The caller gets `FailedPrecondition` when the actor is paused or parked, `DeadlineExceeded` when no answer came in time,
and `Internal` when the actor's handler failed. A call that timed out may still be handled later, so don't take that for
a failure. `[AskActor]` works for unary methods, not for streams. In a proto-first service, call
`Bus.AskActorAsync<T>()` in a method you write yourself. See
[Asking an actor over HTTP and gRPC](/guide/durability/actors#over-http-and-grpc) for the timeout, the tenant and the rest.

If the caller doesn't need an answer, or the work takes longer than a caller should wait, write the service by hand (see [hand-written service classes](./contracts#code-first-hand-written-service-class)), *send* the actor's message, and return an acknowledgement:

```csharp
public class CabGrpcService : WolverineGrpcServiceBase, ICabService
{
    public CabGrpcService(IMessageBus bus) : base(bus) { }

    public async Task<CabRequestAccepted> RequestCab(RequestCab request, CallContext context = default)
    {
        // Sent, so it goes through the actor's mailbox like any other message for that actor
        await Bus.SendAsync(new DispatchCab(request.CabId, request.Pickup));
        return new CabRequestAccepted { CabId = request.CabId };
    }
}
```

The reply then only means that the message was accepted, not that the actor has handled it. If the caller needs the
outcome, have the actor publish it, or let the caller look it up afterwards.

<!-- Jeremy to review -->
A [server stream](./streaming) can't come from an actor's own handler either: a stream runs beside the actor's mailbox,
and an event-sourced actor's handler that returns `IAsyncEnumerable<T>` is refused with an `InvalidHandlerException`
naming the handler when it is compiled <Badge type="tip" text="7.5" />. Have the actor publish what changed instead.
Those messages go wherever they're routed, which isn't necessarily the node holding the caller's stream, so a
streaming handler that relays them needs them routed to every node that serves streams, or reads them back from
storage.

## How gRPC handlers differ from HTTP and messaging handlers

All three handler styles share the same core: Wolverine discovers `Handle` / `Consume` methods and
generates an optimised dispatch chain. The differences are at the edge and in the shape of the
response:

| Aspect | Messaging handler | HTTP endpoint | gRPC handler |
|--------|-------------------|---------------|--------------|
| **Invoked by** | Transport listener (Rabbit, SQS, etc.) or `IMessageBus.InvokeAsync` | ASP.NET Core routing | gRPC service method forwarding to `IMessageBus` |
| **Primary entry point** | `Handle(T message, …)` on a handler class | Route method on an endpoint class (`[WolverineGet]` etc.) | `Handle(T request, …)`, the same shape as messaging |
| **Discovered as** | Any `Handle`/`Consume` method that takes a non-framework type | Annotated endpoint method | Same as messaging. The gRPC adapter doesn't add a handler category of its own |
| **Transport concerns** | Retries, durable outbox, DLQ | HTTP verbs, content negotiation, `ProblemDetails` | `RpcException`, `grpc-status-details-bin`, HTTP/2 framing |
| **Streaming** | Not directly. Use sagas or outbound messages | `[StreamResponse]` on an endpoint that returns `IAsyncEnumerable<T>`. See [Streaming](/guide/http/streaming) | Built in: the handler returns `IAsyncEnumerable<T>` |
| **Cancellation** | Token from the listener's shutdown signal | `HttpContext.RequestAborted` | Client's `CallContext.CancellationToken` flows in |
| **Error conversion** | Retry/DLQ policies | `ProblemDetails` / `ValidationProblemDetails` | AIP-193 `StatusCode` table and optional `google.rpc.Status` details |

One way to think of it: **a gRPC handler is a messaging handler with a richer contract at its edge.**
The handler itself doesn't know which of the three invoked it.

### Why that matters in practice

- **You don't need a separate "gRPC handler" type.** If a plain `public static class FooHandler`
  already handles `FooRequest` over the bus, the gRPC service shim can forward to it without you
  writing anything new
- **Middleware applies the same way.** `UseFluentValidation()`, open/generic middleware, saga
  middleware and the rest all run on the gRPC path, because Wolverine invokes the handler through the
  same pipeline it always does
- **The transport concerns stay at the edge.** You won't see `RpcException` inside a handler

::: tip Throw domain exceptions, not RpcException
Throw ordinary .NET exceptions from handlers, such as `ArgumentException`, `KeyNotFoundException` or
your own domain types. The interceptor translates them to the right `StatusCode` for you.
Throwing `RpcException` directly from a handler does work (it passes through unchanged), but it
ties the handler to gRPC, so it can't be reused over messaging or HTTP.
:::

## Discovery and codegen

`MapWolverineGrpcServices()` makes four passes when `Program.cs` calls it. A service that Wolverine can't generate code for
stops the application there, before the host starts:

1. **Code-first (hand-written with wrapper)**: any concrete class whose name ends in `GrpcService` (or
   that carries `[WolverineGrpcService]`) and implements a `[ServiceContract]` interface gets a
   generated **delegation wrapper**. Wolverine emits a wrapper named by stripping any `GrpcService`
   suffix and appending `GrpcHandler` (`PingGrpcService` becomes `PingGrpcHandler`) that implements the same
   contract interface, weaves any `Validate` / `[WolverineBefore]` middleware, then delegates each call
   to the inner class via `ActivatorUtilities`. The inner class doesn't need an explicit DI registration.
2. **Code-first (generated implementation)**: any **interface** carrying both `[WolverineGrpcService]`
   and `[ServiceContract]`, or any `[ServiceContract]` interface registered with
   `AddWolverineGrpc(grpc => grpc.IncludeCodeFirstContract<T>())`, triggers code generation. Wolverine
   emits a concrete `{InterfaceNameWithoutLeadingI}GrpcHandler` that implements the interface, injects
   `IMessageBus`, and forwards each RPC to `InvokeAsync<T>` or `StreamAsync<T>`. No service class is
   written by hand. A concrete class implementing one of these interfaces is skipped by passes 1 and 4
   so the contract is served once. See
   [Registering a contract without the attribute](./contracts#registering-a-contract-without-the-attribute).
3. **Proto-first**: any abstract class carrying `[WolverineGrpcService]` and subclassing a
   generated `{Service}Base` triggers codegen. Wolverine emits a concrete
   `{ProtoServiceName}GrpcHandler` that overrides each RPC and forwards to `IMessageBus`. The attribute is
   required: an abstract stub without it isn't mapped, whatever its name.
4. **Direct mapping**: any other public, concrete class whose name ends in `GrpcService` is mapped as it is,
   without a generated wrapper. That's usually a class over a proto-generated base class.

The first three passes feed into the same generated-code pipeline used by Wolverine's messaging and HTTP
adapters, so those services show up in the standard diagnostics:

```bash
# List every handler / HTTP endpoint / gRPC service Wolverine knows about
dotnet run -- describe

# Preview the generated wrapper for one proto-first gRPC stub
dotnet run -- wolverine-diagnostics codegen-preview --grpc Greeter
```

If you're debugging discovery, `describe` proves Wolverine found the stub, and `codegen-preview --grpc`
shows the exact generated override and the handler method each RPC forwards to. See
[`codegen-preview`](/guide/command-line#codegen-preview) for the full set of accepted identifiers
(bare proto service name, stub class name, or generated wrapper name, plus the short `-g` flag alias).

::: tip Pre-generated code in Production
From Wolverine 7.0, an application in the Production profile loads pre-generated code by default, including the <!-- Jeremy to review -->
gRPC wrappers. `MapWolverineGrpcServices()` doesn't check for them while `Program.cs` maps the services: a service
whose generated type is missing is left unmapped, and Wolverine checks every generated type when it starts. So
`codegen-preview` and the other diagnostic commands run without the generated code, while `describe` and starting the
application stop with a `MissingPreBuiltTypesException`. See
[Running the Commands Outside Development](/guide/command-line#running-the-commands-outside-development).
:::

## Validate convention

Proto-first stubs and hand-written code-first service classes support a lightweight
validation hook that runs before the handler. Add a static `Validate` (or `ValidateAsync`) method to
your class that accepts the request message and returns `Status?`. Wolverine weaves this into the
generated wrapper: if `Validate` returns a non-null `Status`, the call is rejected with an
`RpcException` before the handler (or inner service) runs.

```csharp
// Works on both proto-first stubs and hand-written code-first classes.
public class OrderGrpcService : WolverineGrpcServiceBase, IOrderService
{
    public OrderGrpcService(IMessageBus bus) : base(bus) { }

    // Return null → delegation continues normally.
    // Return a Status → RpcException is thrown; inner service is never invoked.
    public static Status? Validate(PlaceOrderRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.CustomerId))
            return new Status(StatusCode.InvalidArgument, "CustomerId is required");

        return null;
    }

    public Task<OrderReply> PlaceOrder(PlaceOrderRequest request, CallContext context = default)
        => Bus.InvokeAsync<OrderReply>(request, context.CancellationToken);
}
```

The generated wrapper looks roughly like this:

```csharp
// Generated by Wolverine at startup
public Task<OrderReply> PlaceOrder(PlaceOrderRequest request, CallContext context = default)
{
    var status = OrderGrpcService.Validate(request);
    if (status.HasValue)
        throw new RpcException(status.Value);

    var inner = ActivatorUtilities.GetServiceOrCreateInstance<OrderGrpcService>(_serviceProvider);
    return inner.PlaceOrder(request, context);
}
```

### Rules

- The method must be **static** and live directly on the service class (or proto-first stub)
- The return type must be `Grpc.Core.Status?` (nullable). A non-nullable `Status` return type isn't
  recognised as the validate hook
- `ValidateAsync` returning `Task<Status?>` is also supported when the check is asynchronous
- Validate is matched **per request type**: a `Validate(PlaceOrderRequest)` doesn't fire for
  RPC methods whose first parameter is a different request type on the same service class
- Validate isn't woven for **bidirectional or client streaming** methods, because there is no single
  request instance in scope before the stream is consumed. If that leaves it without any method to run for, Wolverine logs a
  warning when the application starts
- `Validate` doesn't run first. The hooks from `grpc.AddMiddleware<T>()` run before the ones on the class, and those run
  in alphabetical order by method name. A `Before` or `Load` method on the same class runs ahead of `Validate`,
  also for a request that `Validate` then rejects
- Validate never runs on a **concrete class over a proto-generated base class**, such as
  `public class GreeterGrpcService : Greeter.GreeterBase`. Wolverine maps that class as it is, without a generated
  wrapper, and logs a warning if it finds a hook there. Check the request in the RPC method instead

::: tip
For `InvalidArgument` rejections that carry field-level detail, consider returning a
`google.rpc.BadRequest` via a rich-status provider instead of (or in addition to) the `Validate`
hook, so the client can show per-field errors. See [Error Handling](./errors).
:::

## Middleware and Policies

There are three ways to attach cross-cutting behaviour to Wolverine gRPC chains. Choose based on
how targeted or structural the concern is.

### Inline methods on the service class (per-service)

The lightest-weight option. Add a static `Validate`, `Before`, or `After` method directly to your
proto-first stub or hand-written service class. Wolverine weaves it into the generated wrapper for
that one service, with no registration required. A concrete class over a proto-generated base class gets no
wrapper, so none of these hooks run on it. See [Validate convention](#validate-convention) for the full rules and an
example.

::: warning A hook that needs a service
On a hand-written service class, and in a code-first service that Wolverine generates, **a `Before` or `Validate` that takes
a service as a parameter never runs**. It can only take the request, the `CallContext`, and parameters with an attribute such
as `[Entity]`. Wolverine logs a warning when the application starts if it finds such a hook. For a hook on a handler class
it only does so if the hook returns a `Status?` or is scoped to gRPC, because any other one still runs in the handler's own
pipeline. A start from pre-generated code with `TypeLoadMode.Static` doesn't look at the handler classes. Put a check that
needs a service in the message handler, and [let it throw](#a-check-in-the-message-handler). Hooks on a proto-first stub can
take services.
:::

A code-first service that Wolverine generates has no class of its own to put a hook on, so Wolverine takes the hooks of
the request's handler class. The handler's own pipeline has them too, so a hook that only takes the request runs twice for a
call. To run it once, say where it belongs:

```csharp
public static class PlaceOrderHandler
{
    // Runs in the generated gRPC service, and not again in the handler's own pipeline
    [WolverineBefore(MiddlewareScoping.Grpc)]
    public static Status? Validate(PlaceOrderRequest request)
        => string.IsNullOrWhiteSpace(request.CustomerId)
            ? new Status(StatusCode.InvalidArgument, "CustomerId is required")
            : null;

    public static OrderReply Handle(PlaceOrderRequest request) => new() { /* ... */ };
}
```

`MiddlewareScoping.MessageHandlers` does the opposite: the hook only runs in the handler's pipeline, for a gRPC call and for
any other message.

#### A check in the message handler

A hook that takes a service runs in the handler's pipeline, so leave its scope off or set it to `MessageHandlers`. Scoped to
`Grpc` it would never run. To refuse the call, it has to throw:

```csharp
public static class PlaceOrderHandler
{
    public static async Task ValidateAsync(PlaceOrderRequest request, ICustomerStore customers, CancellationToken ct)
    {
        // The caller gets NotFound
        if (!await customers.ExistsAsync(request.CustomerId, ct))
            throw new KeyNotFoundException($"There is no customer {request.CustomerId}");
    }

    public static OrderReply Handle(PlaceOrderRequest request) => new() { /* ... */ };
}
```

The [default table](./errors) turns the exception into a status. **Don't return a `Status?` from this hook.** Only the
generated gRPC service looks at one. The handler's pipeline ignores it, and the handler runs for a request that should have been
refused.

An RPC method is never one of these hooks, whatever its name <Badge type="tip" text="7.3" />. A service whose contract
has an RPC called `Authorize`, `Validate` or `Load` serves that RPC and nothing else: Wolverine doesn't run it in front
of the service's other RPCs, or a second time in front of itself. That holds for proto-first stubs and hand-written
services alike, and on a code-first service's handler classes a `[WolverineHandler]` method named like a hook is a
handler, not a hook.

### `grpc.AddMiddleware<T>()` (gRPC-scoped, all chains)

For middleware that should apply across multiple gRPC services but not leak into Wolverine's
messaging handler pipeline, register it via `AddWolverineGrpc`:

```csharp
builder.Services.AddWolverineGrpc(grpc =>
{
    // Applied to every gRPC chain (proto-first, code-first generated, hand-written) at codegen time.
    grpc.AddMiddleware<GrpcAuthMiddleware>();

    // Narrow to a single chain kind with the optional filter:
    grpc.AddMiddleware<OrderValidationMiddleware>(
        c => c is GrpcServiceChain g && g.ProtoServiceName == "Orders");
});
```

The middleware class follows the same `Before` / `After` / `Finally` method-name conventions
as Wolverine's HTTP and messaging middleware. Wolverine weaves the calls into the generated service
wrapper at startup, so there's no runtime overhead after boot.

::: tip
`opts.Policies.AddMiddleware<T>()` (the global Wolverine path) intentionally does **not** reach
gRPC chains, because its filter is `HandlerChain`-only. Use `grpc.AddMiddleware<T>()` inside
`AddWolverineGrpc(...)` for gRPC-targeted middleware.
:::

### `grpc.AddPolicy<T>()` / `IGrpcChainPolicy` (structural customization)

For changes that go beyond middleware weaving, such as inspecting service names or conditionally
modifying chain configuration, implement `IGrpcChainPolicy` and register it via `AddPolicy`:

```csharp
public static class OrderAudit
{
    public static void Before(ServerCallContext context) { /* ... */ }
}

public class AuditedOrdersPolicy : IGrpcChainPolicy
{
    public void Apply(
        IReadOnlyList<GrpcServiceChain> protoFirstChains,
        IReadOnlyList<CodeFirstGrpcServiceChain> codeFirstChains,
        IReadOnlyList<HandWrittenGrpcServiceChain> handWrittenChains,
        GenerationRules rules,
        IServiceContainer container)
    {
        foreach (var chain in protoFirstChains.Where(c => c.ProtoServiceName == "Orders"))
            chain.Middleware.Add(new MethodCall(typeof(OrderAudit), nameof(OrderAudit.Before)));
    }
}

builder.Services.AddWolverineGrpc(grpc =>
{
    grpc.AddPolicy<AuditedOrdersPolicy>();
    // or directly: grpc.AddPolicy(new AuditedOrdersPolicy());
});
```

`IGrpcChainPolicy.Apply` receives all three chain kinds as typed lists, so policy implementations
get full access to gRPC-specific properties (`ProtoServiceName`, `ServiceContractType`, etc.)
without casting. It is called when `MapWolverineGrpcServices()` runs, after `AddMiddleware<T>()` weaving.
Setting `Idempotency` on a gRPC chain has no effect. To refuse repeated calls, use
[`[Deduplicated]`](./deduplication).

::: warning Not for every kind of call
**Middleware doesn't run for client streaming or bidirectional streaming**, whether it comes from a policy or from
`grpc.AddMiddleware<T>()`. The audit above only sees unary and server-streaming calls. For something that has to see every
call, use an ASP.NET Core [gRPC interceptor](https://learn.microsoft.com/aspnet/core/grpc/interceptors).
:::

## Endpoint metadata and `[Authorize]`

Everything above runs *inside* the generated method, which is the wrong side of the router for
authorization. `AuthorizationMiddleware` decides from the endpoint's own metadata, before the
method is entered, so a gRPC `Interceptor` or a Wolverine middleware can only re-implement the
decision, not participate in it: the endpoint carries no policy, a fallback policy cannot back it
up, and default-deny stops being a router guarantee.

Wolverine generates the type that gets mapped, so an `[Authorize]` on your hand-written service
class is never seen by the router either. `ConfigureEndpoints` is the seam that reaches the real
ASP.NET endpoint. It's the gRPC counterpart to
[`WolverineHttpOptions.ConfigureEndpoints`](../http/policies):

```csharp
builder.Services.AddWolverineGrpc(grpc =>
{
    // every Wolverine-managed gRPC endpoint, one line
    grpc.RequireAuthorizeOnAll("scanner");

    // or reach the endpoint yourself
    grpc.ConfigureEndpoints(chain =>
    {
        if (chain.ServiceType == typeof(IScannerService))
        {
            chain.RequireAuthorization("scanner");
        }
    });
});
```

The lambda takes `IGrpcChain`, which is what the three chain kinds have in common for this purpose:
an `IChain` for the middleware pipeline, an `IEndpointConventionBuilder` for endpoint metadata, and
`ServiceType`, which is the stub, the `[ServiceContract]` interface, or the service class the chain
was built from. Per-RPC targeting needs nothing new, because every gRPC endpoint already carries
`GrpcMethodMetadata`:

```csharp
grpc.ConfigureEndpoints(chain => chain.Add(builder =>
{
    var method = builder.Metadata.OfType<GrpcMethodMetadata>().FirstOrDefault();
    if (method?.Method.Name == "MatchTemplates")
    {
        builder.Metadata.Add(new AuthorizeAttribute("scanner"));
    }
}));
```

With this, `[Authorize]` and the constants that name your policies can move off the
`[ServiceContract]` assembly your clients reference, and ASP.NET's `AuthorizationMiddleware` stays
the enforcer.

::: warning
This reaches the chains Wolverine *generates* a type for. A hand-written service class that
Wolverine maps directly (one with no `HandWrittenGrpcServiceChain`) has no chain to configure, so
put conventions on it where you map it.
:::

## Observability

The service shim invokes `IMessageBus` on the same `ExecutionContext` as the inbound gRPC request,
so `Activity.Current` carries over and every Wolverine handler span becomes a child of the
ASP.NET Core hosting span. A single trace covers the full call with nothing extra to set up. If you
already export an OpenTelemetry pipeline for Wolverine messaging handlers, it picks up gRPC traffic
too.

### Registering OpenTelemetry

Add the `"Wolverine"` ActivitySource alongside the ASP.NET Core and gRPC sources:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddSource("Wolverine")                  // Wolverine handler activities
        .AddAspNetCoreInstrumentation()          // ASP.NET Core hosting activities
        .AddGrpcClientInstrumentation()          // outbound gRPC calls
        .AddOtlpExporter());
```

See [Instrumentation and Metrics](/guide/logging) for the full set of Wolverine ActivitySource tags
and semantic conventions.

::: warning
Cross-process traceparent propagation depends on real HTTP/2, because it goes through `HttpClient`'s
diagnostic handler on the client and ASP.NET Core hosting diagnostics on the server. Integration
tests based on `Microsoft.AspNetCore.TestHost.TestServer` bypass that layer, so the client's
TraceId won't reach the server in tests even though it does in production. Use real hosts or
`WebApplicationFactory` with a loopback port if you need to assert end-to-end propagation.
[Testing on a real port](./hosting-and-testing#testing-on-a-real-port) shows how, and what else a test in memory hides.
:::
