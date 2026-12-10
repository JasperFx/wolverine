# Polecat as Transactional Outbox

::: tip
Wolverine's outbox will help you order all outgoing messages until after the database transaction succeeds, but only messages being delivered
to endpoints explicitly configured to be persistent will be stored in the database.
:::

One of the most important features in all of Wolverine is the [persistent outbox](https://microservices.io/patterns/data/transactional-outbox.html) support and its easy integration into Polecat.

Here's a common problem when using any kind of messaging strategy. Inside the handling for a single web request, you need to make some immediate writes to
the backing database for the application, then send a corresponding message out through your asynchronous messaging infrastructure. Easy enough, but here's a few ways
that could go wrong:

* The message is received and processed before the initial database writes are committed
* The database transaction fails, but the message was still sent out
* The database transaction succeeds, but the message infrastructure fails

This is where the "outbox" pattern comes into play to guarantee
that the outgoing message and database transaction both succeed or fail, and that the message is only sent out after the database transaction has succeeded.

Imagine a simple example where a Wolverine handler is receiving a `CreateOrderLonghand` command that will create a new Polecat `Order` document and also publish
an `OrderCreated` event through Wolverine messaging. Using the outbox, that handler **in explicit, long hand form** is this:

<!-- snippet: sample_polecat_longhand_order_handler -->
<a id='snippet-sample_polecat_longhand_order_handler'></a>
```cs
public static async Task Handle(
    CreateOrderLonghand command,
    IDocumentSession session,
    IPolecatOutbox outbox,
    CancellationToken cancellation)
{
    var order = new Order
    {
        Id = Guid.CreateVersion7(),
        Description = command.Description
    };

    // Register the new document with Polecat
    session.Store(order);

    // Hold on though, this message isn't actually sent
    // until the Polecat session is committed
    await outbox.SendAsync(new OrderCreated(order.Id));

    // This commits the database transaction, *then* flushes the
    // previously registered messages to Wolverine's sending
    // agents
    await session.SaveChangesAsync(cancellation);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PolecatTests/Sample/OutboxSamples.cs#L24-L51' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_longhand_order_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- Jeremy to review -->

In the code above, the `OrderCreated` message is registered with `IPolecatOutbox`, but nothing more than that is actually happening at that point.
When `IDocumentSession.SaveChangesAsync()` is called, Polecat is persisting the new `Order` document **and** creating database records for the outgoing `OrderCreated` message
in the same transaction. After the database transaction succeeds, the pending messages are automatically sent to Wolverine's sending agents.

Now, let's play "what if:"

* What if the messaging broker is down? As long as the messages are persisted, Wolverine will continue trying to send the persisted outgoing messages until the messaging broker is back up.
* What if the application dies after the database transaction but before the messages are sent? Wolverine will still be able to send these persisted messages from either another running application node or after the application is restarted.

The [transactional middleware](/guide/durability/polecat/transactional-middleware) page shows a shorthand way to simplify the code sample above.

## Outbox with ASP.Net Core

The Wolverine outbox is also usable from within ASP.Net Core controller or Minimal API handler code. Within an MVC controller, the `CreateOrder` handling code would be:

<!-- snippet: sample_polecat_outbox_in_mvc_controller -->
<a id='snippet-sample_polecat_outbox_in_mvc_controller'></a>
```cs
public class CreateOrderController : ControllerBase
{
    [HttpPost("/orders/controller")]
    public async Task Create(
        [FromBody] CreateOrder command,
        [FromServices] IDocumentSession session,
        [FromServices] IPolecatOutbox outbox)
    {
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            Description = command.Description
        };

        // Register the new document with Polecat
        session.Store(order);

        // Don't worry, this message doesn't go out until
        // after the Polecat transaction succeeds
        await outbox.PublishAsync(new OrderCreated(order.Id));

        // Commit the Polecat transaction
        await session.SaveChangesAsync();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PolecatTests/Sample/OutboxSamples.cs#L54-L82' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_outbox_in_mvc_controller' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

From a Minimal API, that could be this:

<!-- snippet: sample_polecat_outbox_in_minimal_api -->
<a id='snippet-sample_polecat_outbox_in_minimal_api'></a>
```cs
app.MapPost("/orders/minimal", async (CreateOrder command, IDocumentSession session, IPolecatOutbox outbox) =>
{
    var order = new Order
    {
        Id = Guid.CreateVersion7(),
        Description = command.Description
    };

    // Register the new document with Polecat
    session.Store(order);

    // Don't worry, this message doesn't go out until
    // after the Polecat transaction succeeds
    await outbox.PublishAsync(new OrderCreated(order.Id));

    // Commit the Polecat transaction
    await session.SaveChangesAsync();
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PolecatTests/Sample/OutboxSamples.cs#L88-L109' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_outbox_in_minimal_api' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- Jeremy to review -->

`IPolecatOutbox` is registered as a scoped service, and the one you get from the container is already enrolled with the scoped
`IDocumentSession` from that same container scope.

## Enrolling a session you opened yourself <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->

If your code opens its own session from `IDocumentStore` rather than taking the scoped `IDocumentSession`, call `Enroll()` to bring that
session into the outbox before you publish anything:

<!-- snippet: sample_polecat_outbox_enroll -->
<a id='snippet-sample_polecat_outbox_enroll'></a>
```cs
public async Task CreateOrderAsync(string description, CancellationToken cancellation)
{
    // A session your own code opens, rather than the one
    // Wolverine or the container hands you
    await using var session = _store.LightweightSession();

    // Enroll it in the outbox, so the messages published below
    // are persisted with this session's transaction and only
    // go out once it commits
    _outbox.Enroll(session);

    var order = new Order
    {
        Id = Guid.CreateVersion7(),
        Description = description
    };

    session.Store(order);

    await _outbox.PublishAsync(new OrderCreated(order.Id));

    await session.SaveChangesAsync(cancellation);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PolecatTests/Sample/OutboxSamples.cs#L124-L150' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_outbox_enroll' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Polecat only takes session listeners when a session is opened, so Wolverine can't hang the outbox flush on a listener of an
already open session the way it does with Marten. You don't have to care: the Polecat integration flushes an enrolled session after
it commits all the same, and nothing is sent if the commit fails.
