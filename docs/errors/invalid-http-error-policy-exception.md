# InvalidHttpErrorPolicyException <Badge type="tip" text="7.2" />

`Wolverine.Http.InvalidHttpErrorPolicyException` in the `WolverineFx.Http` package.

An error policy cannot work for an HTTP endpoint. Every case is a deferral: `DeferToMessage()` or `[DeferToMessageOn]` hands a request that failed to a message handler on a durable local queue, and the endpoint answers 202 Accepted. That only works for an endpoint whose request is a message. Wolverine.HTTP checks this at startup, once the endpoints and the message handlers are known, so the endpoint never serves a request. The message names the endpoint, or where the rule was declared, and what is missing.

Every other error policy action is safe for HTTP. An action that only applies to message handlers, such as `MoveToErrorQueue`, a scheduled retry or a requeue, is not refused: Wolverine.HTTP treats it the way `InvokeAsync()` does. See [What each action means for a request](/guide/http/exception-handling#what-each-action-means-for-a-request).

## Common causes

- **A deferral declared for every endpoint.** `DeferToMessage()` in `MapWolverineEndpoints()` or in the shared `opts.Policies` rules. Only some endpoints' requests are messages, so declare it on those endpoints: `[DeferToMessageOn]`, a `Configure(HttpChain)` method, or an `IHttpPolicy` that picks them.
- **No JSON request body to send on.** The endpoint has no request body, or reads it as a form or raw body. Defer from an endpoint whose request body is the message, or the input of the conversion to it.
- **A conversion that takes another type.** `DeferToMessage<TRequest, TMessage>(...)` takes a `TRequest` that is not the endpoint's request body type.
- **Nothing to handle the message durably:**
  - Wolverine runs in a `DurabilityMode` with no durable local queues, such as `MediatorOnly`.
  - No message handler exists for the message type.
  - The message type is not routed to a local queue.
  - Its local queue is not durable, so a deferred request could be lost. Make the queue durable with `opts.LocalQueueFor<T>().UseDurableInbox()` or `opts.Policies.UseDurableLocalQueues()`.

## Related

- [Error Policies on HTTP Endpoints](/guide/http/exception-handling#error-policies-on-http-endpoints)
- [Deferring a request to a message](/guide/http/exception-handling#deferring-a-request-to-a-message)
- [InvalidHttpEndpointException](./invalid-http-endpoint-exception)

<AiSkillCallout covers="Wolverine.Http.InvalidHttpErrorPolicyException" />
