# Sagas

::: tip
For practical examples of building sagas with Wolverine, see the blog posts
[Low Ceremony Sagas with Wolverine](https://jeremydmiller.com/2024/08/20/low-ceremony-sagas-with-wolverine/) and
[Multi Step Workflows with the Critter Stack](https://jeremydmiller.com/2024/10/01/multi-step-workflows-with-the-critter-stack/).
:::

::: tip
To be honest, we're just not going to get hung up on "process manager" vs. "saga" here. The key point is that what
Wolverine is calling a "saga" really just means a long running, multi-step process where you need to track some state
between the steps. If that annoys Greg Young, then `¯\_(ツ)_/¯`.
:::

As is so common in these docs, I would direct you to this from the old "EIP" book: [Process Manager](http://www.enterpriseintegrationpatterns.com/patterns/messaging/ProcessManager.html). A stateful saga in Wolverine is used
to coordinate long running workflows or to break large, logical transactions into a series of smaller steps. A stateful saga
in Wolverine consists of a couple parts:

1. A saga state document type that is persisted between saga messages that must inherit from the `Wolverine.Saga` type. This will also be your handler type for all messages
   that directly impact the saga
2. Messages that would update the saga state when handled
3. A saga persistence strategy registered in Wolverine that knows how to load and persist the saga state documents
4. An identity for the saga state in order to save, load, or delete the current saga state

::: tip
To keep a saga's state as its own event stream in Marten, Polecat or Fisher, with its whole history and time travel,
see [Event-Sourced Sagas](/guide/durability/event-sourced-sagas).
:::

::: tip
<!-- Jeremy to review -->
New to sagas, or coming from Temporal, Restate, Dapr Workflow or Durable Functions? Start with
[Building Sagas: A Tutorial](/guide/durability/saga-tutorial) and
[Sagas for Temporal and Durable Functions Users](/guide/durability/sagas-for-workflow-users). The
[Saga Patterns](/guide/durability/saga-patterns) page covers undo stacks, loops, fan-in, polling and
agent loops.
:::

[Long Running Workflows with the Critter Stack](https://jasperfx.net/news/wolverine-for-long-running-workflows) puts sagas next to compensation, actors and scheduled messages, and [Drawing a Saga with saga-flow](https://jasperfx.net/news/drawing-a-saga-with-saga-flow) shows how to get a diagram of a saga from the command line.

A saga that waits for a message that never comes is stuck for good. This four minute video shows why every wait needs a timeout:

@[youtube](k0VkA6BO2IQ)

## Your First Saga

*See the [OrderSagaSample](https://github.com/JasperFx/CritterStackSamples/tree/main/OrderSagaSample) project in GitHub for all the
sample code in this section.*

Jumping right into an example, consider a very simple order management service that will have steps to:

* Create a new order
* Complete the order
* Or alternatively, delete new orders if they have not been completed within 1 minute

For the moment, I’m going to ignore the underlying persistence and just focus on the Wolverine message handlers to implement the order saga workflow with this simplistic saga code:

<!-- snippet: sample_order_saga -->
<a id='snippet-sample_order_saga'></a>
```cs
public record StartOrder(string OrderId);

public record CompleteOrder(string Id);

// This message will always be scheduled to be delivered after
// a one minute delay
public record OrderTimeout(string Id) : TimeoutMessage(1.Minutes());

public class Order : Saga
{
    public string? Id { get; set; }

    // This method would be called when a StartOrder message arrives
    // to start a new Order
    public static (Order, OrderTimeout) Start(StartOrder order, ILogger<Order> logger)
    {
        logger.LogInformation("Got a new order with id {Id}", order.OrderId);

        // creating a timeout message for the saga
        return (new Order{Id = order.OrderId}, new OrderTimeout(order.OrderId));
    }

    // Apply the CompleteOrder to the saga
    public void Handle(CompleteOrder complete, ILogger<Order> logger)
    {
        logger.LogInformation("Completing order {Id}", complete.Id);

        // That's it, we're done. Delete the saga state after the message is done.
        MarkCompleted();
    }

    // Delete this order if it has not already been deleted to enforce a "timeout"
    // condition
    public void Handle(OrderTimeout timeout, ILogger<Order> logger)
    {
        logger.LogInformation("Applying timeout to order {Id}", timeout.Id);

        // That's it, we're done. Delete the saga state after the message is done.
        MarkCompleted();
    }

    public static void NotFound(CompleteOrder complete, ILogger<Order> logger)
    {
        logger.LogInformation("Tried to complete order {Id}, but it cannot be found", complete.Id);
    }

}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/OrderSagaSample/OrderSaga.cs#L13-L76' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_order_saga' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A few explanatory notes on this code before we move on to detailed documentation:

* Wolverine leans a bit on type and naming conventions to discover message handlers and to “know” how to call these message handlers. Some folks will definitely not like the magic, but this approach leads to substantially less code and arguably complexity compared to existing .Net tools
* Wolverine supports the idea of [scheduled messages](/guide/messaging/message-bus.html#scheduling-message-delivery-or-execution), and the new `TimeoutMessage` base class we used up there is just a shorthand way to utilize that support for “saga timeout” conditions
* Wolverine generally tries to adapt to your application code rather that using mandatory adapter interfaces
* Subclassing `Saga` is meaningful first as this tells Wolverine "hey, this stateful type should be treated as a saga" for [handler discovery](/guide/handlers/discovery), but also for communicating
  to Wolverine that a logical saga is complete and should be deleted

Now, to add saga persistence, I'm going to lean on the [Marten integration](/guide/durability/marten/) with Wolverine and use this bootstrapping for our little order web service:

<!-- snippet: sample_bootstrapping_order_saga_sample -->
<a id='snippet-sample_bootstrapping_order_saga_sample'></a>
```cs
var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("postgres")
                       ?? throw new InvalidOperationException("No ConnectionStrings:postgres configured");

// Adding Marten
builder.Services.AddMarten(opts =>
    {
        opts.Connection(connectionString);
        opts.DatabaseSchemaName = "orders";

        // Create the order_saga_sample database itself if it isn't there yet
        opts.CreateDatabasesForTenants(c =>
            c.MaintenanceDatabase(new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString)
                .ForTenant()
                .CheckAgainstPgDatabase());
    })

    // Adding the Wolverine integration for Marten. This is all it takes
    // for Marten to store the Order saga, and to be Wolverine's inbox and outbox
    .IntegrateWithWolverine()

    // Build the schema (Marten's and Wolverine's tables) when the application starts
    .ApplyAllDatabaseChangesOnStartup();

// The defaults are good enough here
builder.Host.UseWolverine();

builder.Services.AddWolverineHttp();

var app = builder.Build();

// The HTTP endpoints are in Orders/OrderEndpoints.cs
app.MapWolverineEndpoints();

return await app.RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/OrderSagaSample/Program.cs#L22-L60' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_bootstrapping_order_saga_sample' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The call to `IServiceCollection.AddMarten().IntegrateWithWolverine()` adds the Marten backed saga persistence to your application. No other configuration
is necessary. See the [Marten integration](/guide/durability/marten/#saga-storage) for a little more information about using Marten backed sagas.

## How it works

::: warning
Do not call `IMessageBus.InvokeAsync()` within a `Saga` related handler to execute a command on that same `Saga`. You will be acting
on old or missing data. Utilize cascading messages for subsequent work. 
:::

Wolverine is wrapping some generated code around your `Saga.Start()` and `Saga.Handle()` methods for loading and persisting the state. Here's a (mildly cleaned up) version
of the generated code for starting the `Order` saga shown above:

```cs
public sealed class StartOrderHandler133227374 : MessageHandler
{
    private readonly ILogger<Order> _loggerOfOrder;
    private readonly OutboxedSessionFactory _outboxedSessionFactory;

    public StartOrderHandler133227374(ILogger<Order> loggerOfOrder, OutboxedSessionFactory outboxedSessionFactory)
    {
        _loggerOfOrder = loggerOfOrder;
        _outboxedSessionFactory = outboxedSessionFactory;
    }

    public override async Task HandleAsync(MessageContext context, CancellationToken cancellation)
    {
        // Building the Marten session
        await using var documentSession = _outboxedSessionFactory.OpenSession(context);
        var startOrder = (StartOrder)context.Envelope.Message;

        // (Open Telemetry tagging omitted)

        // The actual message execution
        (var outgoing1, var outgoing2) = Order.Start(startOrder, _loggerOfOrder);

        context.SetSagaId(startOrder.OrderId);

        // Outgoing, cascaded message
        await context.EnqueueCascadingAsync(outgoing2).ConfigureAwait(false);

        // A saga that completed in its own Start() is never stored
        if (!outgoing1.IsCompleted())
        {
            ((Saga)outgoing1).LastModified = DateTimeOffset.UtcNow;

            // Register the document operation with the current session
            documentSession.Insert(outgoing1);
        }

        // Save all pending changes to this Marten session
        await documentSession.SaveChangesAsync(cancellation).ConfigureAwait(false);
    }
}
```

And here's the code that's generated for the `CompleteOrder` command from the sample above:

```cs
public sealed class CompleteOrderHandler1228388417 : MessageHandler
{
    private readonly ILogger<Order> _loggerOfOrder;
    private readonly OutboxedSessionFactory _outboxedSessionFactory;

    public CompleteOrderHandler1228388417(ILogger<Order> loggerOfOrder, OutboxedSessionFactory outboxedSessionFactory)
    {
        _loggerOfOrder = loggerOfOrder;
        _outboxedSessionFactory = outboxedSessionFactory;
    }

    public override async Task HandleAsync(MessageContext context, CancellationToken cancellation)
    {
        // Building the Marten session
        await using var documentSession = _outboxedSessionFactory.OpenSession(context);
        var completeOrder = (CompleteOrder)context.Envelope.Message;

        // (Open Telemetry tagging omitted)

        string sagaId = completeOrder.Id ?? context.Envelope.SagaId;
        if (string.IsNullOrEmpty(sagaId)) throw new IndeterminateSagaStateIdException(context.Envelope, typeof(Order), "Id");

        // Try to load the existing saga document
        var order_sagaId = await documentSession.LoadAsync<Order>(sagaId, cancellation).ConfigureAwait(false);
        if (order_sagaId == null)
        {
            // The Order saga has a NotFound(CompleteOrder) method, so that's called
            // instead of throwing an UnknownSagaException
            Order.NotFound(completeOrder, _loggerOfOrder);
        }
        else
        {
            context.SetSagaId(sagaId);

            // The actual message execution
            order_sagaId.Handle(completeOrder, _loggerOfOrder);

            // Delete the saga if completed, otherwise update it
            if (order_sagaId.IsCompleted())
            {
                documentSession.Delete(order_sagaId);
            }
            else
            {
                ((Saga)order_sagaId).LastModified = DateTimeOffset.UtcNow;
                documentSession.Update(order_sagaId);
            }

            // Save all pending changes to this Marten session
            await documentSession.SaveChangesAsync(cancellation).ConfigureAwait(false);
        }
    }
}
```

::: tip
That's what Wolverine 7.0 generates for the `OrderSagaSample` project today, lightly trimmed. To see the real thing for your own
sagas, run `dotnet run -- codegen preview`.
:::

## Saga Message Identity

::: warning
The automatic saga id tracking on messaging **only** works when the saga already exists and you are handling
a message to an existing saga. In the case of creating a new `Saga` and needing to publish outgoing messages related
to that `Saga` in the same logical transaction, you will have to embed the new `Saga` identity into the outgoing message bodies.
:::

In the case of two Wolverine applications sending messages between themselves, or a single Wolverine
application messaging itself in regards to an existing ongoing saga, Wolverine will quietly track
the saga id through headers. In most other cases, you will need to expose the saga identity
directly on the incoming messages.

To do that, Wolverine determines what public member of the saga message refers to the saga
identity. In order of precedence, Wolverine first looks for a member decorated with the
`[SagaIdentity]` attribute like this:

<!-- snippet: sample_toyontray -->
<a id='snippet-sample_toyontray'></a>
```cs
public class ToyOnTray
{
    // There's always *some* reason to deviate,
    // so you can use this attribute to tell Wolverine
    // that this property refers to the Id of the
    // Saga state document
    [SagaIdentity] public int OrderId { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/HappyMealSaga.cs#L251-L261' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_toyontray' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

After that, you can also use a new `[SagaIdentityFrom]` (as of 5.9) attribute on a handler parameter:

<!-- snippet: sample_using_sagaidentityfrom -->
<a id='snippet-sample_using_sagaidentityfrom'></a>
```cs
public class SomeSaga
{
    public Guid Id { get; set; }

    public void Handle([SagaIdentityFrom(nameof(SomeSagaMessage5.Hello))] SomeSagaMessage5 message) { }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Persistence/Sagas/saga_id_member_determination.cs#L63-L71' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_sagaidentityfrom' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Next, Wolverine looks for a member named "{saga type name}Id." In the case of our `Order`
saga type, that would be a public member named `OrderId` as shown in this code:

```csharp
public record StartOrder(string OrderId);
```

After that, Wolverine looks for a public member named `SagaId`:

```csharp
public record UpdateOrder(string SagaId);
```

And lastly, Wolverine looks for a public member named `Id` like this one:

```csharp
public record CompleteOrder(string Id);
```

## Strong-Typed Identifiers <Badge type="tip" text="5.x" />

Wolverine supports strong-typed identifiers (record structs or classes wrapping a primitive) as the saga identity.
The type must expose a `TryParse(string?, out T)` static method so Wolverine can recover the identity from the
envelope header when a message does not carry the ID directly on its body.

```csharp
// Strong-typed ID wrapping Guid
public record struct OrderSagaId(Guid Value)
{
    public static OrderSagaId New() => new(Guid.NewGuid());

    public static bool TryParse(string? input, out OrderSagaId result)
    {
        if (Guid.TryParse(input, out var guid))
        {
            result = new OrderSagaId(guid);
            return true;
        }
        result = default;
        return false;
    }

    public override string ToString() => Value.ToString();
}

public class OrderSaga : Saga
{
    public OrderSagaId Id { get; set; }

    public static OrderSaga Start(StartOrder cmd)
        => new() { Id = cmd.OrderId };

    // Messages that carry the ID on the body work automatically
    public void Handle(ShipOrder cmd) { /* ... */ }

    // Messages without the ID field read it from the envelope header
    public void Handle(OrderTimeout timeout) { /* ... */ }
}

public record StartOrder(OrderSagaId OrderId);
public record ShipOrder(OrderSagaId OrderSagaId);
public record OrderTimeout; // no saga ID field — read from envelope
```

::: tip
When the message type does not expose the saga ID as a field, Wolverine propagates the identity automatically through
the `SagaId` envelope header. The cascaded messages emitted from within a saga handler will have this header set
for you. In your own integration tests you can supply it via `envelope.SagaId = id.ToString()`.
:::

::: warning
Strong-typed identifiers backed by a third-party source-generator (e.g. [StronglyTypedId](https://github.com/andrewlock/StronglyTypedId))
are supported. The generated `TryParse` method on those types satisfies the requirement above.
:::

## Starting a Saga

::: tip
In all the cases where you return a `Saga` object from a handler method to denote the start of a new `Saga`, your code should
set the identity for the new `Saga`.
:::

To start a new saga, you have a couple options. You can use a static `Start()` or `StartAsync()` handler method on the `Saga` type itself
like this one on an `OrderSaga`:

<!-- snippet: sample_starting_a_saga_inside_a_handler -->
<a id='snippet-sample_starting_a_saga_inside_a_handler'></a>
```cs
// This method would be called when a StartOrder message arrives
// to start a new Order
public static (Order, OrderTimeout) Start(StartOrder order, ILogger<Order> logger)
{
    logger.LogInformation("Got a new order with id {Id}", order.OrderId);

    // creating a timeout message for the saga
    return (new Order{Id = order.OrderId}, new OrderTimeout(order.OrderId));
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/OrderSagaSample/OrderSaga.cs#L29-L40' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_starting_a_saga_inside_a_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
The automatic saga id tracking on messaging **only** works when the saga already exists and you are handling
a message to an existing saga. In the case of creating a new `Saga` and needing to publish outgoing messages related
to that `Saga` in the same logical transaction, you will have to embed the new `Saga` identity into the outgoing message bodies.
:::

The `Start()` method can also be an instance method. Wolverine creates a new, empty saga and calls `Start()` on it, and
that saga is stored unless the method returns a new saga of its own type, in which case the returned saga replaces it
and is the one stored: <Badge type="tip" text="7.2" />

```cs
public record StartShipment(string ShipmentId, string Carrier);

public class Shipment : Saga
{
    public string? Id { get; set; }
    public string? Carrier { get; set; }

    // Called on a new, empty Shipment. The Shipment it returns is the one that is stored
    public Shipment Start(StartShipment command) => new() { Id = command.ShipmentId, Carrier = command.Carrier };
}
```

Before 7.2, an instance `Start()` returning its own saga type generated code that did not compile, and where the same
message also handled an existing saga, the returned saga was dropped and the empty one stored instead.

A saga type may also declare `required` members that its parameterless constructor does not set <Badge type="tip" text="7.2" />.
Wolverine creates such a saga with `Activator.CreateInstance<T>()` rather than `new T()`, which would not compile
(CS9035), so set those members in `Start()` before the saga is stored. Every other saga is still created with `new T()`.

You can also simply return one or more `Saga` type objects from a handler method as shown below where `Reservation` is a Wolverine saga:

<!-- snippet: sample_reservation_saga -->
<a id='snippet-sample_reservation_saga'></a>
```cs
public class Reservation : Saga
{
    public string? Id { get; set; }

    // Apply the CompleteReservation to the saga
    public void Handle(BookReservation book, ILogger<Reservation> logger)
    {
        logger.LogInformation("Completing Reservation {Id}", book.Id);

        // That's it, we're done. Delete the saga state after the message is done.
        MarkCompleted();
    }

    // Delete this Reservation if it has not already been deleted to enforce a "timeout"
    // condition
    public void Handle(ReservationTimeout timeout, ILogger<Reservation> logger)
    {
        logger.LogInformation("Applying timeout to Reservation {Id}", timeout.Id);

        // That's it, we're done. Delete the saga state after the message is done.
        MarkCompleted();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/SagaExample.cs#L91-L116' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_reservation_saga' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

and the handler that would start the new saga:

<!-- snippet: sample_return_saga_from_handler -->
<a id='snippet-sample_return_saga_from_handler'></a>
```cs
public class StartReservationHandler
{
    public static (
        // Outgoing message
        ReservationBooked,

        // Starts a new Saga
        Reservation,

        // Additional message cascading for the new saga
        ReservationTimeout) Handle(StartReservation start)
    {
        return (
            new ReservationBooked(start.ReservationId, DateTimeOffset.UtcNow),
            new Reservation { Id = start.ReservationId },
            new ReservationTimeout(start.ReservationId)
            );
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/SagaExample.cs#L69-L89' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_return_saga_from_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Starting a Saga over HTTP with a Status Endpoint <Badge type="tip" text="7.1" />

An HTTP endpoint that starts a long-running saga can answer `202 Accepted` with a `Location` at a status endpoint that
Wolverine generates. The endpoint returns `AcceptedOperation<TSaga>`, and the saga implements
`IOperationStatus<TResult>`, which reports whether it is running, completed with a result, or failed with a
`ProblemDetails`. See [Long-Running Operations and Status Endpoints](/guide/http/operation-status).

## Method Conventions

::: tip
Note that there are several different legal synonyms for "Handle" or "Consume." This is due
to early attempts to make Wolverine backward compatible with its ancestor tooling. Just pick one
name or style in your application and use that consistently throughout.
:::

The following method names are meaningful in `Saga` types. Every name is *also* accepted with an
`Async` suffix when the method returns a `Task` or `Task<T>`, and Wolverine treats the suffixed
name identically to the bare name:

| Name                                 | `Async` variants                                  | Description                                                                                                         |
|--------------------------------------|---------------------------------------------------|---------------------------------------------------------------------------------------------------------------------|
| `Start`, `Starts`                    | `StartAsync`, `StartsAsync`                        | Only called if the identified saga does not already exist *and* the incoming message contains the new saga identity |
| `StartOrHandle`, `StartsOrHandles`   | `StartOrHandleAsync`, `StartsOrHandlesAsync`      | Called if the identified saga regardless of whether the saga already exists or is new |
| `Handle`, `Handles`                  | `HandleAsync`, `HandlesAsync`                      | Called only when the identified saga already exists |
| `Consume`, `Consumes`                | `ConsumeAsync`, `ConsumesAsync`                    | Called only when the identified saga already exists |
| `Orchestrate`, `Orchestrates`        | `OrchestrateAsync`, `OrchestratesAsync`           | Called only when the identified saga already exists |
| `NotFound`                           | `NotFoundAsync`                                    | Only called if the identified saga does not already exist, and there is no matching `Start` handler for the incoming message |
| `IdNotProvided` <Badge type="tip" text="7.0" /> | `IdNotProvidedAsync`                     | Only called if the incoming message carries no saga id at all, on the message or in the saga-id header. See [When a Message Has No Saga Id](#when-a-message-has-no-saga-id) |

Pick whichever form reads better in your codebase. Mixing styles within a single saga is allowed
but generally discouraged for readability.

```csharp
public class OrderSaga : Saga
{
    public Guid Id { get; set; }

    public Task StartAsync(StartOrder command)
    {
        Id = command.Id;
        return Task.CompletedTask;
    }

    public Task HandleAsync(CompleteOrder command)
    {
        MarkCompleted();
        return Task.CompletedTask;
    }
}
```

Note that only `Start` / `Starts` / `StartAsync` / `StartsAsync`,
`NotFound` / `NotFoundAsync` and `IdNotProvided` / `IdNotProvidedAsync` methods can be static methods, because these
methods logically assume that the identified `Saga` does not yet exist. `IdNotProvided` has to be static.
Wolverine as of 4.6 will assert that other named `Saga` methods are instance
methods to try to head off confusion.

## When Sagas are Not Found

::: warning
By default, a message for a `Saga` that cannot be found fails with an `UnknownSagaException`. A `TimeoutMessage` for a
missing saga is the exception: Wolverine quietly drops it. For any other message, you either implement `NotFound(message)`
**even if it is an empty, do nothing method**, or tell Wolverine to drop it (see below).
:::

If you receive a command message against a `Saga` that no longer exists, Wolverine will throw an `Exception` unless
you explicitly handle the "not found" case. To do so for a particular command type -- and note that Wolverine does not
do any magic handling today based on abstractions -- you can implement a public static method called `NotFound` on your
`Saga` class for a particular message type that will take action against that incoming message as shown below:

<!-- snippet: sample_using_not_found -->
<a id='snippet-sample_using_not_found'></a>
```cs
public static void NotFound(CompleteOrder complete, ILogger<Order> logger)
{
    logger.LogInformation("Tried to complete order {Id}, but it cannot be found", complete.Id);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/OrderSagaSample/OrderSaga.cs#L67-L73' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_not_found' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Note that you will have to explicitly use `IMessageBus` as an argument to a `NotFound` method to send out any messages
to potentially take action on a missing saga if you so wish.

### Dropping Late Messages <Badge type="tip" text="7.0" />

A message for a saga that never existed is usually a real bug, and that's why Wolverine throws by default. But a lot of
the time, a missing saga just means the message showed up late. A customer cancels their subscription, and a minute
later a "change my plan" request for that subscription comes in. A reply from some other service arrives after the saga
has already finished. There's nothing to do with those messages, and writing an empty `NotFound` method for every one of
them gets old fast.

Instead, you can tell Wolverine to just drop a message for a missing saga, logged at `Information`. You have three
choices, in this order of precedence:

* `[DiscardIfSagaMissing]` on the message type, or on the saga's `Handle()` method for that message
* `[SagaMissing(SagaMissingBehavior.Discard)]` on the saga type, for every message it handles
* `opts.Policies.WhenSagaIsMissing(SagaMissingBehavior.Discard)` for the whole application

The `Subscription` saga in [Replacing Earlier Timeouts](#replacing-earlier-timeouts) below uses the saga-wide
attribute, so a `ChangePlan` or `CancelSubscription` that arrives after the subscription has ended is quietly dropped.

A few rules to know:

* A `NotFound` method for the message always wins
* A message that *starts* the saga is never affected
* A completed saga that's [kept around](#keeping-completed-sagas), or a completed event-sourced saga, counts as
  missing here
* A saga's [compensation](#compensating-failed-steps) chain isn't affected either

## When a Message Has No Saga Id <Badge type="tip" text="7.0" />

A message that reaches a saga with no saga id -- none on the message, and no saga-id header on the envelope -- fails
with an `IndeterminateSagaStateIdException`. That's usually right, but some messages legitimately show up without one.
A reply from a handler that is sometimes used by a saga and sometimes not is the common case, and the `Fault<T>` of a
message that wasn't sent by a saga is another.

For those, write a static `IdNotProvided` method on the saga for that message type. It works like `NotFound`: it's
matched by message type, it can take the usual handler arguments, and it can return cascading messages:

<!-- snippet: sample_saga_IdNotProvided -->
<a id='snippet-sample_saga_IdNotProvided'></a>
```cs
public class UnmatchedSaga : Saga
{
    public Guid Id { get; set; }
    public int Nudges { get; set; }
    public int Pokes { get; set; }

    public static UnmatchedSaga Start(StartUnmatchedSaga command) => new() { Id = command.Id };

    public void Handle(SagaNudge nudge) => Nudges++;

    public void Handle(SagaPoke poke) => Pokes++;

    // A SagaNudge that reached this saga with no saga id, instead of IndeterminateSagaStateIdException
    public static UnmatchedNudge IdNotProvided(SagaNudge nudge) => new(nudge.Note);

    public static UnmatchedPoke IdNotProvided(SagaPoke poke) => new();

    // Only NotFound for SagaCheck: an existing saga has nothing to do with it
    public static SagaWasGone NotFound(SagaCheck check) => new();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Persistence/Sagas/saga_faults_and_IdNotProvided_5553.cs#L324-L345' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_saga_IdNotProvided' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A message type without an `IdNotProvided` method behaves exactly as it did before.

## Hearing About Failed Steps <Badge type="tip" text="7.0" />

A saga usually sends messages to other handlers, often in other services, and needs to know when one of them fails
for good. Declare a handler for `Fault<T>` on the saga, and Wolverine asks for the fault of every `T` the saga sends:

<!-- snippet: sample_saga_that_hears_about_its_failed_steps -->
<a id='snippet-sample_saga_that_hears_about_its_failed_steps'></a>
```cs
public class Order : Saga
{
    public Guid Id { get; set; }
    public string Sku { get; set; } = "";
    public int Quantity { get; set; }
    public decimal Amount { get; set; }

    public bool InventoryReserved { get; set; }
    public bool Paid { get; set; }

    public string? FailedStep { get; set; }
    public string? FailureReason { get; set; }

    public static (Order, ReserveInventory, ChargeCard) Start(PlaceOrder command)
        => (new Order { Id = command.OrderId, Sku = command.Sku, Quantity = command.Quantity, Amount = command.Amount },
            new ReserveInventory(command.Sku, command.Quantity),
            new ChargeCard(command.Amount));

    public void Handle(InventoryReserved reserved) => InventoryReserved = true;

    public void Handle(CardCharged charged) => Paid = true;

    // Declaring this is what has Wolverine ask for the fault of every ReserveInventory this saga sends: the
    // wolverine.fault.reply-to header, worked out when the application starts. No routing rule for
    // Fault<ReserveInventory> anywhere, and fault events can stay off in the inventory service.
    public void Handle(Fault<ReserveInventory> fault)
    {
        FailedStep = nameof(ReserveInventory);
        FailureReason = fault.Exception.Message;
    }

    // The same for a step in this service
    public void Handle(Fault<ChargeCard> fault)
    {
        FailedStep = nameof(ChargeCard);
        FailureReason = fault.Exception.Message;
    }

    // A Fault<ReserveInventory> with no saga id -- the ReserveInventory was not sent by an Order -- comes here
    // instead of failing with IndeterminateSagaStateIdException
    public static UnmatchedInventoryFailure IdNotProvided(Fault<ReserveInventory> fault) => new(fault.Message.Sku);

    // IdNotProvided is not only for faults: any message that reaches the saga with no saga id comes to the one declared
    // for its type. A card payment confirmed outside any order
    public static UnmatchedPayment IdNotProvided(CardCharged charged) => new(charged.Amount);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaFaults/FaultHandlingOrder.cs#L15-L62' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_saga_that_hears_about_its_failed_steps' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The full sample is [SagaFaults](https://github.com/JasperFx/CritterStackSamples/tree/main/SagaFaults) in the CritterStackSamples repository.

Because the saga declares `Handle(Fault<ReserveInventory>)`, every `ReserveInventory` it sends carries a
`wolverine.fault.reply-to` header with the saga service's own reply address. When that `ReserveInventory` is dead
lettered, the receiving service sends the `Fault<ReserveInventory>` straight back, even though neither service turns on
`PublishFaultEvents()` or has a routing rule for the fault. See
[Sending a fault back to the sender](/guide/handlers/error-handling#sending-a-fault-back-to-the-sender) for the details.

`Fault<T>` has no saga id member, so the fault finds its saga through the saga-id header that Wolverine copies from
the failed message. A few more things to know:

- It works the same for a step in the saga's own service, like `ChargeCard` above.
- If the saga's service already routes `Fault<T>` to itself -- a routing rule for `Fault<T>` to anything other than a
  local queue, or a listener with `DefaultIncomingMessage<Fault<T>>()` -- the saga doesn't ask for that fault. Your
  routing already brings it, and asking as well would deliver it twice. Wolverine works this out when the application
  starts.
- The receiving service has to be on Wolverine 7.0 or later. An older receiver ignores the header, and only sends the
  fault if its own routing does.
- A `NotFound(Fault<T>)` method on its own also asks for the fault, and is called when the saga is gone by the time
  the fault arrives.
- An `IdNotProvided(Fault<T>)` method catches a fault of a `T` that some other handler sent with
  `ReturnFaultToSender()`, so it has no saga id.

## Compensating Failed Steps <Badge type="tip" text="7.0" />

A saga can say what to do when a step fails, by the failed message and the exception type, with `Compensate` methods.
They cover both kinds of failure: the saga's own handler failing, and a message the saga sent failing somewhere else.

<!-- snippet: sample_saga_that_compensates -->
<a id='snippet-sample_saga_that_compensates'></a>
```cs
public class Order : CompensatingSaga, IRevisioned
{
    public Guid Id { get; set; }
    public string Sku { get; set; } = "";
    public int Quantity { get; set; }
    public decimal Amount { get; set; }

    public bool InventoryReserved { get; set; }
    public bool Paid { get; set; }
    public bool Refunded { get; set; }

    public static (Order, ReserveInventory) Start(PlaceOrder command)
        => (new Order { Id = command.OrderId, Sku = command.Sku, Quantity = command.Quantity, Amount = command.Amount },
            new ReserveInventory(command.Sku, command.Quantity));

    public void Handle(InventoryReserved reserved) => InventoryReserved = true;

    // The saga's own handler. It fails when the ledger is down (retried, then compensated) or when the amount is wrong
    // (a terminal failure: compensated at once)
    public void Handle(PaymentReceived payment, Ledger ledger)
    {
        if (payment.Amount != Amount) throw new PaymentAmountMismatchException(Amount, payment.Amount);

        ledger.Record(Id, payment.Amount);
        Paid = true;
    }

    // ReserveInventory failed in the inventory service with OutOfStockException, or a subclass, after that service's
    // retries. Only an ExceptionInfo crosses the wire, so a failure in another service is a RemoteFailure<TException>,
    // matched through the exception's type hierarchy
    public object[] Compensate(ReserveInventory failed, RemoteFailure<OutOfStockException> failure)
        => [new CancelOrder(Id), new NotifyCustomer(Id, $"{failed.Sku} is out of stock")];

    // Any other failure of that step, local or remote
    public RefundPayment Compensate(ReserveInventory failed, ExceptionInfo ex) => new(Id, Amount);

    // The saga's own handler failed, in this service: the live exception
    public RefundPayment Compensate(PaymentReceived failed, PaymentAmountMismatchException ex)
        => Refunded ? throw new RefundAlreadyIssuedException(Id) : new RefundPayment(Id, failed.Amount);

    public RefundPayment Compensate(PaymentReceived failed, LedgerUnavailableException ex) => new(Id, failed.Amount);

    // The saga is gone (completed or deleted) when a fault of its ReserveInventory arrives
    public static OrderAlreadyClosed NotFound(Fault<ReserveInventory> fault) => new(fault.Message.Sku);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaFaults/CompensatingOrder.cs#L23-L69' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_saga_that_compensates' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A `Compensate` method takes the failed message first, then the exception, in one of three forms:

| Second parameter | Matches |
|---|---|
| an exception type, like `LedgerUnavailableException` | a failure of the saga's own handler, in this service, of that type or a subclass |
| `RemoteFailure<TException>` | a failure of that type or a subclass, here or in another service, matched by the exception's type hierarchy |
| `ExceptionInfo` | any failure of that message |

When more than one matches, the most specific exception type wins, then the most specific message type, then an
exception parameter over `RemoteFailure<T>` over `ExceptionInfo`. A method can also take `IMessageContext`, `Envelope`,
`CancellationToken` or a singleton service. What it returns is sent like any cascading message.

**The saga's own handler.** When `Handle(PaymentReceived)` fails, Wolverine first applies the usual error policies.
Once the retries are used up, it compensates: it loads the saga again in a new transaction, calls the matching
`Compensate`, saves the saga and sends what the method returned. Then the original message is dead lettered anyway,
tagged with how the compensation went:

| Tag | When |
|---|---|
| `compensated` | the compensation succeeded |
| `compensation-failed` | the compensation failed after its own retries |
| `compensation-saga-missing` | the saga was gone (completed or deleted) before it could be compensated, or a fault arrived for a saga that was gone |

The tag is in `DeadLetterEnvelope.Tag`, and `DeadLetterEnvelopeQuery.Tag` filters on it. A failure that no
`Compensate` method matches is retried and dead lettered as before, with no tag.

**A step that failed somewhere else.** Declaring a `Compensate` for `ReserveInventory` asks for the fault of every
`ReserveInventory` the saga sends, as a `Handle(Fault<ReserveInventory>)` would (see
[Hearing About Failed Steps](#hearing-about-failed-steps)). When the fault arrives, the saga is loaded, the matching
`Compensate` runs, and the saga is saved. A saga can't have both `Handle(Fault<T>)` and `Compensate(T, ...)` for the same
`T`.

A fault can arrive after the saga is gone, for example when the message that failed was sent by the method that
completed the saga. Nothing is compensated then. If the saga has a `NotFound(Fault<T>)` method, that handles the fault.
Otherwise the fault is dead lettered, tagged `compensation-saga-missing`, on its first attempt: the retry policies are
skipped, because retrying can't bring the saga back. The dead letter keeps the record that a step failed after the saga
finished. If you'd rather drop those faults, put `[SagaMissing(SagaMissingBehavior.Discard)]` on the saga. That
attribute covers the saga's faults as well as its other messages, and each discarded fault is logged at Information.

**Retries.** A compensation is a handler chain of its own, the saga's chain for `Fault<T>`, so the global error policies,
and error handling attributes like `[RetryNow]` on the `Compensate` methods, apply to it. A concurrency conflict when the compensated saga is saved is retried the same
way. When the compensation gives up, Wolverine loads the saga again and saves only its status and a failed log entry,
once, without retrying. If that fails too, the dead letter is the only record. A compensation is never compensated.

**Terminal failures.** An exception type marked with `[TerminalFailure]` or `ITerminalFailure` skips the retries, so
the saga compensates right away. This works for any handler, not only sagas: see
[Terminal failures](/guide/handlers/error-handling#terminal-failures).

### Compensation status and log

Any `Saga` can declare `Compensate` methods. Derive from `CompensatingSaga` instead of `Saga` to also keep the saga's
compensation state:

- `Status`: `Active`, `Compensating` (during a sequential unwind), `Compensated` or `CompensationFailed`
- `CompensationLog`: one entry per compensation, with the failed message type, the type of the exception that was
  actually thrown, the outcome and the time

Both are saved with the saga, so document stores and the lightweight saga tables need no schema change. A concurrency
conflict when the compensated saga is saved needs the storage to check the saga's version: the lightweight saga tables
always do, and on Marten the saga implements `IRevisioned`, as the `Order` above does.

With EF Core, map the two members with `MapCompensatingSaga()`. The log is stored as JSON in one text column:

<!-- snippet: sample_mapping_a_compensating_saga_with_ef_core -->
<a id='snippet-sample_mapping_a_compensating_saga_with_ef_core'></a>
```cs
public class CompensatedSagaDbContext : DbContext
{
    public CompensatedSagaDbContext(DbContextOptions<CompensatedSagaDbContext> options) : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CompensatedSaga>(map =>
        {
            map.ToTable("CompensatedSaga", "saga_compensation");
            map.HasKey(x => x.Id);

            // The saga's compensation status and log
            map.MapCompensatingSaga();
        });
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests/Sagas/saga_compensation_5556.cs#L12-L31' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mapping_a_compensating_saga_with_ef_core' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Compensation runs when a message is processed from a queue. A failure of `InvokeAsync()` is thrown to the caller and is
not compensated.

### The undo stack <Badge type="tip" text="7.0" />

A `CompensatingSaga` also keeps an undo stack, so a saga doesn't have to track what it has done in flags of its own.
`PushUndo()` records the message that undoes a step, tagged with an optional step name, and a `Compensate` method
decides how much of the stack a failure unwinds:

- `UndoMessages()` sends every undo message on the stack, newest first, together
- `UndoMessagesSince("car")` and `UndoMessages(entry => ...)` unwind part of it
- `UndoSequentially()` sends the newest undo message, waits for it to be confirmed, then sends the next. The saga is
  `Compensating` while it unwinds, then `Compensated` when the stack is empty. An undo message that fails for good
  leaves the saga `CompensationFailed` with the rest of the stack still there

Nothing unwinds by itself: a failure no `Compensate` method matches leaves the stack alone. The catch-all is one line,
`public OutgoingMessages Compensate(object failed, ExceptionInfo ex) => UndoMessages();`. A catch-all covers every
message the saga's methods return, as their signatures show them.

**`[CompletesSaga]`.** Put `[CompletesSaga]` on the method that finishes the saga, like the trip's
`Handle(HotelBooked)` below, and a catch-all leaves out what that method returns. The trip's `TripBooked` is what the
saga says when it's done, not a step that can fail and be compensated. The attribute doesn't complete the saga for
you, so the method still calls `MarkCompleted()`. Wolverine doesn't guess which method completes the saga: without the
attribute, the catch-all covers that method's messages like any other's. `[Compensates]` still names a message to
cover either way. Here is Restate's trip booking example as a saga:

<!-- snippet: sample_undo_stack_trip -->
<a id='snippet-sample_undo_stack_trip'></a>
```cs
[RetainWhenCompleted(Days = 7)]
public class Trip : CompensatingSaga, IRevisioned
{
    public Guid Id { get; set; }
    public string CustomerId { get; set; } = "";
    public CarRequest Car { get; set; } = null!;
    public HotelRequest Hotel { get; set; } = null!;

    public static (Trip, BookFlight) Start(BookTrip command)
    {
        var trip = new Trip { Id = command.TripId, CustomerId = command.CustomerId, Car = command.Car, Hotel = command.Hotel };
        trip.PushUndo(new CancelFlight(trip.Id, trip.CustomerId), "flight", confirmedBy: typeof(FlightCancelled));
        return (trip, new BookFlight(trip.Id, trip.CustomerId, command.Flight));
    }

    public BookCar Handle(FlightBooked booked)
    {
        PushUndo(new CancelCar(Id, CustomerId), "car", confirmedBy: typeof(CarCancelled));
        return new BookCar(Id, CustomerId, Car);
    }

    public BookHotel Handle(CarBooked booked)
    {
        PushUndo(new CancelHotel(Id, CustomerId), "hotel", confirmedBy: typeof(HotelCancelled));
        return new BookHotel(Id, CustomerId, Hotel);
    }

    // TripBooked is what the trip says when it's finished, so the catch-all below doesn't cover it
    [CompletesSaga]
    public TripBooked Handle(HotelBooked booked)
    {
        MarkCompleted();
        return new TripBooked(Id);
    }

    // A refusal, wherever the provider runs: tell the traveller why, then cancel everything, newest first, each one
    // confirmed before the next, and close the trip once the last cancellation is confirmed. An outage matches nothing
    // here, so that booking is dead lettered after its retries and the trip waits until someone replays it
    public (TripCancelled, UndoSequence) Compensate(object failed, RemoteFailure<BookingRefusedException> refused)
        => (new TripCancelled(Id, refused.Message), UndoSequentially(completeWhenDone: true));

    // No rooms: give the car back too, all at once, but keep the flight
    public OutgoingMessages Compensate(BookHotel failed, RemoteFailure<NoRoomsException> noRooms) => UndoMessagesSince("car");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/Trip.cs#L62-L107' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_undo_stack_trip' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

**Push before the step.** An undo pushed in a handler that also sends a message is *pending*: that message is its step,
and the step's reply confirms it. Wolverine ties the reply to the step for you. An unwind includes pending entries by
default (pass `includePending: false` to skip them), so a step whose outcome is unknown, say a booking that failed but
may have gone through on the provider's side, is undone too. Keep undo messages idempotent.

**Pushing after the step.** Wolverine can't tell an undo pushed *after* a step from one pushed *before* the next step
when the same handler sends that next step. Such an undo counts as pending until the next step replies. That only
matters if an unwind skips pending entries; call `ConfirmUndo("withdrawal")` in the same handler to mark it confirmed
straight away. An undo pushed in a handler that sends nothing is confirmed at once, and `ConfirmUndo(step)` also covers
any reply Wolverine can't tie to its step.

**Confirming a sequential unwind.** Each undo message is sent asking for Wolverine's acknowledgement, which its handler
sends once it succeeds. Push it with `confirmedBy: typeof(FlightCancelled)` to have the handler's own reply confirm it
instead. Either way, no `Handle(FlightCancelled)` method is needed. By default the saga stays open after the unwind;
`UndoSequentially(completeWhenDone: true)` completes it once the last undo message is confirmed (an event-sourced saga
gets a `SagaCompleted` event). Don't call `MarkCompleted()` while the saga unwinds: the confirmations would find no saga
and the unwind would stop.

**Saying why.** A `Compensate` method can return the undo sequence in a tuple with whatever else it has to say: an
event for an event-sourced saga's stream, a message to send, or both. The unwind is exactly the same as returning the
undo sequence alone:

<!-- snippet: sample_compensate_returns_an_event_with_the_undo_sequence -->
<a id='snippet-sample_compensate_returns_an_event_with_the_undo_sequence'></a>
```cs
public class EventSourcedTrip : EventSourcedSaga
{
    public Guid Id { get; set; }
    public string CustomerId { get; set; } = "";
    public CarRequest Car { get; set; } = null!;
    public HotelRequest Hotel { get; set; } = null!;

    public static (TripStarted, SagaUndoPushed, OutgoingMessages) Start(BookTrip command)
        => (new TripStarted(command.TripId, command.CustomerId, command.Car, command.Hotel),
            PushedUndo(new CancelFlight(command.TripId, command.CustomerId), "flight", confirmedBy: typeof(FlightCancelled)),
            [new BookFlight(command.TripId, command.CustomerId, command.Flight)]);

    public OutgoingMessages Handle(FlightBooked booked)
    {
        PushUndo(new CancelCar(Id, CustomerId), "car", confirmedBy: typeof(CarCancelled));
        return [new BookCar(Id, CustomerId, Car)];
    }

    public OutgoingMessages Handle(CarBooked booked)
    {
        PushUndo(new CancelHotel(Id, CustomerId), "hotel", confirmedBy: typeof(HotelCancelled));
        return [new BookHotel(Id, CustomerId, Hotel)];
    }

    public (SagaCompleted, OutgoingMessages) Handle(HotelBooked booked) => (new SagaCompleted(), [new TripBooked(Id)]);

    // A refusal: the event, then the unwind. The trip stays open, Compensated
    [Compensates(typeof(BookFlight), typeof(BookCar), typeof(BookHotel))]
    public (TripUnwindStarted, UndoSequence) Compensate(object failed, RemoteFailure<BookingRefusedException> refused)
        => (new TripUnwindStarted("A provider refused a booking"), UndoSequentially());

    // No cars: the unwind first this time, and the trip closes once the last cancellation is confirmed
    public (UndoSequence, TripUnwindStarted) Compensate(BookCar failed, RemoteFailure<NoCarsException> noCars)
        => (UndoSequentially(completeWhenDone: true), new TripUnwindStarted("No cars"));

    // No rooms: the event, the unwind, and a message for the traveller
    public (TripUnwindStarted, UndoSequence, OutgoingMessages) Compensate(BookHotel failed,
        RemoteFailure<NoRoomsException> noRooms)
        => (new TripUnwindStarted("No rooms"), UndoSequentially(completeWhenDone: true),
            [new NotifyTraveller(Id, "No rooms")]);

    public void Apply(TripStarted e)
    {
        Id = e.TripId;
        CustomerId = e.CustomerId;
        Car = e.Car;
        Hotel = e.Hotel;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/EventSourcedTrip.cs#L27-L77' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_compensate_returns_an_event_with_the_undo_sequence' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- Jeremy to review -->
**How undo messages are kept.** <Badge type="tip" text="7.0" /> The stack is saved with the saga's state. Each undo
message is stored as System.Text.Json along with its Wolverine message type name, and when it is sent it's read back as
whatever message type that name resolves to, just like the inbox and the scheduled message store read a message. So an
undo message must round trip through System.Text.Json, and if you rename an undo message type (or the `confirmedBy`
reply type), or move it to another namespace or assembly while sagas that pushed it are still running, register its old
name as an alias and those sagas will still unwind:

```cs
opts.RegisterMessageType(typeof(ReleaseSeats), "Retired.Seating.FreeTheSeats");
```

Each entry keeps the .NET type name too, and Wolverine falls back to it for an entry whose message type name it doesn't
know, including entries written before Wolverine 7.0. An event-sourced saga keeps its stack as Wolverine's own events on its stream
(`wolverine_saga_undo_pushed`, `wolverine_saga_undo_sent` and so on), and its `Start` returns `PushedUndo(...)` among its
events, since there is no saga yet to call `PushUndo()` on. With EF Core, `MapCompensatingSaga()` maps the stack as JSON
too.

Each entry of the compensation log also records the failed message's envelope id and the undo messages the compensation
sent, with their step tags.

## Marking a Saga as Complete

When a `Saga` workflow is complete, call the `MarkCompleted()` method as shown in the following method
to let Wolverine know that the `Saga` can be safely deleted:

<!-- snippet: sample_using_saga_mark_completed -->
<a id='snippet-sample_using_saga_mark_completed'></a>
```cs
// Apply the CompleteOrder to the saga
public void Handle(CompleteOrder complete, ILogger<Order> logger)
{
    logger.LogInformation("Completing order {Id}", complete.Id);

    // That's it, we're done. Delete the saga state after the message is done.
    MarkCompleted();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/OrderSagaSample/OrderSaga.cs#L42-L52' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_saga_mark_completed' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`MarkFailed(reason)` <Badge type="tip" text="7.2" /> completes a saga as a failure. For a
[child saga](/guide/durability/saga-children) that is what its parent hears, as `ChildSagaFailed<TChild>` with that
reason. For any other saga it's the same as `MarkCompleted()`.

## Parent and Child Sagas <Badge type="tip" text="7.2" />

A saga can start other sagas and wait for their results, like a child workflow in Temporal or a sub-orchestration in
Durable Functions. The parent calls `StartChild<TChild>(message)` with the child's starting message, and Wolverine
sends it `ChildSagaCompleted<TChild>` or `ChildSagaFailed<TChild>`, carrying the child's final state, when the child
completes. `CancelChildren()` cancels the children still running, and so does completing the parent. The links are
kept in each saga's state, in `Saga.SagaLinks`, and an event-sourced saga records them as events in its stream. See
[Parent and Child Sagas](/guide/durability/saga-children).

## Keeping Completed Sagas <Badge type="tip" text="7.0" />

By default a saga is deleted as soon as it calls `MarkCompleted()`. That leaves nothing to look at afterward, so you
can't answer "what happened to order 123 yesterday?" from the saga itself. You can opt into keeping completed sagas
for a while instead, either for one saga type with an attribute:

<!-- snippet: sample_retain_when_completed -->
<a id='snippet-sample_retain_when_completed'></a>
```cs
// Keep each shipment for two days after it completes
[RetainWhenCompleted(Days = 2)]
public class ShipmentSaga : Saga
{
    public string Id { get; set; } = string.Empty;
    public bool Delivered { get; set; }

    public static ShipmentSaga Start(ShipmentRequested command) => new() { Id = command.ShipmentId };

    public void Handle(ShipmentDelivered command)
    {
        Delivered = true;
        MarkCompleted();
    }

    // A message for a shipment that already completed comes here, never to Handle()
    public static void NotFound(ShipmentDelivered command, ILogger<ShipmentSaga> logger)
    {
        logger.LogInformation("Shipment {Id} was already delivered", command.ShipmentId);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/Sagas/saga_retention_policy_5572.cs#L37-L61' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_retain_when_completed' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

or for every saga type in the application:

<!-- snippet: sample_retain_completed_sagas_policy -->
<a id='snippet-sample_retain_completed_sagas_policy'></a>
```cs
// Keep every completed saga for 3 days before deleting it
opts.Policies.RetainCompletedSagas(3.Days());
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/Sagas/saga_retention_policy_5572.cs#L79-L84' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_retain_completed_sagas_policy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The attribute takes `Days`, `Hours` and `Minutes`, adds them up, and wins over the global policy for that saga type.

A saga type that backs a Wolverine.Http [operation status endpoint](/guide/http/operation-status#reading-the-result-after-the-operation-completes)
(an endpoint that returns `AcceptedOperation<TSaga>`) is retained without either, for one day by default, so the status
endpoint can still report the operation's result. The attribute and the global policy both win over that period.

A retained saga that completes is saved with `Saga.CompletedAt` set to the time it completed, and `IsCompleted()`
returns true for it. From then on Wolverine treats it like a saga that no longer exists:

* A message for it goes to the saga's `NotFound` method for that message type, never to `Handle`
* A `TimeoutMessage` for it is ignored
* With no `NotFound` method, the message fails with `UnknownSagaException`, the same as for a deleted saga
* A `StartOrHandle` message for it does not start a new saga over the completed one, which keeps its id. The message
  is logged and not handled

A saga that completes in its `Start` method is kept as well.

Retained sagas are deleted once they have been completed for longer than the retention period. A node agent does that,
one per saga store, so only one node in the cluster sweeps each store. It runs every hour by default; change that with
`opts.Durability.CompletedSagaSweepInterval`. The agent needs Wolverine's node coordination, so it runs in the
`Balanced` and `Solo` durability modes, but not with `MediatorOnly` or `Serverless`.

In a cluster with [node workloads](/guide/durability/node-roles), the sweep only runs on a node with the `Durability`
workload. If no node runs `Durability`, nothing deletes your retained sagas.

The saga diagnostics on `IWolverineRuntime.SagaStorage` leave completed sagas out of `QuerySagasAsync()` and
`ListSagaInstancesAsync()`, so you see the same instances you did before turning retention on. Pass
`includeCompleted: true` to `QuerySagasAsync()` to see them too. `ReadSagaAsync()` reads a completed saga by its id
either way, and idle saga queries never count a completed saga.

Retention works with these saga storages:

| Saga storage | How completed sagas are kept |
|---|---|
| Lightweight tables (PostgreSQL, SQL Server, MySQL, SQLite, Oracle) | A nullable `completed_at` column, added to existing tables by the usual migration. The sweep covers every tenant database under database-per-tenant storage |
| Marten, Polecat, Fisher | `CompletedAt` on the saga document. The sweep reads the default tenant |
| EF Core | `CompletedAt` as a mapped column on your saga entity, which needs a migration. If you `Ignore()` it, retaining that saga type is refused at startup |
| RavenDB | `CompletedAt` on the saga document |
| CosmosDB | `CompletedAt` on the saga document. Saga documents carry no type marker, so with several retained saga types the sweep keeps every completed saga for the longest of their retention periods |
| In memory | Not retained: completed sagas are deleted as before |
| Redis, Azure Blob Storage, Amazon S3 | Not supported. `[RetainWhenCompleted]` on a saga stored there is refused at startup, and the global policy skips it |

If one of your saga types already has its own `CompletedAt`, it hides the one on `Saga` (compiler warning CS0108),
and a retained saga would not be recognized as completed when it is loaded again. Wolverine refuses to start when
retention is on for that saga type, by attribute or by the global policy, so remove or rename your property. With
retention off for that saga type, Wolverine doesn't care.

Turning retention off again leaves the sagas that were already kept in storage. They are no longer swept, and nothing
stops a later message from reaching them. To clear them out, either delete them by hand, or turn retention back on
for a little while so the sweep deletes them.

## Completing a Saga from Outside its Handlers <Badge type="tip" text="7.0" />

Sometimes a saga is never going to finish, say because the partner it waits on went away, and an operator wants to
end it. The saga diagnostics on `IWolverineRuntime.SagaStorage`, the ones monitoring tools like CritterWatch use,
can complete one saga instance without sending it a message:

<!-- snippet: sample_completing_a_saga_from_outside_its_handlers -->
<a id='snippet-sample_completing_a_saga_from_outside_its_handlers'></a>
```cs
var sagas = host.GetRuntime().SagaStorage;
var sagaType = typeof(Subscription).FullName!;

if (sagas.SupportsSagaCompletion(sagaType))
{
    var result = await sagas.CompleteSagaAsync(sagaType, subscriptionId,
        "The customer closed their account through support", cancellationToken);

    // Deleted, Retained, CompletionAppended, AlreadyCompleted or NotFound
    Console.WriteLine(result.Outcome);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaDiagnosticsSamples.cs#L16-L30' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_completing_a_saga_from_outside_its_handlers' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The saga is completed the way `MarkCompleted()` would complete it, but none of its handlers run:

* A saga type that is not retained is deleted
* A retained saga type (see above) is kept with `CompletedAt` set
* An [event-sourced saga](/guide/durability/event-sourced-sagas) gets a `SagaCompleted` event with the reason in its
  `Reason`, plus the `Archived` event for an `[ArchiveWhenCompleted]` saga. Its stream is never deleted

The reason is required, and Wolverine logs it with the saga type and id. A saga that has already completed, or does not
exist, is left alone and reported as `AlreadyCompleted` or `NotFound`. If a handler changes the saga while it is being
completed, the call fails with a concurrency exception and changes nothing, where the storage can tell: the
lightweight tables check the saga's version, RavenDB its change vector, CosmosDB its ETag, an event-sourced saga its
stream version, Marten a retained saga's revision, and EF Core whatever concurrency token your mapping has.

Every built-in saga storage that the saga diagnostics cover supports this (the lightweight tables, Marten, Polecat,
Fisher, EF Core, RavenDB and CosmosDB). Like `ReadSagaAsync()`, it works on the default tenant or main database. An
`ISagaStoreDiagnostics` written for an older Wolverine keeps working, and says it can't complete sagas.

To complete a saga that belongs to a tenant, pass the tenant id <Badge type="tip" text="7.0" />. The saga is completed
where that tenant's sagas are kept: through a session for the tenant on Marten, Polecat and Fisher, through the
tenant's `DbContext` under Wolverine-managed EF Core multi-tenancy, and in the tenant's own database for the
lightweight saga tables under database-per-tenant storage (in the main database otherwise, where every tenant's sagas
are kept). `ReadSagaAsync(sagaTypeName, id, tenantId, token)` reads a tenant's saga the same way. Ask
`SupportsSagaCompletion(sagaTypeName, tenantId)` first: RavenDB, CosmosDB and an `ISagaStoreDiagnostics` written for an
older Wolverine say no for any tenant but the default, and throw `NotSupportedException` rather than complete another
tenant's saga. <!-- Jeremy to review -->

<!-- snippet: sample_completing_a_tenants_saga_from_outside_its_handlers -->
<a id='snippet-sample_completing_a_tenants_saga_from_outside_its_handlers'></a>
```cs
var sagas = host.GetRuntime().SagaStorage;
var sagaType = typeof(Subscription).FullName!;

// Completed where tenant1's sagas are kept: its own database, or a session or DbContext for the tenant
if (sagas.SupportsSagaCompletion(sagaType, "tenant1"))
{
    var result = await sagas.CompleteSagaAsync(sagaType, subscriptionId,
        "The tenant cancelled its contract", "tenant1", cancellationToken);

    Console.WriteLine(result.Outcome);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaDiagnosticsSamples.cs#L36-L50' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_completing_a_tenants_saga_from_outside_its_handlers' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This is what `IActorRegistry.StopAsync()` uses to stop a tenant's [actor](/guide/durability/actors#the-registry). <!-- Jeremy to review -->

## Recording a Saga's Message History <Badge type="tip" text="7.0" />

A saga kept as a document or a row only has its current state. To see how it got there, you can have Wolverine record
a row for every message the saga handles: the message's type and id, when it was handled, the saga method that handled
it, the outcome, and the messages the saga sent while it did. It never records the saga's state. Opt in for one saga
type with an attribute:

<!-- snippet: sample_record_saga_history_attribute -->
<a id='snippet-sample_record_saga_history_attribute'></a>
```cs
// Record a row for every message this saga handles
[RecordSagaHistory]
public class HistorySaga : Saga
{
    public string Id { get; set; } = string.Empty;
    public int Advances { get; set; }

    public static (HistorySaga, HistorySagaTimeout) Start(StartHistorySaga command)
        => (new HistorySaga { Id = command.Id }, new HistorySagaTimeout(command.Id));

    public HistorySagaAdvanced Handle(AdvanceHistorySaga command)
    {
        Advances++;
        return new HistorySagaAdvanced(Id);
    }

    public void Handle(FinishHistorySaga command) => MarkCompleted();

    public void Handle(FailHistorySaga command) => throw new InvalidOperationException("You shall not pass");

    public void Handle(HistorySagaTimeout timeout) => MarkCompleted();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.ComplianceTests/Sagas/SagaHistoryCompliance.cs#L28-L51' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_record_saga_history_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

or for every saga in the application:

<!-- snippet: sample_record_saga_history_for_every_saga -->
<a id='snippet-sample_record_saga_history_for_every_saga'></a>
```cs
opts.Policies.RecordSagaHistory();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaFaults/OrdersProgram.cs#L72-L74' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_record_saga_history_for_every_saga' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It's off by default, because every message the saga handles writes one more row.

Each row has one of these outcomes:

| Outcome | When |
|---|---|
| `Started` | The message started the saga |
| `Continued` | The message was handled and the saga is still running |
| `Completed` | The message completed the saga |
| `Compensated` | The message was a `Fault<T>` that one of the saga's `Compensate` methods handled (see [compensating failed steps](#compensating-failed-steps)) |
| `NotFound` | The message reached a retained saga that had already completed, and went to its `NotFound` method |

A failed attempt is not recorded. The saga's dead letters carry its saga id, so a monitoring tool can put them on the
same timeline (see [Finding a saga's dead letters](/guide/durability/dead-letter-storage#finding-a-saga-s-dead-letters)).

### Where the history is kept

The rows go in a `wolverine_saga_history` table in Wolverine's message store, keyed by the saga type and the saga id.
The table is only created once some saga records its history. It's written in the same transaction as the saga itself,
through the same outbox enlistment Wolverine uses for the messages the saga sends, so a message whose handling fails or
rolls back leaves no row behind.

| Saga storage | How the history is written |
|---|---|
| Lightweight tables (PostgreSQL, SQL Server, MySQL, SQLite) | In the saga's own transaction, in the same database |
| Marten, Polecat, Fisher | In the session that saves the saga, in that store's Wolverine message store |
| EF Core | In the `DbContext`'s transaction, in the message store's database |
| In memory, with a relational message store | Written on its own, as a best effort, before the saga is saved |
| RavenDB, CosmosDB, Oracle | Not supported. Those message stores keep no saga history; a warning is logged once and nothing is recorded |

Under database-per-tenant message storage, each tenant's history lands in that tenant's database, next to that tenant's
sagas, and is read back from it.

### How long the history is kept

The history lives exactly as long as the saga:

* A saga that is deleted when it completes takes its history with it, in the same transaction. Without retention you
  see the history of running sagas only.
* A saga kept by [`[RetainWhenCompleted]` or `RetainCompletedSagas()`](#keeping-completed-sagas) keeps its history,
  including the `Completed` row and any late `NotFound` messages, until the same sweep that deletes the saga deletes
  its history too.

### Reading the history

The history is read through `ISagaHistoryDiagnostics`, which is how CritterWatch reads the stream of an
[event-sourced saga](/guide/durability/event-sourced-sagas), so both kinds of saga show up as one timeline:

<!-- snippet: sample_reading_a_sagas_message_history -->
<a id='snippet-sample_reading_a_sagas_message_history'></a>
```cs
var history = (ISagaHistoryDiagnostics)host.GetRuntime().SagaStorage;
var page = await history.ReadSagaHistoryAsync(typeof(Subscription).FullName!, subscriptionId,
    new SagaHistoryPageRequest(Page: 1, PageSize: 50, TenantId: "acme"), cancellationToken);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaDiagnosticsSamples.cs#L92-L98' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_reading_a_sagas_message_history' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Each entry is one handled message: `Version` is its position in the history, `EventTypeName` is Wolverine's name for
the message type, and `Data` holds the whole row, outcome and sent messages included. Name the tenant to read from
that tenant's database; without one, every message store is read. `SagaDescriptor.HistoryKind` is `MessageLog` for
these sagas, and since the history holds no saga state, `ReadSagaAtAsync()` refuses them.

An event-sourced saga needs none of this: its stream is its history, so `[RecordSagaHistory]` is ignored there.

## Last Modified Time <Badge type="tip" text="7.0" />

Every `Saga` has a `LastModified` property, a `DateTimeOffset` in UTC. Wolverine sets it whenever it inserts or
updates the saga, whichever storage you use, so you can order saga instances by it or look for the ones that have not
changed in a long time. It's set by Wolverine's saga persistence, not by your code: a value your handler assigns is
overwritten on the next save.

Sagas saved before Wolverine 7.0 get a value from the store's own modification timestamp where there is one (Marten's
`mt_last_modified`, or the lightweight saga table's `last_modified` column on PostgreSQL, SQL Server, MySQL and SQLite),
and otherwise read back as `default(DateTimeOffset)` until their next update. With EF Core the property is a mapped
column on your saga entity, so it needs a migration; see the [7.0 migration guide](/guide/migration#saga-lastmodified-is-set-by-every-saga-store).

The lightweight saga tables (PostgreSQL, SQL Server, MySQL, SQLite and Oracle) index `last_modified`, so finding the
sagas that have been idle for a while does not scan the table. With EF Core, add the index to your own model; see
[the EF Core saga docs](/guide/durability/efcore/sagas#the-lastmodified-column). With Marten, add Marten's last-modified
index to the saga's document mapping; see [the Marten saga docs](/guide/durability/marten/sagas#indexing-lastmodified-for-idle-sagas).

### Finding Idle Sagas <Badge type="tip" text="7.0" />

A saga that has not been written for days is usually stuck waiting for a message that is never coming. The saga
diagnostics on `IWolverineRuntime.SagaStorage` also implement `ISagaIdleDiagnostics`, which counts and lists the
instances of a saga type by `LastModified`. Monitoring tools like CritterWatch use it for idle saga counts and alerts,
and you can call it yourself:

<!-- snippet: sample_finding_idle_sagas -->
<a id='snippet-sample_finding_idle_sagas'></a>
```cs
var idle = (ISagaIdleDiagnostics)host.GetRuntime().SagaStorage;
var sagaType = typeof(Subscription).FullName!;

if (idle.SupportsIdleQueries(sagaType))
{
    var twoDaysAgo = DateTimeOffset.UtcNow.AddDays(-2);

    // How many Subscription instances have not been written for two days?
    var count = await idle.CountIdleSagasAsync(sagaType, twoDaysAgo, tenantId: null, cancellationToken);

    // And which are they, least recently modified first, 50 at a time?
    var page = await idle.QuerySagasByLastModifiedAsync(sagaType,
        SagaLastModifiedRange.Before(twoDaysAgo), new DocumentQueryOptions(1, 50), cancellationToken);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaDiagnosticsSamples.cs#L55-L72' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_finding_idle_sagas' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`SagaLastModifiedRange` takes a modified-after bound (inclusive) and a modified-before bound (exclusive), and either can
be left open. Completed sagas are either deleted or, when [they are kept](#keeping-completed-sagas), left out, so every
instance these calls find is still open.

Which saga storage answers depends on where the saga lives:

| Saga storage | Idle saga queries |
|---|---|
| Lightweight tables (PostgreSQL, SQL Server, MySQL, SQLite, Oracle) | Yes, over the indexed `last_modified` column. Under database-per-tenant message storage, pass the tenant id to read that tenant's database |
| Marten, Polecat, Fisher | Yes, over the saga document's `LastModified`, for the default tenant. On Marten that is the `mt_last_modified` column, which `IndexLastModified()` indexes |
| EF Core | Yes, when `LastModified` is mapped (not `Ignore()`d) in your `DbContext`, for the `DbContext` the container resolves |
| RavenDB | Yes, over the saga document's `LastModified`, for the registered document store's database. The calls wait up to 15 seconds for RavenDB's index to catch up with the latest writes, so the count includes them |
| CosmosDB | Yes, over the saga document's `LastModified`, but only when that saga type is the only one your application stores in CosmosDB. Saga documents share the Wolverine container and carry no type marker, so with several saga types a count would mix them: `SupportsIdleQueries` returns false and the calls throw `NotSupportedException` instead |

A tenant id a storage cannot scope the query to is refused with a `DocumentCriteriaNotSupportedException`, rather than
answered from another tenant's sagas. Saga types are named as they are for the other saga diagnostics: the full type
name, or the short name.

### Filtering and Ordering Saga Queries <Badge type="tip" text="7.2" />

`QuerySagasAsync()`, `ListSagaInstancesAsync()`, the idle saga queries, the open saga counts and the retention sweep
page and order by the saga's identity (the idle queries by `LastModified`) with the store's own LINQ, and need nothing
else. A `Where` or `OrderBy` text of your own in `DocumentQueryOptions`, such as the filters of CritterWatch's saga
explorer, is translated by JasperFx's dynamic LINQ engine, which is in its own package, `JasperFx.DynamicLinq`.
WolverineFx does not reference it, so an application that wants those filters references it, on the same version as
JasperFx:

```xml
<PackageReference Include="JasperFx.DynamicLinq" Version="3.27.0" />
```

There is nothing to register: JasperFx finds the engine when the package is deployed with the application. Without it,
`GetQueryCapabilities()` reports `CanFilter` and `CanOrder` as false with a reason that names the package, and a query
with a `Where` or an `OrderBy` is refused with a `DocumentCriteriaNotSupportedException` saying to add
`JasperFx.DynamicLinq`, never answered unfiltered. The same goes for a `Where` or `OrderBy` given to the EF Core
`IDocumentStoreDiagnostics`. The lightweight saga tables never take a `Where` or an `OrderBy`, with or without the
package, and a Native AOT application cannot run dynamic LINQ at all, so leave the package out of one.

### Counting Open Sagas <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->

`ISagaStoreDiagnostics.CountSagasAsync` counts the open instances of a saga type, the ones that are stored and not
completed: the same set `QuerySagasAsync` returns without `includeCompleted`. It is a count in the store, never a load
of the sagas:

<!-- snippet: sample_counting_open_sagas -->
<a id='snippet-sample_counting_open_sagas'></a>
```cs
var sagas = host.GetRuntime().SagaStorage;
var sagaType = typeof(Subscription).FullName!;

if (sagas.SupportsSagaCounts(sagaType))
{
    var open = await sagas.CountSagasAsync(sagaType, tenantId: null, cancellationToken);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaDiagnosticsSamples.cs#L77-L87' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_counting_open_sagas' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

You rarely need to call it yourself: Wolverine's durability metrics sweep counts every saga type for you and publishes
the counts to the `wolverine.sagas.open` gauge and to `IWolverineObserver.SagaCounts`. See
[Open Saga Counts](/guide/logging#open-saga-counts) for which node counts, how tenants are handled and how to change the
period or turn the counts off.

| Saga storage | Open saga counts |
|---|---|
| Lightweight tables (PostgreSQL, SQL Server, MySQL, SQLite, Oracle) | `count(*)` over the saga table, `completed_at is null`. Under database-per-tenant message storage, pass the tenant id to count that tenant's database. A saga table that does not exist yet counts zero |
| Marten, Polecat, Fisher | A count over the saga documents of a session for the tenant. Before the first count of a saga type, Wolverine asks the store whether the saga's document table exists, without applying any schema (Marten's `ExistingTableFor()`, an `OBJECT_ID` check on Polecat, Fisher's own document diagnostics); while it does not, the count is zero and no query runs, so counting never creates the table under `AutoCreate.CreateOrUpdate` and never fails under `AutoCreate.None`. An event-sourced saga is counted by its Inline snapshot documents; one you keep `Live` has no documents, so `SupportsSagaCounts` is false and the count throws `NotSupportedException` |
| EF Core | A count over the saga's `DbSet`, in the `DbContext` Wolverine builds for the tenant under Wolverine-managed multi-tenancy. EF Core creates nothing on a query; a saga table that has not been migrated yet counts zero |
| RavenDB | The saga collection's document count from RavenDB's collection statistics, for the registered document store's database, so no index is created; a collection that does not exist yet counts zero. A saga type that [keeps its completed sagas](#keeping-completed-sagas) is counted by a query on `CompletedAt` instead (waiting up to 15 seconds for the index, like the idle queries), once its collection holds documents |
| CosmosDB | A count over the saga documents, only when that saga type is the only one your application stores in CosmosDB, for the same reason as the idle queries |

Counting is a read: it never creates a saga's table, collection or index. <!-- Jeremy to review --> A saga type whose
storage does not exist yet (it has never been started, or its table has not been migrated) has no open instances, so it
counts zero rather than being left out of the counts or logging an error. Completed sagas are deleted or, when
[they are kept](#keeping-completed-sagas), left out. A saga type no storage owns
counts zero. A tenant a storage cannot scope the count to is refused with a `DocumentCriteriaNotSupportedException`.
An `ISagaStoreDiagnostics` written for an older Wolverine keeps working: by default it counts through a one-row
`QuerySagasAsync` where that query is supported, for the default tenant, and otherwise says it cannot count.

An actor type is a saga type, so wherever the saga diagnostics list it, its stored instances are counted the same way.
That is the number of actors stored; `wolverine.actors.loaded` is the number currently in memory, a different question.

## Timeout Messages

You may frequently want to create "timeout" messages as part of a `Saga` to enforce time limitations. This can be done
with scheduled messages in Wolverine, but because this usage is so common with `Saga` implementations and because
Wolverine really wants you to be able to use pure functions as much as possible, you can subclass the Wolverine `TimeoutMessage`
for any logical message that will be scheduled in the future like so:

<!-- snippet: sample_ordertimeout -->
<a id='snippet-sample_ordertimeout'></a>
```cs
// This message will always be scheduled to be delivered after
// a one minute delay
public record OrderTimeout(string Id) : TimeoutMessage(1.Minutes());
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/OrderSagaSample/OrderSaga.cs#L18-L23' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_ordertimeout' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

That `OrderTimeout` message can be published with normal cascaded messages (or by calling `IMessageBus.PublishAsync()` if you prefer)
like so:

<!-- snippet: sample_starting_a_saga_inside_a_handler -->
<a id='snippet-sample_starting_a_saga_inside_a_handler'></a>
```cs
// This method would be called when a StartOrder message arrives
// to start a new Order
public static (Order, OrderTimeout) Start(StartOrder order, ILogger<Order> logger)
{
    logger.LogInformation("Got a new order with id {Id}", order.OrderId);

    // creating a timeout message for the saga
    return (new Order{Id = order.OrderId}, new OrderTimeout(order.OrderId));
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/OrderSagaSample/OrderSaga.cs#L29-L40' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_starting_a_saga_inside_a_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And the handler for the message type is just a normal handler signature:

<!-- snippet: sample_handling_a_timeout_message -->
<a id='snippet-sample_handling_a_timeout_message'></a>
```cs
// Delete this order if it has not already been deleted to enforce a "timeout"
// condition
public void Handle(OrderTimeout timeout, ILogger<Order> logger)
{
    logger.LogInformation("Applying timeout to order {Id}", timeout.Id);

    // That's it, we're done. Delete the saga state after the message is done.
    MarkCompleted();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/OrderSagaSample/OrderSaga.cs#L54-L65' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_handling_a_timeout_message' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Replacing Earlier Timeouts <Badge type="tip" text="7.0" />

Sometimes a saga needs to move its own deadline. Think of a subscription that bills on a timer, where the customer
changes their plan halfway through a billing period. The new plan starts a fresh billing period right now, so the
`BillingPeriodEnded` timeout that's already scheduled for the old period should never fire. Rather than making you
compare a period number in every timeout against the saga's own state, you can just tell Wolverine that a newer timeout
of that type replaces the older ones with `[ReplacesEarlierTimeouts]`:

<!-- snippet: sample_replaces_earlier_timeouts -->
<a id='snippet-sample_replaces_earlier_timeouts'></a>
```cs
[ReplacesEarlierTimeouts]
public record BillingPeriodEnded([property: SagaIdentity] Guid SubscriptionId, int Period, TimeSpan Delay)
    : TimeoutMessage(Delay);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/SubscriptionMessages.cs#L41-L45' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_replaces_earlier_timeouts' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Now, any time the saga schedules a new `BillingPeriodEnded`, Wolverine remembers that one as the latest for that saga.
If an earlier `BillingPeriodEnded` still fires, it's logged at `Debug` and discarded before it ever gets to your
`Handle()` method, and where the message store can, the superseded scheduled message is deleted outright when its
replacement is scheduled. Here's the whole saga from the
[SagasVsDurableWorkflows](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows) sample in
the CritterStackSamples repository. Note that the `Handle(ChangePlan)`
method just returns a new `BillingPeriodEnded`, with no "is this the timeout for the current period?" guard anywhere:

<!-- snippet: sample_subscription_saga -->
<a id='snippet-sample_subscription_saga'></a>
```cs
[SagaMissing(SagaMissingBehavior.Discard)]
[RetainWhenCompleted(Days = 30)]
public class Subscription : Saga, IRevisioned
{
    public Guid Id { get; set; }

    public string CustomerId { get; set; } = "";
    public TimeSpan BillingPeriod { get; set; }
    public int MaxBillingPeriods { get; set; }

    // Everything Temporal's queries read is a property here
    public bool InTrial { get; set; } = true;
    public int BillingPeriodNumber { get; set; } = 1;
    public decimal BillingPeriodCharge { get; set; }
    public decimal TotalCharged { get; set; }

    public static (Subscription, SendEmail, TrialEnded) Start(StartSubscription command)
        => (new Subscription
            {
                Id = command.SubscriptionId,
                CustomerId = command.CustomerId,
                BillingPeriod = command.BillingPeriod,
                MaxBillingPeriods = command.MaxBillingPeriods,
                BillingPeriodCharge = command.InitialCharge
            },
            new SendEmail(command.SubscriptionId, command.CustomerId, EmailKind.Welcome),
            new TrialEnded(command.SubscriptionId, command.TrialPeriod));

    public OutgoingMessages Handle(TrialEnded _)
    {
        InTrial = false;
        return chargeOrFinish();
    }

    // No "is this the timeout for the current period?" guard: a timeout a later one replaced never gets here
    public OutgoingMessages Handle(BillingPeriodEnded ended) => chargeOrFinish();

    public SendEmail Handle(CancelSubscription _)
    {
        // Temporal notices a cancellation after the trial only when its sleep() wakes up. A saga hears it at once
        MarkCompleted();
        return new SendEmail(Id, CustomerId, InTrial ? EmailKind.CancelledDuringTrial : EmailKind.SubscriptionFinished);
    }

    public void Handle(UpdateBillingCharge update) => BillingPeriodCharge = update.Amount;

    // The new plan's billing period starts now. The BillingPeriodEnded this returns replaces the pending one
    public BillingPeriodEnded Handle(ChangePlan change)
    {
        BillingPeriodCharge = change.Charge;
        BillingPeriod = change.BillingPeriod;
        return new BillingPeriodEnded(Id, BillingPeriodNumber, BillingPeriod);
    }

    // The body of Temporal's while (true) loop: one billing period per timeout
    private OutgoingMessages chargeOrFinish()
    {
        if (BillingPeriodNumber > MaxBillingPeriods)
        {
            MarkCompleted();
            return [new SendEmail(Id, CustomerId, EmailKind.SubscriptionOver)];
        }

        var charge = new ChargeCustomer(Id, CustomerId, BillingPeriodNumber, BillingPeriodCharge);
        TotalCharged += BillingPeriodCharge;
        BillingPeriodNumber++;

        return [charge, new BillingPeriodEnded(Id, BillingPeriodNumber, BillingPeriod)];
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/Subscription.cs#L16-L87' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_subscription_saga' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The attribute keys the replacement by the timeout's message type. If you want several timeout types to replace each
other, or you need to key it by something else, override `TimeoutKey` instead:

```cs
public record TrialEnded([property: SagaIdentity] Guid SubscriptionId, TimeSpan Delay) : TimeoutMessage(Delay)
{
    // Any timeout this saga schedules with the "billing" key replaces
    // the earlier ones with the same key
    protected override string? TimeoutKey => "billing";
}
```

`TimeoutKey` is `protected`, so it's never serialized with the message.

::: info
Wolverine keeps the id of the latest timeout for each key with the saga's state, in `Saga.LatestTimeoutIds`, or as a
`SagaTimeoutScheduled` event on an [event-sourced saga's](/guide/durability/event-sourced-sagas) stream. That property
is marked `[NotMapped]`, so if you're persisting your saga with EF Core and using replacing timeouts, call
`MapReplacingTimeouts()` from `Wolverine.EntityFrameworkCore` in the saga's entity mapping to store it as a JSON column:

```cs
modelBuilder.Entity<Subscription>(map => map.MapReplacingTimeouts());
```

Without that, EF Core doesn't keep the latest timeout ids, and a superseded timeout is handled like any other.
:::

### Cancelling and Rescheduling a Saga's Timeouts <Badge type="tip" text="7.0" />

Completing a saga doesn't cancel the timeouts it scheduled. A `TimeoutMessage` that arrives after the saga is gone is
just dropped, so for most timeouts that's fine. Cancel them anyway when that isn't good enough, like a plain scheduled
message that would fail with `UnknownSagaException` after the saga completes, or long timers piling up in the message
store. A saga handler can return the `CancelScheduled` and `RescheduleScheduled`
[side effects](/guide/messaging/scheduled-cancellation#from-a-message-handler-or-http-endpoint) for its own scheduled
messages, either by the saga's id or by a group id you scheduled them with:

<!-- snippet: sample_saga_cancelling_and_rescheduling_its_timeouts -->
<a id='snippet-sample_saga_cancelling_and_rescheduling_its_timeouts'></a>
```cs
public partial class Trial : Saga
{
    public string Id { get; set; } = string.Empty;

    public static string GroupFor(string id) => $"trial/{id}";

    public static (Trial, TrialExpired, DeliveryMessage<TrialEndingReminder>) Start(StartTrial command)
    {
        var trial = new Trial { Id = command.Id };

        // Both carry the saga's id in their SagaId header. The reminder is in a group too
        return (trial, new TrialExpired(command.Id),
            new TrialEndingReminder(command.Id).ScheduleToGroup(GroupFor(command.Id), 12.Days()));
    }

    // The customer paid, so nothing this trial scheduled should run any more. Cancel by the saga id
    public CancelScheduled Handle(ConvertTrial command)
    {
        MarkCompleted();
        return CancelScheduled.Matching(new ScheduledMessageQuery { SagaId = Id });
    }

    // The customer doesn't want reminders, so cancel just the ones in the trial's group
    public CancelScheduled Handle(MuteTrialReminders command) => CancelScheduled.ForGroup(GroupFor(Id));

    // The trial was extended, so move the expiry (by saga id and message type) and the reminders (by group)
    public (RescheduleScheduled, RescheduleScheduled) Handle(ExtendTrial command)
    {
        var expiry = RescheduleScheduled.Matching(new ScheduledMessageQuery
        {
            SagaId = Id,
            MessageType = typeof(TrialExpired).ToMessageTypeName()
        }, command.NewEnd);

        var reminders = RescheduleScheduled.ForGroup(GroupFor(Id), command.NewEnd.AddDays(-2));

        return (expiry, reminders);
    }

    public void Handle(TrialExpired timeout) => MarkCompleted();

    public void Handle(TrialEndingReminder reminder)
    {
        // Send the reminder email
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.ComplianceTests/Sagas/SagaTimeoutCancellationCompliance.cs#L30-L79' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_saga_cancelling_and_rescheduling_its_timeouts' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Every message a saga handler schedules carries the saga's id in its `SagaId` header, so
`new ScheduledMessageQuery { SagaId = Id }` finds all of them. A timeout returned from `Start` only carries it when
the starting message carries the saga id, as `StartTrial` does above. Otherwise, schedule them in a group. A group is
also the better choice when something outside the saga, like an HTTP endpoint, needs to cancel the same messages.

The change is applied once the saga's transaction commits. If the saga can't be saved, nothing is cancelled or moved.
A timeout that's already due can't be cancelled any more, so the timeout handler should still check the saga's state
before it does anything.

## Drawing a Saga's Flow <Badge type="tip" text="7.0" /> {#drawing-a-sagas-flow}

A saga's steps are spread across its `Start`, `Handle`, `NotFound` and `Compensate` methods, so you follow it by
message type rather than reading it top to bottom. Wolverine can draw the flow for you as a
[Mermaid](https://mermaid.js.org/) diagram: each message in, the saga method that handles it, and what that method
sends, schedules or appends.

```bash
# Every saga in the application, as Markdown
dotnet run -- saga-flow

# One saga, by its class name or full name
dotnet run -- saga-flow ReportExport

# Just the Mermaid source of one saga, written to a file
dotnet run -- saga-flow ReportExport --mermaid-only --file docs/report-export.mmd
```

`dotnet run -- describe` prints the same diagrams in its "Saga Flows" section. The Markdown is a heading and a
` ```mermaid ` block per saga, which GitHub, GitLab and Azure DevOps render as the diagram, so it pastes straight into
a README. For a VitePress site like this one, add `vitepress-plugin-mermaid`. In code, the same diagram comes from
`SagaFlowDiagram.ToMermaid(descriptor)` or `SagaFlowDiagram.ToMarkdown(descriptor)` over a `SagaDescriptor` from
`ServiceCapabilities.ReadFrom()`.

For this saga, which polls an export every five minutes under an hour's deadline:

<!-- snippet: sample_saga_for_the_flow_diagram -->
<a id='snippet-sample_saga_for_the_flow_diagram'></a>
```cs
public class ReportExport : Saga
{
    public Guid Id { get; set; }
    public int Polls { get; set; }

    public static (ReportExport, PollReportExport, ReportExportDeadline) Start(StartReportExport command)
        => (new ReportExport { Id = command.ReportExportId }, new PollReportExport(command.ReportExportId),
            new ReportExportDeadline(command.ReportExportId));

    public PollReportExport Handle(PollReportExport poll)
    {
        Polls++;
        return new PollReportExport(Id);
    }

    // What it sends is decided at run time, so the diagram can only say that there is more
    public OutgoingMessages Handle(ReportExportReady ready)
    {
        MarkCompleted();
        return [new DownloadReportExport(Id, ready.Download)];
    }

    public ReportExportAbandoned Handle(ReportExportDeadline deadline)
    {
        MarkCompleted();
        return new ReportExportAbandoned(Id);
    }

    public void Handle(CancelReportExport command) => MarkCompleted();

    // A cancellation that arrives after the export finished
    public static ReportExportAlreadyClosed NotFound(CancelReportExport command) => new(command.ReportExportId);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/drawing_saga_flows_5670.cs#L551-L587' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_saga_for_the_flow_diagram' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`saga-flow ReportExport` draws:

```mermaid
flowchart TD
    %% The flow of ReportExport, drawn by Wolverine from its saga metadata
    msg_StartReportExport(["StartReportExport"])
    msg_CancelReportExport(["CancelReportExport"])
    msg_PollReportExport{{"PollReportExport"}}
    msg_ReportExportDeadline{{"ReportExportDeadline"}}
    msg_ReportExportReady(["ReportExportReady"])
    msg_ReportExportAlreadyClosed(["ReportExportAlreadyClosed"])
    msg_ReportExportAbandoned(["ReportExportAbandoned"])
    subgraph saga_ReportExport["ReportExport"]
        Start_StartReportExport["Start(StartReportExport)"]
        Handle_CancelReportExport["Handle(CancelReportExport)"]
        NotFound_CancelReportExport["NotFound(CancelReportExport)"]
        Handle_PollReportExport["Handle(PollReportExport)"]
        Handle_ReportExportDeadline["Handle(ReportExportDeadline)"]
        Handle_ReportExportReady["Handle(ReportExportReady)"]
    end
    runtime["more messages, decided at run time"]
    msg_StartReportExport --> Start_StartReportExport
    Start_StartReportExport -.->|"schedules"| msg_PollReportExport
    Start_StartReportExport -.->|"schedules"| msg_ReportExportDeadline
    msg_CancelReportExport --> Handle_CancelReportExport
    msg_CancelReportExport -.->|"no saga, or completed"| NotFound_CancelReportExport
    NotFound_CancelReportExport --> msg_ReportExportAlreadyClosed
    msg_PollReportExport --> Handle_PollReportExport
    Handle_PollReportExport -.->|"schedules"| msg_PollReportExport
    msg_ReportExportDeadline --> Handle_ReportExportDeadline
    Handle_ReportExportDeadline --> msg_ReportExportAbandoned
    msg_ReportExportReady --> Handle_ReportExportReady
    Handle_ReportExportReady -.-> runtime
    subgraph legend["Legend"]
        legend_text["Rounded: a message<br/>Hexagon: a message scheduled for later, such as a timeout<br/>Rectangle: a method of the saga<br/>Dashed: scheduled, a failure, or a message that finds no saga or a completed one<br/>A timeout that finds no saga, or a completed one, is dropped<br/>Messages a method sends through IMessageBus, rather than returns, are shown only when it declares them with [Sends] or [Schedules]"]
    end
    classDef message fill:#e8f1fb,stroke:#3b78c2,color:#10243e
    classDef timeout fill:#fff4dd,stroke:#c98a00,color:#3d2a00
    classDef event fill:#ffe2c6,stroke:#d9731a,color:#3d1f00
    classDef method fill:#f4f4f4,stroke:#6b6b6b,color:#1c1c1c
    classDef compensate fill:#fde8e8,stroke:#c53030,color:#3d0d0d
    classDef legend fill:#ffffff,stroke:#b0b0b0,color:#333333
    class msg_StartReportExport,msg_CancelReportExport,msg_ReportExportReady,msg_ReportExportAlreadyClosed,msg_ReportExportAbandoned message
    class msg_PollReportExport,msg_ReportExportDeadline timeout
    class Start_StartReportExport,Handle_CancelReportExport,NotFound_CancelReportExport,Handle_PollReportExport,Handle_ReportExportDeadline,Handle_ReportExportReady method
    class legend_text legend
```

What the diagram shows:

- **Rounded boxes** are messages, and **hexagons** are messages scheduled for later, such as a `TimeoutMessage`.
- **Rectangles**, inside the saga's box, are its methods. A message points at the method that handles it.
- A method points at what it **returns**: a solid arrow for a message it sends, a dashed "schedules" arrow for a
  timeout or a `ScheduledMessage<T>`. A return type such as `OutgoingMessages`, `IEnumerable<object>` or `object`
  only says that more is decided at run time.
- A **dashed "no saga, or completed" arrow** leads to `NotFound`, which handles a message that finds no saga, or one
  that has already completed. A timeout for a missing saga is dropped.
- A message the saga [drops when it is missing](#dropping-late-messages), through `[DiscardIfSagaMissing]`,
  `[SagaMissing(SagaMissingBehavior.Discard)]` or `opts.Policies.WhenSagaIsMissing(SagaMissingBehavior.Discard)`, has
  a dashed "no saga, or completed" arrow to a **"logged and dropped"** box instead. A message that starts the saga never
  gets one, since it can't find the saga missing, and neither does a message the saga has a `NotFound` method for.
  <!-- Jeremy to review -->
- A timeout that [replaces earlier ones](#replacing-earlier-timeouts), through `[ReplacesEarlierTimeouts]` or its own
  `TimeoutKey`, says **"replaces earlier ones"** under its name, and the legend adds that the superseded timeout is
  dropped. <!-- Jeremy to review -->
- A **`Compensate` method** hangs off the message whose failure it compensates, with a dashed "fails" arrow, and
  points at the undo messages it returns. See [Compensating Failed Steps](#compensating-failed-steps).
- For an [event-sourced saga](/guide/durability/event-sourced-sagas), the slanted boxes are the **events** each method
  appends to the saga's own stream.

Only what the methods' signatures say can be drawn. A message a handler sends through `IMessageBus` or
`IMessageContext`, rather than returning it, is in the method body, and Wolverine never reads a method body. Prefer
returning messages if you want them in the picture.

### Declaring what a method sends or schedules <Badge type="tip" text="7.0" />

When a method has to send or schedule through the bus, declare it with `[Sends]` or `[Schedules]` from
`Wolverine.Attributes`:

<!-- snippet: sample_declaring_sends_and_schedules -->
<a id='snippet-sample_declaring_sends_and_schedules'></a>
```cs
public class KitchenTicket : Saga
{
    public Guid Id { get; set; }

    public static KitchenTicket Start(OpenKitchenTicket command) => new() { Id = command.KitchenTicketId };

    // Sent through the bus rather than returned, so the signature can't say it
    [Sends(typeof(KitchenTicketCooked))]
    public async Task Handle(CookKitchenTicket command, IMessageBus bus)
        => await bus.PublishAsync(new KitchenTicketCooked(Id));

    [Schedules(typeof(KitchenTicketOverdue))]
    public async Task Handle(FireKitchenTicket command, IMessageBus bus)
        => await bus.ScheduleAsync(new KitchenTicketOverdue(Id), TimeSpan.FromMinutes(20));

    public void Handle(KitchenTicketOverdue overdue) => MarkCompleted();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/declaring_sends_and_schedules_6409.cs#L154-L174' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_declaring_sends_and_schedules' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`saga-flow` then draws a solid arrow from `Handle(CookKitchenTicket)` to `KitchenTicketCooked`, and a dashed
"schedules" arrow from `Handle(FireKitchenTicket)` to a `KitchenTicketOverdue` hexagon, exactly as if the methods had
returned them. Without a declaration the message isn't drawn, and the legend says that messages sent through
`IMessageBus` are shown only when they're declared.

Both attributes are purely diagnostic, like [`[Emits]`](/guide/command-line#naming-the-events-a-signature-cannot-carry). Dispatch and code
generation never read them, so a wrong or stale declaration only makes a diagram disagree with the code. They go on any
handler, saga or actor method, or on the handler type when every method of it sends the same messages. They're
additive to what the signature already says, and they accumulate when repeated. The same declarations reach:

- `SagaMethodDescriptor.Messages` and `SagaMethodDescriptor.Scheduled`, so CritterWatch's saga view draws them too.
- The derived Event Model (`describe-event-model`). A declared message is one of the slice's published messages, and
  the slice that handles a scheduled one is recorded as "scheduled by" the declaring slice, just like a returned
  `ScheduledMessage<T>`. It doesn't make its handler an `Automation`: from 7.2 a pattern is only ever declared, with
  `[SlicePattern]` or in the Event Model (see [How a slice's pattern is decided](/guide/command-line#how-a-slice-s-pattern-is-decided)).
<!-- Jeremy to review -->

### Actors and their reminders <Badge type="tip" text="7.0" />

An [actor](/guide/durability/actors) is drawn like any other saga, and its recurring reminders declared with
`[ActorReminder]` on the actor type are drawn too. Each one is a **hexagon** for the reminder's message, with the
reminder's name and how often it repeats under the message name. A dashed **"schedules"** arrow runs to it from each
method that starts the actor, because every actor gets its declared reminders when it's created. For the `DeviceActor`
in the [actors guide](/guide/durability/actors#reminders), with
`[ActorReminder("health-check", typeof(CheckDeviceHealth), IntervalSeconds = 60)]`, that part of the diagram is:

```mermaid
flowchart TD
    msg_RegisterDevice(["RegisterDevice"])
    msg_CheckDeviceHealth{{"CheckDeviceHealth<br/>reminder health-check, every minute"}}
    subgraph saga_DeviceActor["DeviceActor"]
        Start_RegisterDevice["Start(RegisterDevice)"]
        Handle_CheckDeviceHealth["Handle(CheckDeviceHealth)"]
    end
    msg_RegisterDevice --> Start_RegisterDevice
    msg_CheckDeviceHealth --> Handle_CheckDeviceHealth
    Start_RegisterDevice -.->|"schedules"| msg_CheckDeviceHealth
```

A reminder on a cron schedule says `cron` and its expression instead of `every`.

A reminder a handler schedules with `ScheduleReminder()`, like `DeviceActor`'s "went-quiet" reminder, is set inside the
method body. Declare it with `[Schedules]`, using the same reminder name:

```cs
[Schedules(typeof(DeviceWentQuiet), Reminder = "went-quiet")]
public void Handle(DeviceReading reading)
```

The method then gets a dashed "schedules" arrow to a `DeviceWentQuiet` hexagon labelled `reminder went-quiet`, and the
reminder is listed in `SagaMethodDescriptor.Reminders`. A reminder delivers its message to the actor itself, so the
host refuses to start when an actor declares a reminder whose message the actor doesn't handle, or names more than one
message for one reminder, just as it checks `[ActorReminder]`. Without a declaration the reminder isn't drawn, and for
an actor the legend says reminders are shown only when they're declared.
<!-- Jeremy to review -->

The diagram is built from the same `SagaDescriptor` metadata that CritterWatch draws its saga view from, so the two
pictures agree. Each `SagaMessageRole` lists the saga's `Methods` with what each returns, and `SagaDescriptor`
carries `IsEventSourced` and the `Compensations`.

## Lightweight Saga Storage <Badge type="tip" text="3.0" />

The Wolverine integration with either Sql Server or PostgreSQL comes with a lightweight saga storage mechanism
where Wolverine will happily stand up a database table per `Saga` type in your configured envelope storage database and
merely store the saga state as serialized JSON (System.Text.Json is used for serialization in all cases). There's 
a handful of things to know about this:

* The automatic migration of lightweight saga tables can be disabled by the [AutoBuildMessageStorageOnStartup](/guide/durability/managing.html#disable-automatic-storage-migration)
  flag
* The lightweight saga storage supports optimistic concurrency by default and will throw a `SagaConcurrencyException` in
  the case of a `Saga` being modified by another `Saga` command while the current command is being processed
* The lightweight saga storage is supported by the [PostgreSQL](/guide/durability/postgresql.html), [Sql Server](/guide/durability/sqlserver.html), [MySQL](/guide/durability/mysql.html), [SQLite](/guide/durability/sqlite.html), and [Oracle](/guide/durability/oracle.html) integrations
* If the Marten integration is active, Marten will take precedence for the `Saga` storage for each type
* If the EF Core integration is active, the EF Core `DbContext` backed `Saga` persistence will take precedence *if* Wolverine
  can find a `DbContext` that has a mapping for that `Saga` type
* Wolverine's default table naming convention is just "{Saga class name}_saga"
* A saga is stored by its id, so saving one whose id is missing or the default value of its <!-- Jeremy to review -->
  type (`Guid.Empty`, `0`, an empty string) fails with a
  [LightweightSagaStorageException](/errors/lightweight-saga-storage-exception) <Badge type="tip" text="7.0" /> on
  PostgreSQL, SQL Server, MySQL, Oracle and SQLite. It's still an `ArgumentOutOfRangeException`, as that error always was
* <Badge type="tip" text="7.5" /> When a saga or an actor handles a message from a durable inbox in the same database, <!-- Jeremy to review -->
  the saga's state and the "handled" mark on the message's inbox row are saved in the same transaction, so the message is
  marked as handled exactly when the state is saved. Before 7.5 the mark was a separate write after the commit. On
  PostgreSQL and SQL Server the state and the mark go to the database in one batch. A stale saga is still refused with a
  `SagaConcurrencyException`, and then neither the state nor the mark is saved

To either control the saga table names or to ensure that the lightweight tables are part of Wolverine's offline database migration
capabilities, you can manually register saga types at configuration time:

<!-- snippet: sample_manually_adding_saga_types -->
<a id='snippet-sample_manually_adding_saga_types'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.AddSagaType<RedSaga>("red");
        opts.AddSagaType(typeof(BlueSaga),"blue");
        
        
        opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "color_sagas");
        opts.Services.AddResourceSetupOnStartup();
    }).StartAsync(cancellationToken: TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/SqlServerTests/Sagas/configuring_saga_table_storage.cs#L22-L34' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_manually_adding_saga_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Note that this manual registration is not necessary at development time or if you're content to just let Wolverine
handle database migrations at runtime.

### SQL Server String Identity and nvarchar

By default, Wolverine's lightweight saga storage uses Weasel's inferred column type for the saga identity column.
For `string` identities on SQL Server, this results in a `varchar(100)` primary key column. However, ADO.NET's
`SqlClient` binds .NET `string` parameters as `nvarchar` (unicode) by default. This mismatch between a `varchar`
column and `nvarchar` query parameters forces SQL Server to perform implicit conversions, which prevents index
seeks and can cause significant performance degradation.

To fix this, you can opt in to an `nvarchar(100)` identity column when registering a saga type:

```cs
opts.AddSagaType<MySaga>(useNVarCharForStringId: true);

// or with a custom table name
opts.AddSagaType<MySaga>("my_saga_table", useNVarCharForStringId: true);
```

This only affects string-identified sagas using Wolverine's lightweight SQL Server saga storage. It has no effect
on Guid/int/long identities, and does not apply to Marten, EF Core, or PostgreSQL saga persistence.

::: warning
Enabling this option on an existing database will trigger a schema migration from `varchar(100)` to `nvarchar(100)`
on the saga table's primary key column.
:::

## Overriding Logging

We recently had a question about how to turn down logging levels for `Saga` message processing when the log
output was getting too verbose. `Saga` types are officially message handlers to the Wolverine internals, so you can 
still use the `public static void Configure(HandlerChain)` mechanism for one off configurations to every message handler
method on the `Saga` like this:

<!-- snippet: sample_overriding_logging_on_saga -->
<a id='snippet-sample_overriding_logging_on_saga'></a>
```cs
public class RevisionedSaga : Wolverine.Saga
{
    // This works just the same as on any other message handler
    // type
    public static void Configure(HandlerChain chain)
    {
        chain.ProcessingLogLevel = LogLevel.None;
        chain.SuccessLogLevel = LogLevel.None;
    }
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Saga/RevisionedSaga.cs#L82-L93' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_overriding_logging_on_saga' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or if you wanted to just do it globally, something like this approach:

<!-- snippet: sample_turn_down_logging_for_sagas -->
<a id='snippet-sample_turn_down_logging_for_sagas'></a>
```cs
public class TurnDownLoggingOnSagas : IChainPolicy
{
    public void Apply(IReadOnlyList<IChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var sagaChain in chains.OfType<SagaChain>())
        {
            sagaChain.ProcessingLogLevel = LogLevel.None;
            sagaChain.SuccessLogLevel = LogLevel.None;
        }
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/SagaChainPolicies.cs#L26-L39' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_turn_down_logging_for_sagas' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

and register that policy something like this:

<!-- snippet: sample_configuring_chain_policy_on_sagas -->
<a id='snippet-sample_configuring_chain_policy_on_sagas'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Policies.Add<TurnDownLoggingOnSagas>();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/SagaChainPolicies.cs#L15-L22' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_chain_policy_on_sagas' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Multiple Sagas Handling the Same Message Type

There are valid architectural reasons to have multiple, independent saga workflows react to the same event -- for example, an `OrderPlaced` event might start both a `ShippingSaga` and a `BillingSaga`. Wolverine supports this with no configuration.

Wolverine creates an independent handler chain for each saga type, routed to its own local queue. Each saga independently manages its own lifecycle -- loading, creating, updating, and deleting state -- without interfering with the other. A saga and a plain handler class for the same message are separate chains as well.

::: info
Before Wolverine 7.0, several saga types for one message type threw an `InvalidSagaException` at startup unless you set
`MultipleHandlerBehavior.Separated`. 7.0 removed that setting and always behaves this way.
:::

Here is an example with two sagas that both start from an `OrderPlaced` message but complete independently:

```cs
// Shared message that both sagas react to
public record OrderPlaced(Guid OrderPlacedId, string ProductName);

// Messages specific to each saga
public record OrderShipped(Guid ShippingSagaId);
public record PaymentReceived(Guid BillingSagaId);

public class ShippingSaga : Saga
{
    public Guid Id { get; set; }
    public string ProductName { get; set; } = string.Empty;

    public static ShippingSaga Start(OrderPlaced message)
    {
        return new ShippingSaga
        {
            Id = message.OrderPlacedId,
            ProductName = message.ProductName
        };
    }

    public void Handle(OrderShipped message)
    {
        MarkCompleted();
    }
}

public class BillingSaga : Saga
{
    public Guid Id { get; set; }
    public string ProductName { get; set; } = string.Empty;

    public static BillingSaga Start(OrderPlaced message)
    {
        return new BillingSaga
        {
            Id = message.OrderPlacedId,
            ProductName = message.ProductName
        };
    }

    public void Handle(PaymentReceived message)
    {
        MarkCompleted();
    }
}
```

When an `OrderPlaced` message is published, both sagas will be started independently. Completing one saga (e.g., by sending `OrderShipped`) does not affect the other.

::: warning
Publish (via `SendAsync` or `PublishAsync`) a message that several sagas react to, so each saga handles it on its own queue. `InvokeAsync(message)` runs every saga's chain inline, one after another, each in its own transaction; the first failure stops the run and throws `HandlerInvocationException`, and the sagas that already ran are not rolled back.
:::

## Resequencer Saga

Wolverine supports the [Resequencer](https://www.enterpriseintegrationpatterns.com/patterns/messaging/Resequencer.html) pattern
out of the box through the `ResequencerSaga<T>` base class. This is useful when you need to process messages in a specific order,
but they may arrive out of sequence.

Messages must implement the `SequencedMessage` interface:

```cs
public interface SequencedMessage
{
    int? Order { get; }
}
```

Then subclass `ResequencerSaga<T>` instead of `Saga`:

```cs
public record StartMyWorkflow(Guid Id);

public record MySequencedCommand(Guid SagaId, int? Order) : SequencedMessage;

public class MyWorkflowSaga : ResequencerSaga<MySequencedCommand>
{
    public Guid Id { get; set; }

    public static MyWorkflowSaga Start(StartMyWorkflow cmd)
    {
        return new MyWorkflowSaga { Id = cmd.Id };
    }

    public void Handle(MySequencedCommand cmd)
    {
        // This will only be called when messages arrive in the correct order,
        // or when out-of-order messages are replayed after gaps are filled
    }
}
```

### How It Works

Wolverine generates a `ShouldProceed()` guard around your `Handle`/`Orchestrate` methods:

- If `Order` is `null` or `0`, the message bypasses the guard and is handled immediately
- If `Order` equals `LastSequence + 1` (the next expected sequence), the handler executes normally and `LastSequence` advances
- If `Order` is greater than `LastSequence + 1` (a gap exists), the message is added to the `Pending` list and the handler is **not** called
- When a gap-filling message arrives, any consecutive pending messages are automatically re-published to be handled in order

The saga state is **always** persisted regardless of whether the handler was called, because the `Pending` list and `LastSequence` may have changed.

### Key Properties

| Property | Description |
|----------|-------------|
| `LastSequence` | The highest sequence number that has been processed in order |
| `Pending` | Messages received out of order, waiting for earlier messages to arrive |

### Concurrency Considerations

When using `ResequencerSaga`, we recommend also using [Partitioned Sequential Messaging](/guide/messaging/partitioning) to manage potential concurrency conflicts. When `UseInferredMessageGrouping()` is enabled, Wolverine automatically detects `SequencedMessage` types and uses the `Order` property as the group id for partitioning. Messages with `null` order values receive a random group id so they are distributed independently.

```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.MessagePartitioning
            // Automatically infers grouping from saga identity AND
            // SequencedMessage.Order for resequencer sagas
            .UseInferredMessageGrouping();
    }).StartAsync();
```

## Scatter-Gather Pattern

::: tip
For a detailed walkthrough of a real-world multi-step saga workflow with fan-out and result collection, see the blog post
[Multi Step Workflows with the Critter Stack](https://jeremydmiller.com/2024/10/01/multi-step-workflows-with-the-critter-stack/).
:::

The [Scatter-Gather](https://www.enterpriseintegrationpatterns.com/patterns/messaging/BroadcastAggregate.html) pattern
(sometimes called "fan-out/fan-in") is a common messaging pattern where you:

1. **Scatter**: Fan out requests to multiple services or handlers in parallel
2. **Gather**: Collect the responses and aggregate them into a final result
3. **Complete**: When all responses have arrived (or a timeout fires), emit the aggregated result

In frameworks like Apache Camel or MuleSoft, scatter-gather is a first-class routing pattern with
dedicated DSL support. In Wolverine, you implement it naturally as a **saga** -- the saga state tracks
which responses have arrived, and the saga completes when all expected responses are collected.

### Example: Price Comparison

Consider a price comparison service that fans out quote requests to multiple suppliers and aggregates
the results:

```cs
// Messages
public record RequestQuotes(Guid QuoteId, string ProductName, string[] Suppliers);

public record RequestSupplierQuote(Guid QuoteId, string Supplier, string ProductName);

public record SupplierQuoteResponse(Guid QuoteId, string Supplier, decimal Price);

public record QuoteTimeout(Guid QuoteId) : TimeoutMessage(30.Seconds());

public record AllQuotesCollected(Guid QuoteId, Dictionary<string, decimal> Quotes);
```

```cs
public class QuoteCollection : Saga
{
    public Guid Id { get; set; }
    public string ProductName { get; set; } = "";
    public int ExpectedResponses { get; set; }
    public Dictionary<string, decimal> CollectedQuotes { get; set; } = new();

    // Scatter: start the saga and fan out requests to each supplier
    public static (QuoteCollection, OutgoingMessages) Start(RequestQuotes request)
    {
        var saga = new QuoteCollection
        {
            Id = request.QuoteId,
            ProductName = request.ProductName,
            ExpectedResponses = request.Suppliers.Length
        };

        var messages = new OutgoingMessages();
        foreach (var supplier in request.Suppliers)
        {
            messages.Add(new RequestSupplierQuote(
                request.QuoteId, supplier, request.ProductName));
        }

        // Schedule a timeout in case some suppliers never respond
        messages.Add(new QuoteTimeout(request.QuoteId));

        return (saga, messages);
    }

    // Gather: collect each supplier response
    public AllQuotesCollected? Handle(SupplierQuoteResponse response)
    {
        CollectedQuotes[response.Supplier] = response.Price;

        // Check if all responses have arrived
        if (CollectedQuotes.Count >= ExpectedResponses)
        {
            MarkCompleted();
            return new AllQuotesCollected(Id, CollectedQuotes);
        }

        // Still waiting for more responses
        return null;
    }

    // Timeout: emit whatever we have and complete the saga
    public AllQuotesCollected Handle(QuoteTimeout timeout)
    {
        MarkCompleted();
        return new AllQuotesCollected(Id, CollectedQuotes);
    }
}
```

The key points in this pattern:

- **`Start()` returns `OutgoingMessages`** to fan out individual requests to each supplier. Each
  `RequestSupplierQuote` message will be handled independently -- possibly by different services
  or by different instances of the same service.
- **`Handle(SupplierQuoteResponse)` collects results** into the saga state. When all expected
  responses arrive, the saga emits the aggregated `AllQuotesCollected` message and marks itself
  complete.
- **`Handle(QuoteTimeout)` provides a safety net** -- if some suppliers are slow or unresponsive,
  the timeout fires and the saga completes with whatever quotes it has collected. The `TimeoutMessage`
  base class schedules the message for future delivery automatically.
- **Returning `null`** from a handler method means "no cascading message" -- the saga state is still
  persisted, but no downstream work is triggered.

### Variations

**Fire-and-forget scatter** -- If you don't need to collect responses (e.g., sending notifications
to multiple channels), the saga can simply fan out messages in `Start()` and immediately
`MarkCompleted()`:

```cs
public static (NotificationSaga, OutgoingMessages) Start(
    SendNotifications request)
{
    var saga = new NotificationSaga { Id = request.Id };
    saga.MarkCompleted();

    var messages = new OutgoingMessages();
    messages.Add(new SendEmail(request.Id, request.Message));
    messages.Add(new SendSms(request.Id, request.Message));
    messages.Add(new SendPushNotification(request.Id, request.Message));

    return (saga, messages);
}
```

**Partial results** -- If you want to emit intermediate results as responses arrive, return a
cascading message from each `Handle()` call:

```cs
public QuoteUpdated Handle(SupplierQuoteResponse response)
{
    CollectedQuotes[response.Supplier] = response.Price;

    if (CollectedQuotes.Count >= ExpectedResponses)
    {
        MarkCompleted();
    }

    // Emit an update after every response
    return new QuoteUpdated(Id, CollectedQuotes);
}
```

## Saga Concurrency

::: warning
Concurrency is the most common source of subtle bugs in saga implementations. If two messages for the
same saga instance are processed simultaneously, they can overwrite each other's state changes. Take
time to understand the strategies below and choose the right one for your workload.
:::

When multiple messages targeting the same saga arrive at the same time -- which is especially common
in the scatter-gather pattern where multiple responses arrive in quick succession -- you need a
strategy to prevent lost updates. Wolverine provides several approaches, and you can combine them.

For a deeper discussion of concurrency strategies in Wolverine, see the
[Dealing with Concurrency](/tutorials/concurrency) tutorial.

<!-- Jeremy to review -->
For a saga that hears back from a lot of parallel work at once, an [actor](/guide/durability/actors) or partitioned
replies are a better fit than optimistic concurrency retries. See [Fan-Out, Fan-In and Sizing](/guide/durability/saga-fan-in).

### One message at a time per saga <Badge type="tip" text="7.1" />

There is no per-saga "sequential" switch, because two existing features already process one saga's messages one at a
time, which is what a fan-in needs:

- **Make the saga an actor.** Derive from `Actor` instead of `Saga` (`Actor : Saga`, so everything on this page still
  applies). Wolverine runs each actor on one node, in a mailbox of its own, and handles every message it receives one
  at a time, including replies and `Fault<T>`, with no partitioning setup in `Program.cs`. See
  [Actors](/guide/durability/actors) and [Make the saga an actor](/guide/durability/saga-fan-in#make-the-saga-an-actor).
- **Partition the saga's messages by saga id.** `UseInferredMessageGrouping()` groups a message by its saga identity
  (or by the saga-id envelope header for a reply that has none). Add
  [global partitioning](/guide/messaging/partitioning#global-partitioning) (`GlobalPartitioned(...)`) so that, across a
  cluster, every message for one saga is handled by one node, one at a time. See
  [Partition the replies by saga id](/guide/durability/saga-fan-in#partition-the-replies-by-saga-id).

[Which one?](/guide/durability/saga-fan-in#which-one) compares the two.

### Optimistic Concurrency with Revisioning

Every saga storage option Wolverine ships can catch a saga that was modified by another handler between load and
save, but how you turn that on depends on the storage:

* **Marten, Polecat and Fisher** check it when you implement the `IRevisioned` interface on your saga class, as shown
  below
* **EF Core** checks it when you map the saga's `Version` property as a concurrency token, like
  `modelBuilder.Entity<QuoteCollection>().Property(x => x.Version).IsConcurrencyToken()`. Wolverine bumps `Version`
  for you whenever the saga changed
* The [lightweight saga tables](#lightweight-saga-storage) (PostgreSQL, SQL Server, MySQL, Oracle and SQLite),
  CosmosDB and RavenDB always check it, with nothing to configure

Either way, a conflict throws a `ConcurrencyException` (a `SagaConcurrencyException` is one too). With Marten,
Polecat or Fisher, it looks like this:

```cs
public class QuoteCollection : Saga, IRevisioned
{
    public Guid Id { get; set; }

    // ... handlers as before
}
```

`IRevisioned.Version` is `Saga.Version`, so there is nothing to declare. Don't declare a `Version` of your own on a
saga: it would hide `Saga.Version`, the revision the check reads, so Wolverine refuses a saga type that does at startup
with an [InvalidSagaException](/errors/invalid-saga-exception).

Pair this with a retry policy on the handler chain to automatically retry on conflict:

```cs
public static void Configure(HandlerChain chain)
{
    chain.OnException<ConcurrencyException>()
        .RetryWithCooldown(100.Milliseconds(), 250.Milliseconds());
}
```

This approach works well when conflicts are **infrequent** -- each retry re-loads the saga state and
re-applies the handler, so the second attempt will see the first handler's changes.

### Partitioned Sequential Messaging

For sagas that receive a high volume of messages per instance (like the scatter-gather pattern with
many suppliers), optimistic concurrency retries can become expensive. A better approach is to ensure
that messages for the same saga instance are processed **sequentially** using
[Partitioned Sequential Messaging](/guide/messaging/partitioning):

```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.MessagePartitioning
            .UseInferredMessageGrouping();
    }).StartAsync();
```

When `UseInferredMessageGrouping()` is enabled, Wolverine automatically detects saga identity
properties on messages and uses them as the partition key. All messages with the same saga ID are
routed to the same local queue partition, guaranteeing they are processed one at a time. This
eliminates concurrency conflicts entirely for saga messages, at the cost of limiting parallelism
per saga instance.

Starting with Wolverine 7.0, a message a saga handles that has no saga identity member of its own -- a reply from
another handler, or a `Fault<T>` -- is grouped by the saga-id envelope header instead, so it lands in the same
partition as the rest of its saga's messages.

::: tip
Partitioned sequential messaging is the recommended default strategy for sagas that use the
scatter-gather pattern. It provides the strongest correctness guarantees with the least complexity.
:::

### Combining Strategies

In practice, you may want both:

- **Partitioned messaging** for the local processing of saga messages within a single application
  node, ensuring no two handlers for the same saga run concurrently on the same node
- **Optimistic concurrency** as a safety net in multi-node deployments, where messages could
  occasionally be processed on different nodes targeting the same saga

```cs
public class QuoteCollection : Saga, IRevisioned
{
    public Guid Id { get; set; }

    // Optimistic concurrency retry as a safety net
    public static void Configure(HandlerChain chain)
    {
        chain.OnException<ConcurrencyException>()
            .RetryWithCooldown(100.Milliseconds(), 250.Milliseconds());
    }

    // ... handlers
}
```

```cs
// Plus partitioned messaging for local ordering
opts.MessagePartitioning.UseInferredMessageGrouping();
```

## Testing Sagas

::: tip
Wolverine's [TrackedSession](/guide/testing) support already provides everything you need for saga testing. Unlike NServiceBus (which has a dedicated `SagaScenarioTestingLibrary` with virtual storage) or Rebus (which has `SagaFixture`), Wolverine takes the approach that sagas are just message handlers with persisted state -- so the same `TrackedSession` tools you use for all Wolverine integration testing work for sagas too.
:::

### Setting Up a Saga Test

The simplest way to test a saga is to spin up an `IHost` with your saga type registered, then use `InvokeMessageAndWaitAsync()` or `SendMessageAndWaitAsync()` to drive the saga through its states. The tracked session will wait for all cascading messages to complete before returning control to your test.

```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Register your saga and any related handler types
        opts.Discovery.DisableConventionalDiscovery()
            .IncludeType(typeof(Order));
    }).StartAsync();
```

::: tip
For production applications with a real persistence backend, use `RunWolverineInSoloMode()` and `DisableAllExternalWolverineTransports()` for faster test startup, just as described in the [integration testing guide](/guide/http/integration-testing).
:::

### Testing State Transitions

To verify a saga moves through states correctly, send the starting message, then send subsequent messages and load the saga state to check properties:

```cs
[Fact]
public async Task saga_state_is_updated_across_messages()
{
    var sagaId = Guid.NewGuid();

    // Start the saga
    await host.InvokeMessageAndWaitAsync(
        new StartOrder(sagaId.ToString()));

    // Send a follow-up message
    await host.SendMessageAndWaitAsync(
        new CompleteOrder(sagaId.ToString()));
}
```

When using the in-memory saga persistence (the default with no persistence configured), you can load saga state directly:

```cs
var persistor = host.Services
    .GetRequiredService<InMemorySagaPersistor>();
var state = persistor.Load<Order>(sagaId);

// Saga was completed and deleted
state.ShouldBeNull();
```

With Marten, use the document session:

```cs
using var session = host.Services
    .GetRequiredService<IDocumentStore>()
    .LightweightSession();
var state = await session.LoadAsync<Order>(sagaId);
```

### Testing Saga Completion

When a saga calls `MarkCompleted()`, Wolverine deletes the saga state after the handler finishes. To verify a saga has completed, load its state and assert it's null:

```cs
[Fact]
public async Task saga_is_deleted_after_completion()
{
    var id = Guid.NewGuid();

    // Start the saga
    await host.InvokeMessageAndWaitAsync(new StartOrder(id.ToString()));

    // Complete it
    await host.InvokeMessageAndWaitAsync(new CompleteOrder(id.ToString()));

    // Verify the saga state has been deleted
    var persistor = host.Services
        .GetRequiredService<InMemorySagaPersistor>();
    persistor.Load<Order>(id).ShouldBeNull();
}
```

### Testing Cascading Messages from Sagas

Saga handlers frequently return cascading messages -- either as return values or through tuple returns. The `ITrackedSession` returned from `InvokeMessageAndWaitAsync()` and `SendMessageAndWaitAsync()` lets you inspect every message that was sent or executed during the test:

```cs
[Fact]
public async Task cascading_messages_carry_the_saga_id()
{
    var id = Guid.NewGuid();

    // Start the saga
    await host.InvokeMessageAndWaitAsync(new StartCascadingTest(id));

    // Trigger a handler that returns a cascading message
    var tracked = await host.SendMessageAndWaitAsync(
        new TriggerCascade(id));

    // Verify the cascaded message was executed
    var cascadedEnvelopes = tracked.Executed.Envelopes()
        .Where(x => x.Message is CascadedMessage)
        .ToArray();

    cascadedEnvelopes.ShouldNotBeEmpty();

    // Verify the saga ID was propagated to cascaded messages
    foreach (var envelope in cascadedEnvelopes)
    {
        envelope.SagaId.ShouldBe(id.ToString());
    }
}
```

This is particularly useful for verifying that cascading messages from a saga carry the correct `SagaId` in the envelope, which is how Wolverine routes follow-up messages back to the correct saga instance.

### Testing Timeouts and Scheduled Messages

Wolverine sagas support timeout messages via the `TimeoutMessage` base class. When a saga's `Start()` method returns a `TimeoutMessage`, Wolverine schedules it for future delivery. In tests, you can verify the timeout was scheduled and even play it back immediately:

```cs
// Recall the Order saga Start method returns both the saga
// and a scheduled OrderTimeout message:
//
// public static (Order, OrderTimeout) Start(StartOrder order)
// {
//     return (new Order { Id = order.OrderId },
//             new OrderTimeout(order.OrderId));
// }

[Fact]
public async Task timeout_message_is_scheduled_on_start()
{
    var tracked = await host
        .InvokeMessageAndWaitAsync(new StartOrder("order-1"));

    // Verify the timeout was scheduled
    tracked.Scheduled
        .MessagesOf<OrderTimeout>()
        .ShouldNotBeEmpty();
}

[Fact]
public async Task play_back_scheduled_timeout()
{
    var tracked = await host
        .InvokeMessageAndWaitAsync(new StartOrder("order-1"));

    // Fast-forward: immediately execute any scheduled messages
    await tracked.PlayScheduledMessagesAsync(
        TimeSpan.FromSeconds(10));

    // After timeout, the saga should be completed and deleted
    var persistor = host.Services
        .GetRequiredService<InMemorySagaPersistor>();
    persistor.Load<Order>("order-1").ShouldBeNull();
}
```

The `PlayScheduledMessagesAsync()` method on `ITrackedSession` is the key here -- it lets you "fast forward" scheduled messages in tests without waiting for real time to pass.

When a saga schedules more than one timeout, such as a recurring poll under an overall deadline, play them as time
passes instead of all at once: `PlayScheduledMessagesAsync(advanceBy: 1.Hours())` plays only what comes due within the
hour, in due order, and keeps a virtual clock the saga can read through `TimeProvider`. See
[Letting time pass](/guide/testing#letting-time-pass).

### Testing the NotFound Path

Wolverine sagas support a static `NotFound()` method that handles messages when no matching saga state exists. This is a common pattern for handling race conditions or out-of-order message delivery:

```cs
// On the Order saga:
// public static void NotFound(CompleteOrder complete, ILogger<Order> logger)
// {
//     logger.LogInformation("Order {Id} not found", complete.Id);
// }

[Fact]
public async Task not_found_handler_is_invoked_for_missing_saga()
{
    // Send a message for a saga that doesn't exist
    await host.InvokeMessageAndWaitAsync(
        new CompleteOrder("nonexistent-order"));

    // No exception thrown — the NotFound handler was invoked
}
```

### Advanced: TrackActivity() for Saga Tests

For more complex saga testing scenarios, use the fluent `TrackActivity()` API. This is especially useful when you need to:

- Track activity across multiple hosts (e.g., testing sagas that publish messages to external transports)
- Ignore specific background message types that interfere with tracking
- Override timeouts for long-running saga tests
- Coordinate with Marten async projections

```cs
var tracked = await host.TrackActivity()
    .Timeout(TimeSpan.FromSeconds(30))
    .DoNotAssertOnExceptionsDetected()
    .ExecuteAndWaitAsync(async context =>
    {
        await context.SendAsync(new StartOrder("order-1"));
    });

// Inspect all message activity
var allMessages = tracked.Sent.AllMessages().ToArray();
```

### How This Compares to Other Frameworks

| Feature | NServiceBus | Rebus | Wolverine |
|---------|-------------|-------|-----------|
| **Testing API** | `SagaScenarioTestingLibrary` with virtual storage | `SagaFixture<T>` with in-memory storage | `TrackedSession` + real or in-memory persistence |
| **Virtual time** | Built-in time advancement | Manual timeout delivery | `PlayScheduledMessagesAsync(advanceBy:)` on `ITrackedSession` |
| **Message assertions** | Saga-specific assert methods | `fixture.AssertSagaData()` | `tracked.Sent.SingleMessage<T>()`, `tracked.Executed.MessagesOf<T>()` |
| **State inspection** | Via virtual saga storage | Via `SagaFixture.Data` | Load state directly from persistence (in-memory, Marten, EF Core, etc.) |
| **External messages** | Separate test transport | Separate fake transport | `DisableAllExternalWolverineTransports()` + `tracked.Sent` inspection |

The key difference is that Wolverine doesn't require a separate saga-specific testing library. Since sagas are just message handlers with persisted state, the same `TrackedSession` tooling that tests any Wolverine handler works identically for sagas -- including full visibility into cascading messages, scheduled messages, and saga ID propagation.
