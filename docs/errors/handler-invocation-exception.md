# HandlerInvocationException

`Wolverine.Runtime.Handlers.HandlerInvocationException` in the `WolverineFx` package.

One handler of a message type with several handler types failed during `IMessageBus.InvokeAsync(message)`. Since Wolverine 7.0, every handler type gets its own handler chain, with its own transaction and error handling. `InvokeAsync(message)` runs those chains inline, one after another in discovery order, and the first failure stops the run. The failure is rethrown as this exception, with the original as the inner exception.

The message names the handler type that failed, the original error, the handler types that already completed, and the ones that did not run. The `MessageType` and `HandlerType` properties carry the same information.

**The chains that ran before the failing one have already committed. They are not rolled back.**

## What to do

- Fix the failure in the inner exception, as you would for any handler.
- If the handlers must succeed or fail together, they belong in one handler type, so they run in one chain and one transaction.
- If they are independent, consider publishing the message instead of invoking it. Each handler then runs on its own local queue with its own retries, and one failing does not stop the others:

```cs
await bus.PublishAsync(new OrderCreated(orderId));
```

- Catch this exception around `InvokeAsync()` if the caller needs to know which handler types ran:

```cs
try
{
    await bus.InvokeAsync(new OrderCreated(orderId));
}
catch (HandlerInvocationException e)
{
    logger.LogError(e.InnerException, "{HandlerType} failed for {MessageType}", e.HandlerType, e.MessageType);
}
```

## Related

- [Multiple handlers for the same message type](/guide/handlers/)
- [InvokeAsync with several handler types](/guide/migration#invokeasync-and-streamasync-with-several-handler-types)
- [AmbiguousHandlerChainException](./ambiguous-handler-chain-exception)

<AiSkillCallout covers="Wolverine.Runtime.Handlers.HandlerInvocationException" />
