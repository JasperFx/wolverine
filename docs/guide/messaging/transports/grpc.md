# gRPC Message Transport <Badge type="tip" text="7.3" />

::: info
This page is about using gRPC as a *message transport* between Wolverine nodes. To expose your Wolverine handlers
to gRPC clients as gRPC *services*, see [gRPC Services with Wolverine](/guide/grpc/) instead.
:::

The `WolverineFx.Grpc` package includes a lightweight point to point transport that sends Wolverine messages from one
node straight to another over gRPC, with no message broker in between. Like the [TCP transport](./tcp), it's most
useful for development, testing, or simple point to point links where standing up a broker isn't worth it. Before you
reach for it in production, read the limitations below carefully.

To listen for messages, use `ListenAtGrpcPort()`:

```csharp
builder.UseWolverine(opts =>
{
    // Starts an embedded gRPC server for Wolverine messages on port 5100
    opts.ListenAtGrpcPort(5100);
});
```

And to send messages to another node, use `ToGrpcEndpoint()`:

```csharp
builder.UseWolverine(opts =>
{
    opts.PublishMessage<ShipOrder>().ToGrpcEndpoint("shipping-service", 5100);
});
```

`InvokeAsync<T>()` over this transport reads the reply straight off the unary gRPC response, so request/reply works
without a reply listener on the sending node.

## Limitations

### It is never durable

The gRPC transport has no durable mode, on either side:

* `UseDurableOutbox()` on a gRPC sending endpoint, or `UseDurableInbox()` on a gRPC listener, is refused at startup
  with an `InvalidOperationException`.
* The `opts.Policies.UseDurableOutboxOnAllSendingEndpoints()` and `opts.Policies.UseDurableInboxOnAllListeners()`
  policies skip any endpoint that cannot be durable, and they do so *without a warning*. A gRPC endpoint under one of
  those policies quietly stays `BufferedInMemory`.

That means a message can be lost. If the sending process is killed after its handler committed and before the message
went out, nothing brings the message back after a restart. If you need the outbox guarantee between two services, use
a message broker or one of the database backed transports.

A buffered listener also loses the messages that wait in its memory
[when it stops](/guide/messaging/listeners#when-a-buffered-listener-stops), and logs how many. With `ProcessInline()` none
wait there.

### Inline sending gives up quickly

With `SendInline()`, a send that fails is retried three times, after 50, 100 and 250 milliseconds, and then the message
is discarded with an `Information` level log message. The handler that sent it has already returned by then, so if the
receiving node is down for more than about half a second, the message is gone and the sender succeeded anyway. The
default buffered mode keeps the message in memory and keeps trying until the receiver comes back (or the sending
process stops), so for this transport buffered is the *safer* choice, the opposite of the general advice for
non-durable endpoints in [Endpoint Types](/guide/runtime#endpoint-types).

### The listener is open

`ListenAtGrpcPort()` binds every network interface (`0.0.0.0`), over HTTP/2 without TLS, and the sender always
connects over `http://`. There's no setting today for TLS or for binding a single interface, so keep the port off
any network you don't trust.
