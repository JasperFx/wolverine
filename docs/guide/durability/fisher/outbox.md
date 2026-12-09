# Fisher as Transactional Outbox <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->

::: tip
Wolverine's outbox will help you order all outgoing messages until after the database transaction succeeds, but only messages being delivered
to endpoints explicitly configured to be persistent will be stored in the database. While this may add complexity, it does give you fine grained
support to mix and match fire and forget messaging with messages that require durable persistence.
:::

Wolverine's [persistent outbox](https://microservices.io/patterns/data/transactional-outbox.html) works with Fisher the same way it works
with [Marten](/guide/durability/marten/outbox) and [Polecat](/guide/durability/polecat/outbox). If you're new to the outbox idea, the
[Marten outbox page](/guide/durability/marten/outbox) walks through the problem it solves in more detail.

The short version: inside the handling of a single command or web request, you need to write to your database *and* send a message out
through Wolverine. Without an outbox, any of these can happen to you:

* The message is received and processed before your database writes are committed
* The database transaction fails, but the message was still sent out
* The database transaction succeeds, but the message never goes out

With the outbox, the outgoing messages are persisted in the same SQLite transaction as your documents, and are only handed to Wolverine's
sending agents after that transaction commits.

Let's say a Wolverine handler receives a `CreateOrderLonghand` command that creates a new Fisher `Order` document and also publishes an
`OrderCreated` message. Using `IFisherOutbox`, that handler **in explicit, long hand form** is this:

<!-- snippet: sample_fisher_longhand_order_handler -->
<a id='snippet-sample_fisher_longhand_order_handler'></a>
```cs
public static async Task Handle(
    CreateOrderLonghand command,
    IDocumentSession session,
    IFisherOutbox outbox,
    CancellationToken cancellation)
{
    var order = new Order
    {
        Id = Guid.CreateVersion7(),
        Description = command.Description
    };

    // Register the new document with Fisher
    session.Store(order);

    // Hold on though, this message isn't actually sent
    // until the Fisher session is committed
    await outbox.SendAsync(new OrderCreated(order.Id));

    // This commits the database transaction, *then* flushes the
    // previously registered messages to Wolverine's sending
    // agents
    await session.SaveChangesAsync(cancellation);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/FisherTests/Sample/OutboxSamples.cs#L24-L51' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_longhand_order_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `OrderCreated` message is registered with the outbox, but nothing more than that happens at that point. When
`IDocumentSession.SaveChangesAsync()` is called, Fisher persists the new `Order` document **and** writes the outgoing `OrderCreated` message
to Wolverine's outbox table in the same transaction. After that transaction commits, the message goes to Wolverine's sending agents.

Now, let's play "what if:"

* What if the messaging broker is down? As long as the message is persisted, Wolverine keeps trying to send it until the broker is back up.
* What if the application dies after the transaction commits but before the message is sent? A Fisher application runs as a single node,
  so Wolverine picks the persisted message back up and sends it when the application restarts.

Most of the time you won't write this by hand. With `opts.Policies.AutoApplyTransactions()` (see [Getting Started](/guide/durability/fisher/#getting-started)),
Wolverine opens the session, enrolls it in the outbox, and commits it for you, so your handler only has to call `session.Store()` and
return or publish the message.

## How Fisher is different

Marten hangs the outbox flush on a session listener. Fisher only takes listeners when a session is opened, and the session `IFisherOutbox`
works with is usually already open by the time it gets enrolled. So `IFisherOutbox` uses one of Fisher's
[transaction participants](https://fisher.jasperfx.net/documents/transaction-participants) instead:

1. Just before Fisher commits, the participant writes the outgoing envelopes into Wolverine's tables, on **Fisher's own connection** and inside
   Fisher's transaction. That matters for SQLite: a second connection to the same file would be a second writer, and that shows up as a hang.
2. After the commit succeeds, the same participant hands the messages to Wolverine's sending agents.
3. If the commit fails, nothing is sent.

You don't have to do anything about this. It's the reason the outbox works for a session you opened yourself, and it's worth knowing
if you add your own transaction participants to a Fisher session.

::: warning
A Fisher store is one SQLite file, so a Fisher application runs in `DurabilityMode.Solo`. There is no other node to recover
persisted outgoing messages if this one goes down. They go out when the application comes back.
:::

## Outbox with ASP.Net Core

The outbox is usable from an ASP.Net Core MVC controller or a Minimal API endpoint too, or really any code that can get at the container.
Within an MVC controller, the `CreateOrder` handling code would be:

<!-- snippet: sample_fisher_outbox_in_mvc_controller -->
<a id='snippet-sample_fisher_outbox_in_mvc_controller'></a>
```cs
public class CreateOrderController : ControllerBase
{
    [HttpPost("/orders/controller")]
    public async Task Create(
        [FromBody] CreateOrder command,
        [FromServices] IDocumentSession session,
        [FromServices] IFisherOutbox outbox)
    {
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            Description = command.Description
        };

        // Register the new document with Fisher
        session.Store(order);

        // Don't worry, this message doesn't go out until
        // after the Fisher transaction succeeds
        await outbox.PublishAsync(new OrderCreated(order.Id));

        // Commit the Fisher transaction
        await session.SaveChangesAsync();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/FisherTests/Sample/OutboxSamples.cs#L54-L82' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_outbox_in_mvc_controller' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

From a Minimal API, that could be this:

<!-- snippet: sample_fisher_outbox_in_minimal_api -->
<a id='snippet-sample_fisher_outbox_in_minimal_api'></a>
```cs
app.MapPost("/orders/minimal", async (CreateOrder command, IDocumentSession session, IFisherOutbox outbox) =>
{
    var order = new Order
    {
        Id = Guid.CreateVersion7(),
        Description = command.Description
    };

    // Register the new document with Fisher
    session.Store(order);

    // Don't worry, this message doesn't go out until
    // after the Fisher transaction succeeds
    await outbox.PublishAsync(new OrderCreated(order.Id));

    // Commit the Fisher transaction
    await session.SaveChangesAsync();
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/FisherTests/Sample/OutboxSamples.cs#L88-L109' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_outbox_in_minimal_api' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`IFisherOutbox` is registered as a scoped service, and the one you get from the container is already enrolled with the scoped
`IDocumentSession` from that same container scope.

## Enrolling a session you opened yourself

If your code opens its own session from `IDocumentStore` rather than taking the scoped `IDocumentSession`, call `Enroll()` to bring that
session into the outbox before you publish anything:

<!-- snippet: sample_fisher_outbox_enroll -->
<a id='snippet-sample_fisher_outbox_enroll'></a>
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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/FisherTests/Sample/OutboxSamples.cs#L124-L150' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_outbox_enroll' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->
