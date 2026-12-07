# AmbiguousHandlerChainException

`Wolverine.Runtime.Handlers.AmbiguousHandlerChainException` in the `WolverineFx` package.

Something asked for the single handler chain of a message type that has several. Since Wolverine 7.0, every handler type of a message gets its own handler chain, so a message type with two handler classes has two chains. The message names the message type and its handler types. It is thrown in two places:

- **`InvokeAsync<T>()` or `StreamAsync<T>()`** asked for a `T` response, and either no handler type returns `T`, or more than one does. Asking for a response runs only the one chain whose handler returns it.
- **`HandlerGraph.ChainFor(messageType)`** or `ChainFor<T>()` was called for such a message type, usually from a test or a custom policy.

## What to do

For a request with a response:

- Return the response from exactly one handler type.
- Or ask for a response type that only one of them returns.
- Or, if you meant to run every handler, call `InvokeAsync(message)` without a response type.

For code that inspects the handler graph, ask for what you mean:

```cs
var handlers = host.GetRuntime().Handlers;

// Every chain of the message type
var chains = handlers.ChainsFor(typeof(OrderCreated));

// The chain of one handler type
var chain = handlers.ChainFor(typeof(OrderCreated), typeof(Module1.OrderCreatedHandler));

// Or generically
var same = handlers.ChainFor<OrderCreated, Module1.OrderCreatedHandler>();
```

## Related

- [Multiple handlers for the same message type](/guide/handlers/)
- [One handler chain per handler type](/guide/migration#one-handler-chain-per-handler-type-breaking)
- [HandlerInvocationException](./handler-invocation-exception)

<AiSkillCallout covers="Wolverine.Runtime.Handlers.AmbiguousHandlerChainException" />
