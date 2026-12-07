# IndeterminateRoutesException

`Wolverine.Runtime.Routing.IndeterminateRoutesException` in the `WolverineFx` package.

Wolverine found nowhere to deliver a message: no local handler and no subscriber endpoint for its type. The message names the message type. It is thrown by the operations that must deliver somewhere:

- **`SendAsync()`** for a message type with no routes. `PublishAsync()` does not throw; publishing a message nobody subscribes to is allowed, and it goes nowhere.
- **`InvokeAsync()`, `InvokeAsync<T>()` or `StreamAsync<T>()`** for a message type with no local handler and no route to a remote one.

The usual causes:

- **The handler is not discovered.** It lives in an assembly Wolverine does not scan, or its class or method does not follow the handler conventions.
- **No routing rule covers the message type** for a message that should go to another service.
- **A typo or a different message type**, for example a command in another namespace with the same name.

## What to do

- Check what Wolverine knows about the message type, and why each route was or was not chosen:

```bash
dotnet run -- wolverine-diagnostics describe-routing CreateOrder --explain
```

- If the handler is in another assembly, include it in discovery:

```cs
opts.Discovery.IncludeAssembly(typeof(CreateOrderHandler).Assembly);
```

- If the message goes to another service, add a routing rule, for example `opts.PublishMessage<CreateOrder>().ToRabbitQueue("orders")`.
- If having no route is fine for this message, use `PublishAsync()` instead of `SendAsync()`.

## Related

- [Message routing](/guide/messaging/subscriptions)
- [Handler discovery](/guide/handlers/discovery)
- [Command line diagnostics](/guide/command-line)
- [WolverineRequestReplyException](./wolverine-request-reply-exception)

<AiSkillCallout covers="Wolverine.Runtime.Routing.IndeterminateRoutesException" />
