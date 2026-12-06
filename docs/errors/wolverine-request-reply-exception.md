# WolverineRequestReplyException

`Wolverine.Runtime.RemoteInvocation.WolverineRequestReplyException` in the `WolverineFx` package.

A remote invocation failed on the other end. When `IMessageBus.InvokeAsync()` or `InvokeAsync<T>()` routes a message to another service instead of a local handler, the caller waits for a reply. Here the receiving side answered with a failure instead of the reply, and the message, which starts with "Request failed:", carries the receiver's description of what went wrong.

The usual causes:

- **The receiver has no handler** for the message type.
- **The receiver's handler did not produce the requested response type.** The failure lists the cascading messages it did create.
- **The receiver could not send its cascading messages.**
- **With the HTTP transport, the receiver's handler threw**, or the reply could not be read as the requested type.
- **With NATS, nothing subscribes to the subject.** The server answers "no responders" at once.

Over a message broker, a receiver whose handler fails and moves the message to its error queue sends no failure reply. The caller sees a `TimeoutException` instead of this exception.

## What to do

- Read the failure text, then look at the receiving service's logs for the full exception. The caller only sees the description.
- If the receiver has no handler, or returns the wrong type, fix the routing or the handler's return type. Note that the requested response type is returned to the caller, not published as a cascading message.
- Catch the exception where a failed remote call is an expected outcome:

```cs
try
{
    var quote = await bus.InvokeAsync<PriceQuote>(new PriceQuoteRequest("SKU-123"));
}
catch (WolverineRequestReplyException e)
{
    // The receiver failed; e.Message carries the failure detail
}
```

A reply that never arrives is a timeout, not this exception. The default timeout is 5 seconds, and `opts.DefaultRemoteInvocationTimeout` changes it. To stop `InvokeAsync()` from ever going remote, set `opts.EnableRemoteInvocation = false`.

## Related

- [Request/reply with IMessageBus](/guide/messaging/message-bus)
- [The HTTP transport](/guide/http/transport)
- [IndeterminateRoutesException](./indeterminate-routes-exception)

<AiSkillCallout covers="Wolverine.Runtime.RemoteInvocation.WolverineRequestReplyException" />
