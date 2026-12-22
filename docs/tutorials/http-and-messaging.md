# One Handler for HTTP and Messaging

Let's say that customers can cancel an order from your website, and that the warehouse can cancel one too by sending your system
a message through Rabbit MQ. It's the same command with the same business rules, so you'd like to write it once.

You have a couple of options with Wolverine:

1. Write a message handler, and have the HTTP endpoint delegate to it with `IMessageBus.InvokeAsync()`. That's
   [Wolverine as Mediator](/tutorials/mediator).
2. Use **one method as both the HTTP endpoint and the message handler**. That's a "hybrid handler", and it's what this tutorial is about.

## The First Version

Here are the order, the command and the event:

<!-- snippet: sample_hybrid_order_types -->
<a id='snippet-sample_hybrid_order_types'></a>
```cs
public enum OrderStatus { Placed, Shipped, Cancelled }

public class Order
{
    public Guid Id { get; set; }
    public OrderStatus Status { get; set; }
    public string? CancelledBy { get; set; }
}

// The command, from a customer's browser or from the warehouse
public record CancelOrder(Guid OrderId, string Reason);

// Published when an order is cancelled
public record OrderCancelled(Guid OrderId, string Reason);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/HybridHandlers/Orders.cs#L3-L18' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_order_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And here's a hybrid handler for the command:

<!-- snippet: sample_hybrid_first_version -->
<a id='snippet-sample_hybrid_first_version'></a>
```cs
public static class CancelOrderHandler
{
    public static IEnumerable<string> Validate(Order order)
    {
        if (order.Status == OrderStatus.Shipped)
        {
            yield return "This order has already shipped";
        }
    }

    // Both an HTTP endpoint and a message handler
    [WolverinePost("/orders/cancel"), EmptyResponse]
    public static (OrderCancelled, Update<Order>) Handle(CancelOrder command, [Entity] Order order)
    {
        order.Status = OrderStatus.Cancelled;

        return (new OrderCancelled(order.Id, command.Reason), Storage.Update(order));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/HybridHandlers/FirstVersion/CancelOrderHandler.cs#L6-L26' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_first_version' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Two things make it a hybrid:

* The class name ends in `Handler` and the method is named `Handle`, so Wolverine's
  [normal discovery rules](/guide/handlers/discovery) find it as a message handler
* The `[WolverinePost]` attribute makes the same method an HTTP endpoint

::: tip
A class with the `Endpoint` suffix isn't discovered as a message handler. That's useful the other way around: use
that suffix for anything that should *only* be an HTTP endpoint.
:::

The application needs both [Wolverine.HTTP](/guide/http/) and a message listener. This one uses Marten to store the orders.
`UseRabbitMqUsingNamedConnection("rabbitmq")` reads the broker's address from the connection string named `rabbitmq`, which is
also how a service finds its broker under [.NET Aspire](https://jasperfx.net/tutorials/aspire/):

<!-- snippet: sample_hybrid_program -->
<a id='snippet-sample_hybrid_program'></a>
```cs
var builder = WebApplication.CreateBuilder(args);

builder.Host.UseWolverine(opts =>
{
    opts.UseRabbitMqUsingNamedConnection("rabbitmq").AutoProvision();

    // The warehouse system sends its commands to this queue
    opts.ListenToRabbitQueue("order-commands");

    // And this application tells the warehouse about a refused cancellation on this one
    opts.PublishMessage<CancellationRejected>().ToRabbitQueue("order-rejections");

    opts.Policies.AutoApplyTransactions();
});

builder.Services.AddMarten(opts =>
{
    opts.Connection(builder.Configuration.GetConnectionString("postgres")!);
}).IntegrateWithWolverine();

builder.Services.AddResourceSetupOnStartup();
builder.Services.AddWolverineHttp();

var app = builder.Build();

app.MapWolverineEndpoints();

return await app.RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/HybridHandlers/Program.cs#L22-L51' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_program' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Same Method, Different Outcomes

Wolverine generates separate code for the HTTP endpoint and the message handler. Both load the `Order`, call your methods and save the
changes in a transaction, but they respond differently:

| | HTTP endpoint | Message handler |
|---|---|---|
| `CancelOrder` comes from | The JSON request body | The message |
| `[Entity]` finds no order | `404` | Logged, and the message is finished |
| `Validate()` returns errors | `400` with a `ProblemDetails` body | Logged as a warning, and the message is finished |
| `OrderCancelled` is returned | Published, because of `[EmptyResponse]` | Published |
| Success | `204` | The message is finished |

Look closely at the message handler's column. A message that fails validation is **not** retried and does **not** go to the error queue,
and the sender never hears about it. We'll fix that for this example [below](#different-failure-handling).

### Watch the Return Value

In an HTTP endpoint, the first return value is normally the response body. In a message handler, every return value is a
[cascading message](/guide/handlers/cascading). In a hybrid handler, that means:

| Return value | HTTP endpoint | Message handler |
|---|---|---|
| `OrderCancelled` | Response body, **not published** | Published |
| `OrderCancelled` with `[EmptyResponse]` | `204`, and published | Published |
| `(CancelResponse, OrderCancelled)` | `CancelResponse` is the body, `OrderCancelled` is published | Both are published |

It's easy to miss that first row, because everything looks right until somebody notices that the event never goes out for orders cancelled on the
website. If the method returns an event, either use `[EmptyResponse]` or put a separate response type in front of it.

## Applying Middleware Selectively

The shared method should only know about the business problem. Anything specific to HTTP or messaging belongs in the methods around it,
and you can tell Wolverine where each one applies:

<!-- snippet: sample_hybrid_supporting_records -->
<a id='snippet-sample_hybrid_supporting_records'></a>
```cs
// Who asked for the cancellation
public record CancelledBy(string Name);

// Tells the sender of a message that we couldn't cancel the order
public record CancellationRejected(Guid OrderId, string Explanation);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/HybridHandlers/CancelOrderHandler.cs#L10-L16' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_supporting_records' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_hybrid_cancel_order_handler -->
<a id='snippet-sample_hybrid_cancel_order_handler'></a>
```cs
public static class CancelOrderHandler
{
    // HTTP only: the signed in user
    [WolverineBefore(MiddlewareScoping.HttpEndpoints)]
    public static CancelledBy FindUser(ClaimsPrincipal user)
        => new(user.Identity?.Name ?? "anonymous");

    // Messages only: the application that sent the message
    [WolverineBefore(MiddlewareScoping.MessageHandlers)]
    public static CancelledBy FindSender(Envelope envelope)
        => new(envelope.Source ?? "unknown");

    // HTTP only: the client is waiting, so answer with a 409
    [WolverineBefore(MiddlewareScoping.HttpEndpoints)]
    public static ProblemDetails CheckForHttp(Order order)
    {
        return order.Status == OrderStatus.Shipped
            ? new ProblemDetails { Status = 409, Detail = "This order has already shipped" }
            : WolverineContinue.NoProblems;
    }

    // Messages only: nobody is waiting, so publish the bad news instead
    [WolverineBefore(MiddlewareScoping.MessageHandlers)]
    public static (HandlerContinuation, OutgoingMessages) CheckForMessages(Order order)
    {
        return order.Status == OrderStatus.Shipped
            ? (HandlerContinuation.Stop, [new CancellationRejected(order.Id, "This order has already shipped")])
            : (HandlerContinuation.Continue, []);
    }

    // The one implementation, with no idea how the command got here
    [WolverinePost("/orders/cancel"), EmptyResponse]
    public static (OrderCancelled, Update<Order>) Handle(
        CancelOrder command,
        [Entity] Order order,
        CancelledBy cancelledBy)
    {
        order.Status = OrderStatus.Cancelled;
        order.CancelledBy = cancelledBy.Name;

        return (new OrderCancelled(order.Id, command.Reason), Storage.Update(order));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/HybridHandlers/CancelOrderHandler.cs#L18-L62' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_cancel_order_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`MiddlewareScoping` has these values:

| Value | Applies to |
|---|---|
| `MiddlewareScoping.Anywhere` | Everything. This is the default |
| `MiddlewareScoping.HttpEndpoints` | Only HTTP endpoints |
| `MiddlewareScoping.MessageHandlers` | Only message handlers |
| `MiddlewareScoping.Grpc` | Only [gRPC services](/guide/grpc/) |

There's no check at runtime. A method that doesn't apply is left out of the generated code altogether, which is why `FindUser()` can
safely ask for a `ClaimsPrincipal` and `FindSender()` can ask for an `Envelope`.

You can use the same scoping with any of these attributes:

| Attribute | Runs |
|---|---|
| `[WolverineBefore]` | Before the main method |
| `[WolverineAfter]` | After the main method, but [before the transaction commits](/guide/handlers/middleware#after-vs-after-commit) |
| `[WolverineAfterCommit]` | After the transaction commits |
| `[WolverineFinally]` | At the end, even after an exception |
| `[WolverineOnException]` | When an exception is thrown |
| `[WolverineOnCommitFailed]` | When the transaction fails to commit |

With an attribute, you can name the method whatever you like. Methods that use the conventional names such as `Validate()`, `Load()` or
`After()` with no attribute apply to both.

### Different Inputs

`FindUser()` and `FindSender()` both return a `CancelledBy`, and only one of them is in each version of the generated code. `Handle()` just takes
a `CancelledBy` argument and doesn't care which one made it.

Use this whenever the same fact comes from a different place, like a user name, a tenant or an idempotency key.

### Different Failure Handling

`CheckForHttp()` and `CheckForMessages()` apply the same rule, but tell the caller about it in different ways:

* The HTTP client gets a `409` with an explanation in its `ProblemDetails`
* The warehouse gets a `CancellationRejected` message, because nobody is waiting for a response

When a 400 for HTTP and a log message for messaging are good enough, keep the single `Validate()` method from the first version.

### Reusable Middleware

You can scope the methods on a separate middleware class in the same way:

<!-- snippet: sample_hybrid_middleware_class -->
<a id='snippet-sample_hybrid_middleware_class'></a>
```cs
public static class OriginLoggingMiddleware
{
    [WolverineBefore(MiddlewareScoping.HttpEndpoints)]
    public static void LogRequest(HttpContext context, ILogger logger)
        => logger.LogInformation("HTTP request from {Address}", context.Connection.RemoteIpAddress);

    [WolverineBefore(MiddlewareScoping.MessageHandlers)]
    public static void LogMessage(Envelope envelope, ILogger logger)
        => logger.LogInformation("Message from {Source} at {Uri}", envelope.Source, envelope.Destination);

    // No scoping, so this applies to both
    public static void Finally(ILogger logger)
        => logger.LogInformation("Finished");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/HybridHandlers/Middleware.cs#L9-L24' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_middleware_class' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Apply it to a handler with the `[Middleware]` attribute, and each side only gets the methods meant for it:

<!-- snippet: sample_hybrid_middleware_attribute -->
<a id='snippet-sample_hybrid_middleware_attribute'></a>
```cs
public static class ArchiveOrderHandler
{
    [Middleware(typeof(OriginLoggingMiddleware))]
    [WolverinePost("/orders/archive")]
    public static void Handle(ArchiveOrder command)
    {
        // archive the order
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/HybridHandlers/Program.cs#L84-L94' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_middleware_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To apply middleware to many handlers at once, register it for the side where you want it:

<!-- snippet: sample_hybrid_middleware_policies -->
<a id='snippet-sample_hybrid_middleware_policies'></a>
```cs
// Message handlers only
builder.Host.UseWolverine(opts =>
{
    opts.Policies.AddMiddleware<MessageAuditMiddleware>();
});

// HTTP endpoints only
app.MapWolverineEndpoints(opts =>
{
    opts.AddMiddleware<RequestAuditMiddleware>();
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/HybridHandlers/Program.cs#L68-L80' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_middleware_policies' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To use it in both places, register it in both. <Badge type="tip" text="7.3" /> Since Wolverine 7.3, a class registered this way
gets the same treatment as one applied with `[Middleware]`: each side only gets the methods scoped to it, so one class like
`OriginLoggingMiddleware` above can be registered on both sides. Before 7.3, every method of a class registered through a policy was
applied to both sides, whatever its `MiddlewareScoping`.

`[Middleware]` also has a `Scoping` property of its own, which restricts the whole middleware class to one side. It had no effect
before 7.3:

<!-- snippet: sample_hybrid_middleware_attribute_scoping -->
<a id='snippet-sample_hybrid_middleware_attribute_scoping'></a>
```cs
public static class RefundOrderHandler
{
    // RemoteAddressMiddleware needs an HttpContext, so it's only
    // applied to the HTTP endpoint and left out of the message handler
    [Middleware(typeof(RemoteAddressMiddleware), Scoping = MiddlewareScoping.HttpEndpoints)]
    [WolverinePost("/orders/refund")]
    public static void Handle(RefundOrder command)
    {
        // refund the order
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/HybridHandlers/Program.cs#L98-L110' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_middleware_attribute_scoping' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Errors and Retries

Since Wolverine 7.2, the same [error handling policies](/guide/handlers/error-handling) apply to both sides:

<!-- snippet: sample_hybrid_error_handling -->
<a id='snippet-sample_hybrid_error_handling'></a>
```cs
opts.Policies.OnException<NpgsqlException>()
    // Both HTTP requests and messages are retried right away
    .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds())

    // Messages only. An HTTP client can't wait this long
    .Then.ScheduleRetry(1.Minutes(), 5.Minutes());
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/HybridHandlers/Program.cs#L56-L63' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_error_handling' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Both the HTTP request and the message get the three quick retries. After that, only the message is scheduled to try again later. The HTTP endpoint
skips that step and the client gets an error response.

If you'd rather not fail the HTTP request, it can hand itself over to the message handler and answer with `202 Accepted`. See
[Deferring a Request to a Message](/guide/http/exception-handling#deferring-a-request-to-a-message).

## Security

Attributes like `[Authorize]` only protect the HTTP endpoint. ASP.NET Core checks them before Wolverine is involved, and they mean nothing
to a message. Any application that can write to the `order-commands` queue can cancel an order, so control who has access to that queue
in your message broker.

## Reads and Route Arguments

A hybrid handler can take its input from the route too. Use `[AsParameters]` to build the message from the parts of the HTTP request:

<!-- snippet: sample_hybrid_get_order -->
<a id='snippet-sample_hybrid_get_order'></a>
```cs
public record GetOrder([FromRoute] Guid OrderId);

public static class GetOrderHandler
{
    [WolverineGet("/orders/{orderId}")]
    public static Order Handle([AsParameters] GetOrder query, [Entity] Order order) => order;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/HybridHandlers/GetOrderHandler.cs#L8-L16' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_get_order' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

That handles `GET /orders/{orderId}` and also `bus.InvokeAsync<Order>(new GetOrder(orderId))`.

Keep all of the input on the message type. If `Handle()` itself takes a route argument, a query string value or an `HttpContext`, there's nowhere for a
message handler to get it from.

## Testing Both Sides

The main method is still a pure function, so start with unit tests for the business rules:

<!-- snippet: sample_hybrid_unit_test -->
<a id='snippet-sample_hybrid_unit_test'></a>
```cs
[Fact]
public void cancelling_an_order()
{
    var order = new Order { Id = Guid.NewGuid() };

    var (cancelled, update) = CancelOrderHandler.Handle(
        new CancelOrder(order.Id, "Changed my mind"), order, new CancelledBy("jane"));

    cancelled.OrderId.ShouldBe(order.Id);
    update.Entity.Status.ShouldBe(OrderStatus.Cancelled);
    update.Entity.CancelledBy.ShouldBe("jane");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/HybridHandlers/CancelOrderTests.cs#L137-L150' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_unit_test' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Then use integration tests for the parts that differ. Here, [Alba](https://jasperfx.github.io/alba) sends the HTTP request, and Wolverine's
[test support](/guide/testing) runs the message handler. Both are covered in depth in the
[Testing a Critter Stack Application](https://jasperfx.net/tutorials/testing/) tutorial:

<!-- snippet: sample_hybrid_tests -->
<a id='snippet-sample_hybrid_tests'></a>
```cs
[Fact]
public async Task shipped_order_over_http()
{
    var order = await storeOrder(OrderStatus.Shipped);

    await host.Scenario(x =>
    {
        x.Post.Json(new CancelOrder(order.Id, "Changed my mind")).ToUrl("/orders/cancel");
        x.StatusCodeShouldBe(409);
    });
}

[Fact]
public async Task shipped_order_as_a_message()
{
    var order = await storeOrder(OrderStatus.Shipped);

    // Runs the message handler, with none of the HTTP pieces
    var session = await host.InvokeMessageAndWaitAsync(new CancelOrder(order.Id, "Out of stock"));

    session.Sent.SingleMessage<CancellationRejected>()
        .OrderId.ShouldBe(order.Id);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/HybridHandlers/CancelOrderTests.cs#L50-L74' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hybrid_tests' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## When Not to Use a Hybrid Handler

A hybrid handler is a convenience, not a goal. Write a separate endpoint and handler when:

* The HTTP response has a different shape than anything you'd want to publish as a message
* The HTTP contract and the message need to change at different times, for example because they're versioned for different clients
* There are more scoped methods than shared code
* Nobody is ever going to send the message. A plain [HTTP endpoint](/guide/http/endpoints) is simpler

When the client doesn't need to wait for the work at all, you don't need an endpoint method either. Wolverine can
[publish the request body as a message](/guide/http/messaging#sending-or-publishing-directly-from-url) and answer with a `202`.
