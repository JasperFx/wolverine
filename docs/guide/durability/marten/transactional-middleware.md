# Transactional Middleware

::: warning
When using the transactional middleware with Marten, Wolverine is assuming that there will be a single,
atomic transaction for the entire message handler. Because of the integration with Wolverine's outbox and
the Marten `IDocumentSession`, it is **very strongly** recommended that you do not call `IDocumentSession.SaveChangesAsync()`
yourself as that may result in unexpected behavior in terms of outgoing messages.
:::

::: tip
You will need to make the `IServiceCollection.AddMarten(...).IntegrateWithWolverine()` call to add this middleware to a Wolverine application.
:::

It is no longer necessary to mark a handler method with `[Transactional]` if you choose to use the `AutoApplyTransactions()` option as shown below:

<!-- snippet: sample_using_auto_apply_transactions_with_marten -->
<a id='snippet-sample_using_auto_apply_transactions_with_marten'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Discovery.DisableConventionalDiscovery();
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Services.AddMarten("some connection string")
            .IntegrateWithWolverine();

        // Opt into using "auto" transaction middleware
        opts.Policies.AutoApplyTransactions();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Sample/BootstrapWithAutoTransactions.cs#L12-L25' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_auto_apply_transactions_with_marten' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With this enabled, Wolverine will automatically use the Marten
transactional middleware for handlers that have a dependency on `IDocumentSession` (meaning the method takes in `IDocumentSession` or has
some dependency that itself depends on `IDocumentSession`) as long as the `IntegrateWithWolverine()` call was used in application bootstrapping.

::: danger
If a handler takes in `IDocumentSession` and writes to it (appending events, `Store`, `Insert`, etc.) but the chain has **no** transactional middleware -- i.e. `AutoApplyTransactions()` is not enabled, the method has no `[Transactional]` attribute, it does not return an [`IMartenOp`](/guide/durability/marten/operations), and it is not a saga -- then Wolverine opens the managed `IDocumentSession` to satisfy the parameter but **never calls `SaveChangesAsync()`**. The session is disposed at the end of the handler and **all writes are silently discarded with no exception**.

This is the most common cause of "my event/document was not persisted and I got no error" reports. If you inject `IDocumentSession` and rely on Wolverine to commit, you **must** opt into the transactional middleware via `AutoApplyTransactions()` or `[Transactional]` (or return an `IMartenOp`). Alternatively, if you intend to own the lifecycle, call `IDocumentSession.SaveChangesAsync()` yourself -- but note the outbox caveat in the warning at the top of this page.
:::

### Read-only HTTP Endpoints <Badge type="tip" text="7.2" />

`AutoApplyTransactions()` leaves out a Wolverine.HTTP `GET` or `QUERY` endpoint that only reads, even when it takes an
`IDocumentSession` (or an EF Core `DbContext`). A read has nothing to commit, so it gets no `SaveChangesAsync()`, no
outbox flush, and no [409 conflict mapping](/guide/http/exception-handling#concurrency-conflicts-as-409) in either its
generated code or its OpenAPI description. A concurrency failure it raises anyway is still answered 409, as from
[any endpoint](/guide/http/exception-handling#a-409-from-any-endpoint). An endpoint counts as a read when it is a `GET`
or `QUERY` and:

* returns nothing but its response body -- no cascaded messages, no side effects such as `IMartenOp` or
  `MartenOps.Store()`, no storage actions -- from the endpoint method or from its middleware, and
* does not take `IMessageBus` or `IMessageContext`, since publishing needs the outbox the transaction provides.

Anything else keeps the transaction, so a `GET` that cascades a message or returns a side effect is unchanged.

::: warning
Before 7.2, a `GET` that took an `IDocumentSession` was transactional. One that writes through the session without
returning a side effect -- calling `session.Store()` to record an audit document, say -- now has its writes discarded
like any other non-transactional chain (see the danger box above). Return the write as a side effect, or mark the
endpoint `[Transactional]`, which still applies:

```cs
[WolverineGet("/orders/{id}")]
[Transactional]
public static async Task<Order?> Get(Guid id, IDocumentSession session)
{
    session.Store(new OrderViewed(id));
    return await session.LoadAsync<Order>(id);
}
```
:::

### Opting Out with [NonTransactional]

When using `AutoApplyTransactions()`, there may be specific handlers or HTTP endpoints where you want to explicitly opt out of
transactional middleware even though they use `IDocumentSession`. You can do this with the `[NonTransactional]` attribute:

```cs
using Wolverine.Attributes;

public static class MySpecialHandler
{
    // This handler will NOT have transactional middleware applied
    // even when AutoApplyTransactions() is enabled
    [NonTransactional]
    public static void Handle(MyCommand command, IDocumentSession session)
    {
        // You're managing the session yourself here
    }
}
```

The `[NonTransactional]` attribute can be placed on individual handler methods or on the handler class itself to opt out all methods:

```cs
using Wolverine.Attributes;

// No methods in this handler class will have
// transactional middleware applied
[NonTransactional]
public static class NonTransactionalHandlers
{
    public static void Handle(CommandA command, IDocumentSession session)
    {
        // ...
    }

    public static void Handle(CommandB command, IDocumentSession session)
    {
        // ...
    }
}
```

This also works for Wolverine HTTP endpoints:

```cs
using Wolverine.Attributes;
using Wolverine.Http;

public static class MyEndpoints
{
    // This endpoint will NOT use transactional middleware
    [NonTransactional]
    [WolverinePost("/my-non-transactional-endpoint")]
    public static string Post(IDocumentSession session)
    {
        return "not transactional";
    }
}
```

In the previous section we saw an example of incorporating Wolverine's outbox with Marten transactions. We also wrote a fair amount of code to do so that could easily feel
repetitive over time. Using Wolverine's transactional middleware support for Marten, the long hand handler above can become this equivalent:

<!-- snippet: sample_shorthand_order_handler -->
<a id='snippet-sample_shorthand_order_handler'></a>
```cs
// Note that we're able to avoid doing any kind of asynchronous
// code in this handler
[Transactional]
public static (OrderCreated, IStorageAction<Order>) Handle(CreateOrder command)
{
    var order = new Order
    {
        Id = Guid.CreateVersion7(),
        Description = command.Description
    };

    return (
        // Utilizing Wolverine's "cascading messages" functionality
        // to have this message sent through Wolverine
        new OrderCreated(order.Id),

        // Register the new document with Marten
        Storage.Insert(order));
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/WebApiWithMarten/OrderHandlers.cs#L19-L40' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_shorthand_order_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or if you need to take more control over how the outgoing `OrderCreated` message is sent, you can use this slightly different alternative:

<!-- snippet: sample_shorthand_order_handler_alternative -->
<a id='snippet-sample_shorthand_order_handler_alternative'></a>
```cs
[Transactional]
public static (DeliveryMessage<OrderCreated>, IStorageAction<Order>) Handle(CreateUrgentOrder command)
{
    var order = new Order
    {
        Id = Guid.CreateVersion7(),
        Description = command.Description
    };

    return (
        // Still a cascading message, but with some control over how
        // it's sent: this one is discarded if it isn't delivered
        // within 5 minutes
        new OrderCreated(order.Id)
            .WithDeliveryOptions(new DeliveryOptions { DeliverWithin = 5.Minutes() }),

        // Register the new document with Marten
        Storage.Insert(order));
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/WebApiWithMarten/OrderHandlers.cs#L45-L66' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_shorthand_order_handler_alternative' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The full sample is [WebApiWithMarten](https://github.com/JasperFx/CritterStackSamples/tree/main/WebApiWithMarten) in the CritterStackSamples repository.

In both cases Wolverine's transactional middleware for Marten is taking care of registering the Marten session with Wolverine's outbox before you call into the message handler, and
also calling Marten's `IDocumentSession.SaveChangesAsync()` afterward. Used judiciously, this might allow you to avoid more messy or noisy asynchronous code in your
application handler code.

::: tip
This [Transactional] attribute can appear on either the handler class that will apply to all the actions on that class, or on a specific action method.
:::

If so desired, you *can* also use a policy to apply the Marten transaction semantics with a policy. As an example, let's say that you want every message handler where the message type
name ends with "Command" to use the Marten transaction middleware. You could accomplish that
with a handler policy like this:

<!-- snippet: sample_commandsaretransactional -->
<a id='snippet-sample_commandsaretransactional'></a>
```cs
public class CommandsAreTransactional : IHandlerPolicy
{
    public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
    {
        // Important! Create a brand new TransactionalFrame
        // for each chain
        chains
            .Where(chain => chain.MessageType.Name.EndsWith("Command"))
            .Each(chain => chain.Middleware.Add(new CreateDocumentSessionFrame(chain)));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/transactional_frame_end_to_end.cs#L136-L149' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_commandsaretransactional' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Then add the policy to your application like this:

<!-- snippet: sample_using_commandsaretransactional -->
<a id='snippet-sample_using_commandsaretransactional'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(CreateDocCommand2Handler));
        opts.Durability.Mode = DurabilityMode.Solo;
        // And actually use the policy
        opts.Policies.Add<CommandsAreTransactional>();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/transactional_frame_end_to_end.cs#L66-L76' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_commandsaretransactional' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Committing the Session Yourself <Badge type="tip" text="7.0" />

A transactional handler can still call `IDocumentSession.SaveChangesAsync()` itself and publish more messages
afterward. That commit sends what was published before it, the transactional middleware's own commit stores
what was published after it, and Wolverine sends those messages once the handler is done:

<!-- snippet: sample_save_then_publish_in_a_transactional_handler -->
<a id='snippet-sample_save_then_publish_in_a_transactional_handler'></a>
```cs
[Transactional]
public static async Task Handle(SaveThenPublishToLocalQueue message, IDocumentSession session, IMessageBus bus)
{
    session.Store(new SaveThenPublishDoc { Id = message.Id });

    // The handler commits its own session...
    await session.SaveChangesAsync();

    // ...and then publishes. Wolverine still sends this message once the handler is done
    await bus.PublishAsync(new SaveThenPublishLocalTarget(message.Id));
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/save_then_publish_5886.cs#L150-L164' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_save_then_publish_in_a_transactional_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Before Wolverine 7.0, the default `MultiFlushMode.OnlyOnce` stopped Wolverine from sending the messages
published after the handler's own commit, so they were left in the outbox. `MultiFlushMode` now applies
only to the extra calls to `FlushOutgoingMessagesAsync()` your own code makes.

## Using IDocumentOperations <Badge type="tip" text="3.14" />

When using the transactional middleware with Marten, it's best to **not** directly call `IDocumentSession.SaveChangesAsync()`
yourself because that negates the transactional middleware's ability to mark the transaction boundary and can cause
unexpected problems with the outbox. As a way of preventing this problem, you can choose to directly use
Marten's `IDocumentOperations` as an argument to your handler or endpoint methods, which is effectively `IDocumentSession` minus 
the ability to commit the ongoing unit of work with a `SaveChangesAsync` API. 

Here's an example:

<!-- snippet: sample_using_idocumentoperations -->
<a id='snippet-sample_using_idocumentoperations'></a>
```cs
public class CreateDocCommand2Handler
{
    [Transactional]
    public void Handle(
        CreateDocCommand2 message, 
        
        // This is the IDocumentSession for the handler &
        // transactional middleware, it's just that you're
        // going to use the slimmer interface that won't let
        // you accidentally call SaveChangesAysnc
        IDocumentOperations operations)
    {
        operations.Store(new FakeDoc { Id = message.Id });
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/transactional_frame_end_to_end.cs#L92-L109' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_idocumentoperations' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

