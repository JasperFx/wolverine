# SendRejectedException

`Wolverine.Transports.Sending.SendRejectedException` in the `WolverineFx` package.

The destination refused an outgoing message, and retrying cannot change its answer. The transport throws this with the broker's own exception as the inner exception. A connectivity failure is not a rejection, and keeps the ordinary retry.

Today the NATS transport throws it for JetStream publishes the server refuses:

- **The stream is full** under `DiscardPolicy.New`.
- **A `Nats-Expected-*` check failed**, such as `Nats-Expected-Last-Sequence`.
- **The message is larger than the stream allows.**

What happens next depends on the endpoint. An inline sending endpoint (`SendInline()`) with no sending failure policy for this exception does not retry, and `SendAsync()` throws it to the caller. Durable and buffered endpoints keep the message in the outbox and apply their sending failure handling.

## What to do

- Read the inner exception. It is the server's answer, for example a `NatsJSApiException`.
- Fix the cause on the broker side: raise the stream's limits, change its discard policy, or correct the expected-sequence header you set.
- Decide what a refused message should become with a sending failure policy, for example dead-letter it rather than hold it:

```cs
opts.SendingFailure
    .OnException<SendRejectedException>()
    .MoveToErrorQueue();
```

- On an inline endpoint, catch it around `SendAsync()` where the caller can react.

A publish the stream discards as a duplicate `Nats-Msg-Id` is not a rejection. The stream already holds that message, so the send succeeds.

## Related

- [NATS error handling](/guide/messaging/transports/nats)
- [Sending error handling](/guide/messaging/sending-error-handling)

<AiSkillCallout covers="Wolverine.Transports.Sending.SendRejectedException" />
