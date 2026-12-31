# Samples

Eight end-to-end samples live in the
[CritterStackSamples](https://github.com/JasperFx/CritterStackSamples) repository, each in a folder of its own. Most have
three parts (server, client and shared messages). `OrderChainWithGrpc` has four, because it shows a
chain between two Wolverine servers. Each sample is a real Kestrel HTTP/2 host plus separate client
and service projects, so `dotnet run` them side by side.

Each Wolverine sample below points to the closest equivalent in the official
[grpc-dotnet examples](https://github.com/grpc/grpc-dotnet/tree/master/examples), so you can
compare how the same shape looks with and without Wolverine's handler pipeline.

::: tip How to read the comparisons
The official grpc-dotnet examples put the business logic inside the gRPC service method (an
override on `{Service}Base`). Wolverine's samples keep the service method as a one-line forwarder
and put the logic in a plain Wolverine handler. The wire protocol is identical. What changes is
whether your business code knows about gRPC.
:::

## Overview

| Wolverine sample | Shape | Style | Closest grpc-dotnet example |
|---|---|---|---|
| [PingPongWithGrpc](#pingpongwithgrpc)                     | Unary                | Code-first (hand-written)  | [Greeter](https://github.com/grpc/grpc-dotnet/tree/master/examples#greeter) |
| [PingPongWithGrpcStreaming](#pingpongwithgrpcstreaming)   | Server streaming     | Code-first (hand-written)  | [Counter](https://github.com/grpc/grpc-dotnet/tree/master/examples#counter) |
| [GreeterCodeFirstGrpc](#greetercodefirstgrpc)             | Unary, server streaming and client streaming | Code-first (generated) | [Coder](https://github.com/grpc/grpc-dotnet/tree/master/examples#coder) |
| [GreeterProtoFirstGrpc](#greeterprotofirstgrpc)           | Unary, server streaming, client streaming and exception mapping | Proto-first | [Greeter](https://github.com/grpc/grpc-dotnet/tree/master/examples#greeter) |
| [RacerWithGrpc](#racerwithgrpc)                           | Bidirectional streaming | Code-first (hand-written) | [Racer](https://github.com/grpc/grpc-dotnet/tree/master/examples#racer) |
| [GreeterWithGrpcErrors](#greeterwithgrpcerrors)           | Unary with rich error details | Code-first (hand-written) | (no direct equivalent, the closest is Greeter with a custom interceptor) |
| [ProgressTrackerWithGrpc](#progresstrackerwithgrpc)       | Server streaming with cancellation | Code-first (generated) | [Progressor](https://github.com/grpc/grpc-dotnet/tree/master/examples#progressor) |
| [OrderChainWithGrpc](#orderchainwithgrpc)                 | Chain of two Wolverine servers via typed client | Code-first (hand-written) | (no direct equivalent, grpc-dotnet assumes users hand-write propagation) |

## PingPongWithGrpc

Layout: [`PingPongWithGrpc/`](https://github.com/JasperFx/CritterStackSamples/tree/main/PingPongWithGrpc)
with three projects: `Messages`, `Ponger` (server) and `Pinger` (client).

The minimal unary case. A `Pinger` client sends a `PingRequest` and the `Ponger` server replies with
a `PongReply`. The gRPC service is one line, because the handler does all the work:

```csharp
public Task<PongReply> Ping(PingRequest request, CallContext context = default)
    => Bus.InvokeAsync<PongReply>(request, context.CancellationToken);
```

The handler (`public static PongReply Handle(PingRequest)`) lives in the server project and knows
nothing about gRPC. It's exactly the same handler you'd write for messaging or HTTP.

**What to copy**: `[ServiceContract]` and `WolverineGrpcServiceBase` with a one-line forward to
`Bus.InvokeAsync<T>`. This is the standard pattern for every code-first unary RPC.

### Compared to grpc-dotnet's Greeter

grpc-dotnet's Greeter example overrides `Greeter.GreeterBase.SayHello` and returns the
`HelloReply` directly from the override. Both approaches produce the same HTTP/2 frames on the
wire. The difference:

- grpc-dotnet Greeter: the business code is on the gRPC service class
- Wolverine PingPong: the business code is on a plain handler, and the gRPC service is a forwarder

That separation is what lets the same handler back HTTP, messaging and gRPC at the same time, and
it's the main thing Wolverine brings to gRPC.

## PingPongWithGrpcStreaming

Layout: [`PingPongWithGrpcStreaming/`](https://github.com/JasperFx/CritterStackSamples/tree/main/PingPongWithGrpcStreaming).

Same shape as PingPong, but the server emits a stream of replies. The handler returns
`IAsyncEnumerable<PongReply>`, and the service shim forwards through `Bus.StreamAsync<T>`:

```csharp
public IAsyncEnumerable<PongReply> PingStream(PingStreamRequest request, CallContext context = default)
    => Bus.StreamAsync<PongReply>(request, context.CancellationToken);
```

**What to copy**: the three parts, which are a `[ServiceContract]` returning `IAsyncEnumerable<T>`,
the one-line `Bus.StreamAsync<T>` forward, and a handler with `[EnumeratorCancellation]`. See
[Streaming](./streaming) for the full pattern.

### Compared to grpc-dotnet's Counter

grpc-dotnet's Counter example overrides `Counter.CounterBase.Count(Request, responseStream,
context)`, writing to the `IServerStreamWriter<T>` inside a loop. The Wolverine sample's handler
is a plain `async IAsyncEnumerable<T> Handle(...)` method, with no `IServerStreamWriter<T>` reference
and no `WriteAsync` call. Wolverine's adapter does the `WriteAsync` for you.

So the exact same handler can also be invoked in-process via `IMessageBus.StreamAsync<T>`, for
testing or for callers that don't use gRPC.

## GreeterCodeFirstGrpc

Layout: [`GreeterCodeFirstGrpc/`](https://github.com/JasperFx/CritterStackSamples/tree/main/GreeterCodeFirstGrpc)
with three projects: `Messages`, `Server` and `Client`.

The sample for the generated implementation. The server project holds only handlers and one
registration line. No concrete service class is written, and the interface in `Messages`
carries only `[ServiceContract]`, so that project references `protobuf-net.Grpc` and nothing from
Wolverine:

```csharp
[ServiceContract]
public interface IGreeterCodeFirstService
{
    Task<GreetReply> Greet(GreetRequest request, CallContext context = default);
    IAsyncEnumerable<GreetReply> StreamGreetings(StreamGreetingsRequest request, CallContext context = default);
    Task<GreetingSummary> CollectGreetings(IAsyncEnumerable<GreetRequest> requests, CallContext context = default);
}
```

It uses all three generated shapes: unary, server streaming and client streaming. The
`CollectGreetings` method mirrors the proto-first sample's RPC of the same name, but the client
side is just an `IAsyncEnumerable<GreetRequest>` handed to the interface proxy, with no
request-stream writer to manage.

At startup, `MapWolverineGrpcServices()` generates `GreeterCodeFirstServiceGrpcHandler` for the
registered interface and maps it. The server project's `Program.cs` is two lines beyond a standard
Wolverine host: `AddCodeFirstGrpc()` and an `AddWolverineGrpc()` call that names the contract. No
`IncludeAssembly` is needed, because nothing in `Messages` is discovered by scanning:

```csharp
builder.Host.UseWolverine();
builder.Services.AddCodeFirstGrpc();
builder.Services.AddWolverineGrpc(grpc => grpc.IncludeCodeFirstContract<IGreeterCodeFirstService>());
```

Putting `[WolverineGrpcService]` on the interface and scanning the `Messages` assembly with
`opts.Discovery.IncludeAssembly(...)` is the equivalent attribute-driven form. It costs the
contracts project a `WolverineFx.Grpc` reference, and none of the samples uses it any more. See
[Registering a contract without the attribute](./contracts#registering-a-contract-without-the-attribute).

### Compared to grpc-dotnet's Coder

grpc-dotnet's Coder example is also code-first (protobuf-net.Grpc), but the service author
writes a concrete class that inherits from a base class and implements each method by hand. The
Wolverine sample produces the identical wire protocol with no service class code at all: the
generated `GreeterCodeFirstServiceGrpcHandler` does the job that the hand-written class does in
the official example.

## ProgressTrackerWithGrpc

Layout: [`ProgressTrackerWithGrpc/`](https://github.com/JasperFx/CritterStackSamples/tree/main/ProgressTrackerWithGrpc)
with three projects: `Messages`, `Server` and `Client`.

A realistic server-streaming sample built on the generated-implementation path. The client submits
a job description, and the server streams back one `JobProgress` update per completed step. The handler
simulates work with a configurable per-step delay and yields progress as it goes:

```csharp
public static async IAsyncEnumerable<JobProgress> Handle(
    RunJobRequest request,
    [EnumeratorCancellation] CancellationToken cancellationToken)
{
    for (var step = 1; step <= request.Steps; step++)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Delay(request.StepDelayMs, cancellationToken);

        var pct = (int)(step * 100.0 / request.Steps);
        yield return new JobProgress
        {
            Step = step,
            TotalSteps = request.Steps,
            PercentComplete = pct,
            Message = $"[{request.JobName}] Completed step {step}/{request.Steps}"
        };
    }
}
```

The client shows both the happy path (all steps complete) and mid-stream cancellation:

```csharp
// Full job
await foreach (var p in tracker.RunJob(new RunJobRequest { JobName = "build", Steps = 10, StepDelayMs = 100 }))
    Console.WriteLine($"  [{p.PercentComplete,3}%] {p.Message}");

// Cancel mid-stream at step 3
using var cts = new CancellationTokenSource();
try
{
    await foreach (var p in tracker.RunJob(request, cts.Token))
    {
        Console.WriteLine($"  [{p.PercentComplete,3}%] {p.Message}");
        if (p.Step == 3) cts.Cancel();
    }
}
catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled)
{
    Console.WriteLine("  Job cancelled by client.");
}
```

### Compared to grpc-dotnet's Progressor

grpc-dotnet's Progressor example writes to `IServerStreamWriter<T>` directly inside the service
override to report a countdown. The Wolverine sample has no service layer to look at: the handler
is a plain `IAsyncEnumerable<T>` method that knows nothing about gRPC. The progress stream and the
cancellation are identical on the wire, and only the way you write them differs.

## GreeterProtoFirstGrpc

Layout: [`GreeterProtoFirstGrpc/`](https://github.com/JasperFx/CritterStackSamples/tree/main/GreeterProtoFirstGrpc)
with `Messages`, `Server`, `Client`.

A proto-first sample that covers four things at once: unary RPC, server streaming, client
streaming and the default mapping from exception to `StatusCode`. The `.proto` declares `SayHello`
(unary), `StreamGreetings` (server streaming) and `CollectGreetings` (client streaming),
Grpc.Tools generates `Greeter.GreeterBase`, and a single line hands the rest to Wolverine:

```csharp
[WolverineGrpcService]
public abstract class GreeterGrpcService : Greeter.GreeterBase;
```

That's the whole service. Wolverine generates the concrete `GreeterGrpcHandler` wrapper at
startup, and the `Handle` methods on `GreeterHandler` supply the behaviour. That includes the
client-streaming handler, which receives the whole inbound stream as
`IAsyncEnumerable<HelloRequest>` and folds it into one `GreetingSummary` (see
[Client streaming](./streaming#client-streaming)).

**What to copy**: the abstract-stub pattern for proto-first, the
`IAsyncEnumerable<TRequest> → Task<TResponse>` handler shape for client streaming, and how
throwing `ArgumentException`, `KeyNotFoundException` or `InvalidOperationException` from a handler
gives the client the matching gRPC `StatusCode` (see [Error Handling](./errors)).

### Compared to grpc-dotnet's Greeter

grpc-dotnet's Greeter is also proto-first, so it's the closest comparison. The difference:

- grpc-dotnet: `public class GreeterService : Greeter.GreeterBase { override Task<HelloReply> SayHello(...) { ... } }`, and the override is where the logic lives
- Wolverine: an abstract stub and a plain `GreeterHandler.Handle`, with no override and no gRPC types in the handler

The Wolverine sample also shows the exception mapping: it throws a regular .NET exception, and the
client receives the correct `RpcException.StatusCode`. The grpc-dotnet Greeter doesn't show this,
because it has no handler pipeline to map from.

## RacerWithGrpc

Layout: [`RacerWithGrpc/`](https://github.com/JasperFx/CritterStackSamples/tree/main/RacerWithGrpc)
with `RacerContracts`, `RacerServer`, `RacerClient`.

Bidirectional streaming via a manual per-item bridge. The client sends a stream of race commands,
and for each command the server streams back race updates. The bridge pattern:

```csharp
public async IAsyncEnumerable<RacePosition> RaceAsync(
    IAsyncEnumerable<RacerUpdate> updates,
    CallContext context = default)
{
    await foreach (var update in updates.WithCancellation(context.CancellationToken))
    {
        await foreach (var position in bus.StreamAsync<RacePosition>(update, context.CancellationToken))
        {
            yield return position;
        }
    }
}
```

**What to copy**: the "one Wolverine stream per incoming command" shape. This is how you serve bidi
from a code-first contract. For a proto-first stub, Wolverine
[generates the same loop](./streaming#proto-first-generated-wrapper-1). `IMessageBus.StreamAsync<TRequest, TResponse>` exists, but it's the *client-streaming*
primitive (a stream of requests folded into a single response), not a bidi loop.

### Compared to grpc-dotnet's Racer

grpc-dotnet's Racer is also bidi and is where this sample's name comes from. Differences:

- grpc-dotnet Racer: reads `requestStream` and writes `responseStream` in parallel inside the
  service override, driving both sides directly
- Wolverine RacerWithGrpc: reads the request stream, fans each item into a server-streaming
  Wolverine call, and re-emits the updates

The Wolverine version makes sense when **each incoming message has its own stream of responses**
(start, progress, finished). If your bidi is truly peer-to-peer with no per-item correlation,
grpc-dotnet's direct pattern may be a better fit, or better yet, a Wolverine saga with outbound
streaming.

## GreeterWithGrpcErrors

Layout: [`GreeterWithGrpcErrors/`](https://github.com/JasperFx/CritterStackSamples/tree/main/GreeterWithGrpcErrors)
with `Messages`, `Server`, `Client`, and a `README.md` walking through both error paths.

The sample for rich errors. It shows both halves of the `google.rpc.Status` pipeline:

1. **Validation becomes a `BadRequest`.** A FluentValidation rule on the request DTO fails, and the
   `UseFluentValidationGrpcErrorDetails()` bridge turns each `ValidationFailure` into a
   `BadRequest.FieldViolation` on the wire
2. **A domain exception becomes a `PreconditionFailure`.** An inline
   `MapException<GreetingForbiddenException>(...)` maps a policy-violation exception to
   `StatusCode.FailedPrecondition` with a structured `PreconditionFailure.Violation` attached

The client catches `RpcException`, calls `GetRpcStatus()`, and unpacks each `Any` to render the
field-level errors or the precondition violation.

**What to copy**: the full opt-in pipeline, which is `UseGrpcRichErrorDetails`,
`UseFluentValidationGrpcErrorDetails`, an inline `MapException`, and `GetRpcStatus` with
`Any.Unpack<T>` on the client. It mirrors how you'd wire `ProblemDetails` and
`ValidationProblemDetails` on the HTTP side.

### Compared to grpc-dotnet examples

There's no direct equivalent in the grpc-dotnet repo. The official examples demonstrate `Status`
via a custom interceptor that the service author writes from scratch. The Wolverine sample
shows the same outcome with no custom interceptor code in the service project: the opt-in
pipeline, a bridge package and a declared mapping per exception do the work.

## OrderChainWithGrpc

Layout: [`OrderChainWithGrpc/`](https://github.com/JasperFx/CritterStackSamples/tree/main/OrderChainWithGrpc)
with four projects: `Contracts`, `OrderServer` (upstream, port 5006), `InventoryServer`
(downstream, port 5007), and `OrderClient` (a plain grpc-dotnet console that kicks the chain off).

This sample shows two things that none of the others can:

1. **Envelope headers pass from one Wolverine service to the next, with no code of your own.**
   The upstream handler injects `IInventoryService` (registered via
   `AddWolverineGrpcClient<IInventoryService>()`) and calls it like any other collaborator, without
   building `Metadata`, setting `CallOptions` or writing an interceptor. The downstream handler sees
   the upstream `IMessageContext.CorrelationId`, and the upstream `TenantId` because `InventoryServer`
   sets `TrustTenantIdHeader = true`. It echoes both back on the reply, and the client prints them so
   you can see that they were kept.
2. **A typed exception makes the round trip.** The downstream handler throws
   `KeyNotFoundException` when the SKU is `UNKNOWN`. The server-side exception interceptor maps
   it to `StatusCode.NotFound`. The upstream's *client-side* exception interceptor translates
   that back to `KeyNotFoundException` at the handler's call site, and when the handler rethrows,
   the upstream's server-side interceptor maps it to `NotFound` again for the external caller. No
   code of yours translates between the layers.

The one registration line that makes it work (see `OrderServer/Program.cs`):

<!-- snippet: sample_order_chain_add_wolverine_grpc_client -->
<a id='snippet-sample_order_chain_add_wolverine_grpc_client'></a>
```cs
// The one new registration line compared to a normal Wolverine gRPC server. Wolverine resolves
// IInventoryService into any handler (like PlaceOrderHandler) that asks for it, routes the call
// through the typed gRPC client, and stamps envelope headers automatically. No GrpcChannel, no
// Metadata wiring, no custom interceptors.
builder.Services.AddWolverineGrpcClient<IInventoryService>(o =>
{
    // http://localhost:5007 in appsettings.json
    o.Address = new Uri(builder.Configuration["InventoryServer:Url"]!);
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/OrderChainWithGrpc/OrderServerProgram.cs#L37-L47' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_order_chain_add_wolverine_grpc_client' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

**What to copy**: `AddWolverineGrpcClient<T>()` in the calling service, and an ordinary Wolverine
handler that takes the typed client as a method parameter. Wolverine and `Grpc.Net.ClientFactory`
handle the rest for you: envelope propagation, exception mapping and channel management.

### Running the sample

```bash
# From the root of a CritterStackSamples clone, in three terminals, bottom-up:
dotnet run --project OrderChainWithGrpc/InventoryServer
dotnet run --project OrderChainWithGrpc/OrderServer
dotnet run --project OrderChainWithGrpc/OrderClient
```

The client calls as tenant `acme`. Its success path prints the reservation, the correlation id seen
at the OrderServer and at the InventoryServer, and the tenant id the InventoryServer saw. The
failure path prints the `NotFound` that the upstream server returns.

### Compared to grpc-dotnet examples

There's no direct equivalent in the grpc-dotnet repo. The official examples assume users
hand-write client interceptors for anything they want stamped on outgoing calls, and none of the
shipped examples chains one service's handler into another service's RPC. The Wolverine sample
does all of that with a single registration line, because passing the context along and bringing
typed exceptions back are exactly what the `AddWolverineGrpcClient<T>()` extension is for.

## Related

- [Index](./): overview and getting started
- [How gRPC Handlers Work](./handlers): why the samples can keep their service classes tiny
- [Code-First and Proto-First Contracts](./contracts): pick the style each sample uses
- [Streaming](./streaming): the streaming shapes that five of these samples use
- [Error Handling](./errors): the pipeline `GreeterWithGrpcErrors` uses end to end
- [Typed gRPC Clients](./client): the full reference for the `AddWolverineGrpcClient<T>()` extension
  that `OrderChainWithGrpc` uses
