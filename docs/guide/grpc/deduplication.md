# Idempotency Keys

<Badge type="tip" text="6.31" />

::: tip
This is the gRPC half of Wolverine's [logical message
deduplication](/guide/durability/idempotency#logical-message-deduplication). Read that page first
for the storage, the retention window, and how to turn it off.
:::

A unary RPC that creates something has the same at-most-once problem as an HTTP `POST`: the client
retries after a deadline it cannot distinguish from a failure, an operator triggers the call twice,
a queued call replays when connectivity returns.

Wolverine reads the logical id from the call's **request metadata**, under the conventional
`idempotency-key` key.

## Deduplicating an RPC

`[Deduplicated]` goes on the individual RPC method, on any of the three service flavours -- proto-first
stubs, code-first contracts, and hand-written service classes:

```csharp
[ServiceContract]
[WolverineGrpcService]
public interface IOrderService
{
    [Deduplicated]
    Task<OrderReply> CreateOrder(CreateOrder request, CallContext context = default);

    // Untouched — the requirement is resolved per RPC, not per service
    Task<OrderReply> GetOrder(GetOrder request, CallContext context = default);
}
```

Putting it on the service type instead applies it to every RPC on that service; a method-level
attribute always wins over the type-level one.

With `Durability.MessageDeduplicationMode` turned on (the default since 7.0, unless you set it to `None` or call
`RestoreV6Defaults()`), `CreateOrder` now:

- runs normally for the first call carrying a given `idempotency-key`
- throws `RpcException` with **`StatusCode.AlreadyExists`** for any later call carrying the same key
  within the [deduplication window](/guide/durability/idempotency#the-deduplication-window), with the detail
  `A call with this 'idempotency-key' has already been claimed`
- throws `RpcException` with **`StatusCode.InvalidArgument`** for a call carrying no key at all

Both codes come from [AIP-193](https://google.aip.dev/193) -- the same table
[`WolverineGrpcExceptionInterceptor`](/guide/grpc/errors) already maps ordinary .NET exceptions
through, so a client sees deduplication refusals in the shape it already handles every other refusal
in.

Throwing rather than returning is not a stylistic choice. A unary RPC has to produce a response
message, and there is no honest response body for "this was already done" -- the status is the answer.

::: info The refusal says "claimed" <Badge type="tip" text="7.3" />
Before 7.3 the detail read `A call with this 'idempotency-key' has already been handled`. The key is claimed before
the call is forwarded, so a refused key does not prove the work behind it was done (see
[A hard kill strands the key](#failed-calls-do-not-poison-the-key)). The status code is still `AlreadyExists`. A client
that matched on the old text needs to match the new one, or better, on the status code alone.
:::

## Sending the key

```csharp
var headers = new Metadata { { "idempotency-key", $"{scheduleId}|{occurrence:O}" } };
var reply = await client.CreateOrder(request, new CallContext(new CallOptions(headers)));
```

::: warning
gRPC metadata keys are lower-case. `Grpc.Core.Metadata` rejects a key containing upper-case
characters outright, so `Idempotency-Key` will not compile into a working call. Wolverine lower-cases
the configured header name on the server side for exactly this reason, so `[Deduplicated]` and
`[Deduplicated("Idempotency-Key")]` both match a client sending `idempotency-key`.
:::

## Which RPC shapes are supported

The logical id lives in request metadata, which every call shape carries -- but the generated method
has to be able to *await* the claim before doing any work, and it needs a route to the
`ServerCallContext`.

| Flavour | Supported shapes |
|---|---|
| Proto-first | all four (unary, server-streaming, client-streaming, bidirectional) |
| Code-first | unary and client-streaming, with a `CallContext` parameter |
| Hand-written | unary, with a `CallContext` parameter |

The code-first and hand-written limits are the same ones [tenant
detection](/guide/grpc/multi-tenancy) already has: a server-streaming method returns
`IAsyncEnumerable<T>` directly, so its body cannot await, and without a `CallContext` parameter there
is no route to the request metadata at all.

Asking for deduplication on a shape that cannot support it is a **bootstrap failure** naming the
method, not a silently unprotected RPC. Add a `CallContext` parameter, or drop the attribute.

## Other key sources

Unlike message handlers and HTTP endpoints, gRPC services can only source the id from request
metadata. `ValueSource.InputMember` and friends are rejected at bootstrap: the generated wrapper
forwards the request to the message bus rather than binding its members, so there is no place to
read one from.

## Failed calls do not poison the key

A gRPC service method is never enrolled in a Wolverine transaction of its own -- it forwards to the
bus, and any transaction belongs to the handler on the other side. So the claim is always already
committed by the time the forward runs, and Wolverine always issues a compensating release when the
call throws. A retry with the same key gets through.

::: warning A hard kill strands the key
That compensating release only runs in a live process. If the service is killed outright while the call is running
-- a pod eviction, an out of memory kill, a crash -- the release never runs, and the claim stays in the
deduplication table until the deduplication window ends (24 hours by default). Every retry with that key in the
meantime is refused with `AlreadyExists` and `A call with this 'idempotency-key' has already been claimed`, even though
the work was never done. A graceful shutdown cancels the call, which fails, and the release runs as usual. Claiming
keys with a lease, so that a stranded claim expires well before the window ends, is tracked in
[#6809](https://github.com/JasperFx/wolverine/issues/6809).

Message handlers on a durable inbox survive this because a recovered envelope takes its own stranded claim over (see
[When a node dies mid-handler](/guide/durability/idempotency#when-a-node-dies-mid-handler)), but a gRPC call has no
envelope to recover. If the work behind a call must not be lost this way, put the deduplication in the handler's own
transaction instead: use `[Deduplicated(ValueSource.InputMember, ...)]` on a Marten, Polecat, Fisher or EF Core backed
handler behind the method, so that a crash before the commit takes the claim away with it. The cost is that a repeat
which arrives after the work was done is then answered with `AlreadyExists` and no response, as
[A call that gets no response](./errors#a-call-that-gets-no-response) describes, rather than refused before it reaches
the bus.
:::

## Metrics and tracing <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->
Each call to a `[Deduplicated]` method that carries an id is counted once on the
`wolverine.grpc.deduplication.outcomes` counter, tagged by `wolverine.deduplication.outcome`, `rpc.service`,
`rpc.method` and `source` (the service name):

| Outcome | The call was |
|---|---|
| `claimed` | let through, and its claim on the id is kept |
| `duplicate` | refused with `AlreadyExists`, because its id is already claimed |

`rpc.service` and `rpc.method` are the names a client calls, such as `greet.Greeter` and `SayHello`, whichever flavour
the service is written in. A call without an id isn't counted, and neither is one missing a required id, or one that
fails and gives its claim back.

The same outcome is added to the call's span as a `wolverine.deduplication.{outcome}` event. Message handlers count on
`wolverine.deduplication.outcomes` and HTTP endpoints on `wolverine.http.deduplication.outcomes`, so a service that
offers one operation over HTTP and gRPC reads both counters for its full duplicate rate. Services generated ahead of
time with `codegen write` start counting once they're generated again.
