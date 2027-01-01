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

`[Deduplicated]` goes on an RPC method of a code-first contract, whether Wolverine generates the service or you write
the class yourself:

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

On a proto-first stub or a hand-written service class, it goes on the class and applies to every RPC of that service.
Every call to the service then needs a key, unless you set `Required = false`:

| Service | On one RPC | On every RPC |
|---|---|---|
| Code-first contract, generated service | on the contract's method | on each method of the contract |
| Hand-written service class | on the contract's method | on the class, if it only has unary methods |
| Proto-first stub | not possible | on the stub |
| Concrete class over a proto-generated base class | not possible | not possible |

An attribute on the contract's method wins over the one on the class.

::: warning Anywhere else it does nothing
On a method of a hand-written class or a proto-first stub, or on a concrete class over a proto-generated base class,
`[Deduplicated]` **is ignored, and a repeated call runs again**. If the attribute is also in a place from the table, that one
and its settings apply. When the application starts, Wolverine logs a warning that names the method, unless both have the same
settings.
:::

To deduplicate one unary RPC of a proto-first service, put the attribute on the
[message handler](/guide/durability/idempotency#logical-message-deduplication) behind it, and take the key from a member of
the request:

```csharp
public static class CreateOrderHandler
{
    [Deduplicated(ValueSource.InputMember, nameof(CreateOrder.OrderKey))]
    public static OrderReply Handle(CreateOrder request) => new() { /* ... */ };
}
```

The caller of a repeated call gets `AlreadyExists` here too. **That only goes for a unary RPC.** A repeated call to a
server-streaming one ends with `OK` and no items, as if there was nothing to send. The handler doesn't see the
`idempotency-key` metadata, so a plain `[Deduplicated]` on it fails every call that comes in over gRPC.

### What the caller gets

The attribute on the service reads the key from the metadata of the call. With `Durability.MessageDeduplicationMode` turned
on (the default since 7.0, unless you set it to `None` or call `RestoreV6Defaults()`), `CreateOrder` now:

- runs normally for the first call carrying a given `idempotency-key`
- throws `RpcException` with **`StatusCode.AlreadyExists`** for any later call carrying the same key
  within the [deduplication window](/guide/durability/idempotency#the-deduplication-window), with the detail
  `A call with this 'idempotency-key' has already been claimed`
- throws `RpcException` with **`StatusCode.InvalidArgument`** for a call carrying no key at all

Both codes come from [AIP-193](https://google.aip.dev/193), the same table that
[`WolverineGrpcExceptionInterceptor`](/guide/grpc/errors) already maps ordinary .NET exceptions
through, so a client sees deduplication refusals in the shape it already handles every other refusal
in.

Throwing rather than returning isn't a matter of style. A unary RPC has to produce a response
message, and there's no honest response body for "this was already done", so the status is the answer.

::: info The refusal says "claimed" <Badge type="tip" text="7.3" />
Before 7.3 the detail read `A call with this 'idempotency-key' has already been handled`. The key is claimed before
the call is forwarded, so a refused key does not prove the work behind it was done (see
[A hard kill strands the key](#failed-calls-do-not-poison-the-key), and
[Claiming the key on a lease](#claiming-the-key-on-a-lease) to shorten that). The status code is still `AlreadyExists`.
A client that matched on the old text needs to match the new one, or better, on the status code alone.
:::

## Sending the key

```csharp
var headers = new Metadata { { "idempotency-key", $"{scheduleId}|{occurrence:O}" } };
var reply = await client.CreateOrder(request, new CallContext(new CallOptions(headers)));
```

::: warning
gRPC metadata keys are lower-case. `Grpc.Core.Metadata` turns `Idempotency-Key` into `idempotency-key` for you, but not
every client in another language does. Wolverine lower-cases the configured header name on the server side, so
`[Deduplicated]` and `[Deduplicated("Idempotency-Key")]` both match a client sending `idempotency-key`.
:::

## Which RPC shapes are supported

The logical id lives in request metadata, which every call shape carries. But the generated method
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

Where Wolverine reads the attribute (see the [table above](#deduplicating-an-rpc)), asking for deduplication on a shape that
cannot support it is a **bootstrap failure** naming the method, not a silently unprotected RPC. If the shape is in the table
and only the `CallContext` parameter is missing, add it. A `CallContext` doesn't help a shape that isn't in the table, so
drop the attribute there. When a hand-written class has a streaming method too, move the attribute from the class to the
unary methods of its contract.

## Other key sources

Unlike message handlers and HTTP endpoints, gRPC services can only source the id from request
metadata. `ValueSource.InputMember` and friends are rejected at bootstrap: the generated wrapper
forwards the request to the message bus rather than binding its members, so there is no place to
read one from.

## Failed calls do not poison the key

A gRPC service method is never enrolled in a Wolverine transaction of its own: it forwards to the
bus, and any transaction belongs to the handler on the other side. So the claim is always already
committed by the time the forward runs, and Wolverine always issues a compensating release when the
call throws. A retry with the same key gets through.

::: warning A hard kill strands the key
That compensating release only runs in a live process. If the service is killed outright while the call is running
(a pod eviction, an out of memory kill, a crash), the release never runs, and the claim stays in the
deduplication table until the deduplication window ends (24 hours by default). Every retry with that key in the
meantime is refused with `AlreadyExists` and `A call with this 'idempotency-key' has already been claimed`, even though
the work was never done. A graceful shutdown cancels the call, which fails, and the release runs as usual.
[Claiming the key on a lease](#claiming-the-key-on-a-lease) shortens that to the lease.

Message handlers on a durable inbox survive this because a recovered envelope takes its own stranded claim over (see
[When a node dies mid-handler](/guide/durability/idempotency#when-a-node-dies-mid-handler)), but a gRPC call has no
envelope to recover. If the work behind a call must not be lost this way, put the deduplication in the handler's own
transaction instead: use `[Deduplicated(ValueSource.InputMember, ...)]` on a Marten, Polecat, Fisher or EF Core backed
handler behind the method, so that a crash before the commit takes the claim away with it. The cost is that a repeat
which arrives after the work was done is then answered with `AlreadyExists` and no response, as
[A call that gets no response](./errors#a-call-that-gets-no-response) describes, rather than refused before it reaches
the bus.
:::

## Claiming the key on a lease <Badge type="tip" text="7.3" />

You can make a hard kill strand the key for a short lease instead of the whole window. With a lease, the call
claims its key only for the lease while it runs. When the call succeeds, Wolverine extends the claim to the
deduplication window, so a repeat is refused exactly as before. When the call fails, the claim is released as
before. If the process is killed while the call runs, the claim is left behind with only the lease on it, and the
first call with the same key after the lease has run out takes the claim over and runs.

Turn it on for one method with `LeaseInSeconds`:

```csharp
[ServiceContract]
[WolverineGrpcService]
public interface IOrderService
{
    // Held for two minutes while the call runs, for the deduplication window once it succeeds
    [Deduplicated(LeaseInSeconds = 120)]
    Task<OrderReply> CreateOrder(CreateOrder request, CallContext context = default);
}
```

Or for every `[Deduplicated]` gRPC method that doesn't set its own, with `Durability.DeduplicationLease`:

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.Durability.DeduplicationLease = 5.Minutes();
});
```

`LeaseInSeconds = DeduplicatedAttribute.NoLease` turns the application-wide lease off again for one method. The
lease is off by default, so a method you don't change claims for the whole window from the start, as it always has.

The length of the lease is a trade-off, so pick it with your slowest calls in mind:

* **Too short**, and a retry of a call that's still running is taken for a retry of a call that died. The retry takes
  the claim over and runs, so the work runs twice. Once that has happened, whichever of the two calls finishes
  first extends or releases the claim for both of them.
* **Too long**, and a key stranded by a hard kill is refused for that much longer.

Set it comfortably above the time a call takes. Five minutes is a reasonable starting point for calls that take
seconds. A lease as long as the deduplication window or longer does nothing, and the claim is made for the window.

A few things you might want to know about this:

* "Expired" is judged by the application's clock: the `TimeProvider` registered in the container, or the system
  clock when there isn't one.
* A claim for the whole window that has expired but that the reaper hasn't removed yet can also be taken over by a
  leased claim, where the ordinary claim would refuse it until the reaper got to it.
* The leased claim is supported by the PostgreSQL, SQL Server, MySQL and SQLite message stores, and so by Marten,
  Polecat, Fisher and EF Core backed applications. It needs no schema migration. A store that doesn't support it,
  or a custom `IMessageDeduplicator`, gets the ordinary claim for the whole window. See
  [Claiming on a lease](/guide/durability/idempotency#claiming-on-a-lease) for the store side.
* Services generated ahead of time with `codegen write` pick the lease up once they're generated again.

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
