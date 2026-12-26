# Aggregate Handlers and Event Sourcing

::: info NEW in 6.26
`[WriteAggregate]`, `[ReadAggregate]` and `[AggregateHandler]` now inherit from the
persistence-strategy-agnostic `[WriteModel]`, `[ReadModel]` and `[DeciderFunction]` attributes in
Wolverine core, which work identically against Polecat or any other event store integration. As of 6.27
`[BoundaryModel]` likewise inherits from `[DcbModel]`. Everything on this page still applies
unchanged. See [Event Sourced Models](/guide/handlers/persistence.html#event-sourced-models) for the
agnostic spelling, which is the one to prefer in new code.
:::

::: tip
For unit testing one of these handlers without a database, see
[Unit Testing Aggregate Handlers](/guide/durability/unit-testing-aggregate-handlers).
:::

::: tip
Only use the "aggregate handler workflow" if you are wanting to potentially write new events to an existing event stream. If all you
need in a message handler or HTTP endpoint is a read-only copy of an event streamed aggregate from Polecat, use the `[ReadAggregate]` attribute
instead that has a little bit lighter weight runtime within Polecat.
:::

::: info Batched loads <Badge type="tip" text="7.0" />
<!-- Jeremy to review -->
If a message handler or HTTP endpoint makes more than one batchable read, Wolverine loads them in one batched query on
Polecat, as it does on Marten. The aggregate loads on this page (by stream id or natural key, with a version or
exclusively), `[ReadAggregate]`, and `[StreamState]` / `[StreamEvents]` join the batch alongside `[Entity]` and `[All]`
reads. A lone aggregate load stays a plain fetch. See [Batched Reads](/guide/handlers/persistence#batched-reads).
:::

The Wolverine + Polecat combination is optimized for efficient and productive development using a [CQRS architecture style](https://martinfowler.com/bliki/CQRS.html) with Polecat's event sourcing support.
Specifically, let's dive into the responsibilities of a typical command handler in a CQRS with event sourcing architecture:

1. Fetch any current state of the system that's necessary to evaluate or validate the incoming event
2. *Decide* what events should be emitted and captured in response to an incoming event
3. Manage concurrent access to system state
4. Safely commit the new events
5. Selectively publish some of the events based on system needs to other parts of your system or even external systems
6. Instrument all of the above

And then lastly, you're going to want some resiliency and selective retry capabilities for concurrent access violations or just normal infrastructure hiccups.

Let's jump right into an example order management system. I'm going to model the order workflow with this aggregate model:

```cs
public class Item
{
    public string Name { get; set; }
    public bool Ready { get; set; }
}

public class Order
{
    public Order(OrderCreated created)
    {
        foreach (var item in created.Items) Items[item.Name] = item;
    }

    // This would be the stream id
    public Guid Id { get; set; }

    // This is important, by convention this would
    // be the version
    public int Version { get; set; }

    public DateTimeOffset? Shipped { get; private set; }

    public Dictionary<string, Item> Items { get; set; } = new();

    // These methods are used by Polecat to update the aggregate
    // from the raw events
    public void Apply(IEvent<OrderShipped> shipped)
    {
        Shipped = shipped.Timestamp;
    }

    public void Apply(ItemReady ready)
    {
        Items[ready.Name].Ready = true;
    }

    public bool IsReadyToShip()
    {
        return Shipped == null && Items.Values.All(x => x.Ready);
    }
}
```

At a minimum, we're going to want a command handler for this command message that marks an order item as ready to ship:

```cs
// OrderId refers to the identity of the Order aggregate
public record MarkItemReady(Guid OrderId, string ItemName, int Version);
```

Wolverine supports the [Decider](https://thinkbeforecoding.com/post/2021/12/17/functional-event-sourcing-decider)
pattern with Polecat using the `[AggregateHandler]` middleware.
Using that middleware, we get this slim code:

```cs
[AggregateHandler]
public static IEnumerable<object> Handle(MarkItemReady command, Order order)
{
    if (order.Items.TryGetValue(command.ItemName, out var item))
    {
        item.Ready = true;

        // Mark that the this item is ready
        yield return new ItemReady(command.ItemName);
    }
    else
    {
        throw new InvalidOperationException($"Item {command.ItemName} does not exist in this order");
    }

    // If the order is ready to ship, also emit an OrderReady event
    if (order.IsReadyToShip())
    {
        yield return new OrderReady();
    }
}
```

In the case above, Wolverine is wrapping middleware around our basic command handler to:

1. Fetch the appropriate `Order` aggregate matching the command
2. Append any new events returned from the handle method to the Polecat event stream for this `Order`
3. Saves any outstanding changes and commits the Polecat unit of work

::: warning
There are some open imperfections with Wolverine's code generation against the `[WriteAggregate]` and `[ReadAggregate]`
usage. For best results, only use these attributes on a parameter within the main HTTP endpoint method and not in `Validate/Before/Load` methods.
:::

::: info
The `[Aggregate]` and `[WriteAggregate]` attributes _require the requested stream and aggregate to be found by default_, meaning that the handler or HTTP
endpoint will be stopped if the requested data is not found. You can explicitly mark individual attributes as `Required=false`.
:::

Alternatively, there is also the newer `[WriteAggregate]` usage:

```cs
public static IEnumerable<object> Handle(
    MarkItemReady command,
    [WriteAggregate] Order order)
{
    if (order.Items.TryGetValue(command.ItemName, out var item))
    {
        item.Ready = true;
        yield return new ItemReady(command.ItemName);
    }
    else
    {
        throw new InvalidOperationException($"Item {command.ItemName} does not exist in this order");
    }

    if (order.IsReadyToShip())
    {
        yield return new OrderReady();
    }
}
```

The `[WriteAggregate]` attribute also opts into the "aggregate handler workflow", but is placed at the parameter level
instead of the class level. This was added to extend the "aggregate handler workflow" to operations that involve multiple
event streams in one transaction.

::: tip
`[WriteAggregate]` works equally on message handlers as it does on HTTP endpoints.
:::

## Validation on Stream Existence

By default, the "aggregate handler workflow" _requires_ the identified event stream to exist at runtime: a
`[WriteAggregate]` parameter is `Required = true` unless you say otherwise. If the stream is missing, an HTTP endpoint
returns a 404 status code and a message handler logs that the aggregate was not found and stops processing. You can
also be explicit about it, and choose what happens when the stream is missing:

```cs
public static class ValidatedMarkItemReadyHandler
{
    public static IEnumerable<object> Handle(
        MarkItemReady command,

        // In HTTP this will return a 404 status code and stop
        // In message handlers, this will log and discard the message
        [WriteAggregate(Required = true)] Order order) => [];

    [WolverineHandler]
    public static IEnumerable<object> Handle2(
        MarkItemReady command,
        [WriteAggregate(Required = true, OnMissing = OnMissing.ProblemDetailsWith400)] Order order) => [];

    [WolverineHandler]
    public static IEnumerable<object> Handle3(
        MarkItemReady command,
        [WriteAggregate(Required = true, OnMissing = OnMissing.ProblemDetailsWith404)] Order order) => [];

    [WolverineHandler]
    public static IEnumerable<object> Handle4(
        MarkItemReady command,
        [WriteAggregate(Required = true, OnMissing = OnMissing.ProblemDetailsWith404, MissingMessage = "Cannot find Order {0}")] Order order) => [];
}
```

### What Happens When the Stream Is Missing

The behavior you get for a missing stream depends on *where the handler method lives*, and that trips people up
because it is invisible at the call site.

With `Required = true` on a parameter of a normal handler class -- the default, and the code above -- Wolverine
stops before the handler body runs. In a message handler that means it logs that the required data was missing
and discards the message. In an HTTP endpoint it means a 404, or whatever you asked for with `OnMissing`.

If the handler method is on the aggregate type itself, though, there is no object for Wolverine to call the
method on, so it cannot quietly carry on. That case throws `UnknownAggregateException`:

> Could not find an aggregate of type MyApp.Order with id 8a2c4d... The parameter is required; to handle a
> missing stream in the handler instead of failing, make the parameter nullable or use
> `[WriteAggregate(Required = false)]` (or the equivalent on `[ReadAggregate]`/`[Aggregate]`).

From there it is an ordinary handler exception. It follows whatever [error handling policy](/guide/handlers/error-handling)
matches, which with no matching policy means the dead letter queue, and it comes straight back to you if you
invoked the message inline with `IMessageBus.InvokeAsync()`.

::: tip
If a missing stream is a legitimate outcome in your system rather than a bug, either make the parameter nullable
or set `Required = false` so the decision about what a missing stream means is yours and lives in your handler.
:::

### Handler Method Signatures

The aggregate workflow command handler method signature needs to follow these rules:

* Either explicitly use the `[AggregateHandler]` attribute on the handler method **or use the `AggregateHandler` suffix** on the message handler type
* The first argument should be the command type
* The 2nd argument should be the aggregate -- either the aggregate itself (`Order`) or wrapped in the `IEventStream<T>` type (`IEventStream<Order>`):

```cs
[AggregateHandler]
public static void Handle(MarkItemReady command, IEventStream<Order> stream)
{
    var order = stream.Aggregate;

    if (order.Items.TryGetValue(command.ItemName, out var item))
    {
        item.Ready = true;
        stream.AppendOne(new ItemReady(command.ItemName));
    }
    else
    {
        throw new InvalidOperationException($"Item {command.ItemName} does not exist in this order");
    }

    if (order.IsReadyToShip())
    {
        stream.AppendOne(new OrderReady());
    }
}
```

As for the return values from these handler methods, you can use:

* It's legal to have **no** return values if you are directly using `IEventStream<T>` to append events
* `IEnumerable<object>` or `object[]` to denote events to append to the current event stream
* `IAsyncEnumerable<object>` will also be treated as events to append
* `Events` to denote a list of events
* `OutgoingMessages` to refer to additional command messages to be published that should *not* be captured as events
* `ISideEffect` objects
* Any other type would be considered to be a separate event type

Here's an alternative using `Events`:

```cs
[AggregateHandler]
public static async Task<(Events, OutgoingMessages)> HandleAsync(MarkItemReady command, Order order, ISomeService service)
{
    var data = await service.FindDataAsync();

    var messages = new OutgoingMessages();
    var events = new Events();

    if (order.Items.TryGetValue(command.ItemName, out var item))
    {
        item.Ready = true;
        events += new ItemReady(command.ItemName);
    }
    else
    {
        throw new InvalidOperationException($"Item {command.ItemName} does not exist in this order");
    }

    if (order.IsReadyToShip())
    {
        events += new OrderReady();
        messages.Add(new ShipOrder(order.Id));
    }

    return (events, messages);
}
```

### Determining the Aggregate Identity

Wolverine is trying to determine a public member on the command type that refers to the identity
of the aggregate type. You've got two options, either use the implied naming convention
where the `OrderId` property is assumed to be the identity of the `Order` aggregate:

```cs
// OrderId refers to the identity of the Order aggregate
public record MarkItemReady(Guid OrderId, string ItemName, int Version);
```

Or decorate a public member on the command class with the `[Identity]` attribute:

```cs
public class MarkItemReady
{
    [Identity] public Guid Id { get; init; }
    public string ItemName { get; init; }
}
```

::: tip
The Polecat integration recognizes both its own `Wolverine.Polecat.IdentityAttribute` and the
shared `JasperFx.IdentityAttribute` used elsewhere in the Critter Stack (and by the
[Marten integration](../marten/event-sourcing)). If you maintain a single, store-agnostic
command/aggregate source that is compiled against both Marten and Polecat, decorate the identity
member with the shared `JasperFx.IdentityAttribute` (i.e. `using JasperFx;`) and it will be honored
by both stores -- no per-store attribute alias is required.
:::

## Appending Events Without Loading the Aggregate <Badge type="tip" text="7.2" />

A handler that only records events, and needs nothing from the aggregate to decide, can append to the aggregate's
stream without loading it by returning the store-agnostic `Storage.AppendEvents<T>()` -- `Guid` or string
stream identity:

<!-- snippet: sample_stream_append_without_loading_polecat -->
<a id='snippet-sample_stream_append_without_loading_polecat'></a>
```cs
// No aggregate parameter: the PcSaProduct is never fetched from SQL Server
public static AppendEvents<PcSaProduct> Handle(PcSaRecordInventory command)
    => Storage.AppendEvents<PcSaProduct>(command.ProductId, new PcSaInventoryChanged(command.Delta));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PolecatTests/AggregateHandlerWorkflow/stream_append_without_loading_6648.cs#L322-L328' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stream_append_without_loading_polecat' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It is a plain, unversioned append in the session's tenant (conjoined tenancy included) that starts the stream as
`T`'s stream if it does not exist yet. Polecat has no mandatory stream type option, so that holds on its default
settings; Marten gives the same guarantee, including under `UseMandatoryStreamTypeDeclaration` from Marten 10.3.1.

::: warning
`Storage.AppendEvents<T>()` makes **no optimistic concurrency check**. Use `[WriteAggregate]` / `[WriteModel]`
when the handler needs the aggregate's state or a version check. When no write model is necessary, Polecat's
ordinary commit-time errors and Wolverine's normal error handling and retries are enough.
:::

See
[Appending to an Aggregate's Stream Without Loading It](/guide/handlers/side-effects#appending-to-an-aggregate-s-stream-without-loading-it).

## Forwarding Events

See [Event Forwarding](./event-forwarding) for more information.

## Returning the Updated Aggregate

A common use case has been to respond with the now updated state of the projected
aggregate that has just been updated by appending new events.

Wolverine.Polecat has a special response type for message handlers or HTTP endpoints we can use as a directive to tell Wolverine
to respond with the latest state of a projected aggregate as part of the command execution:

```cs
[AggregateHandler]
public static (UpdatedAggregate, Events) Handle(MarkItemReady command, Order order)
{
    var events = new Events();

    if (order.Items.TryGetValue(command.ItemName, out var item))
    {
        item.Ready = true;
        events.Add(new ItemReady(command.ItemName));
    }
    else
    {
        throw new InvalidOperationException($"Item {command.ItemName} does not exist in this order");
    }

    if (order.IsReadyToShip())
    {
        events.Add(new OrderReady());
    }

    return (new UpdatedAggregate(), events);
}
```

The `UpdatedAggregate` type is just a directive to Wolverine to generate the necessary code to call `FetchLatest` and respond with that:

```cs
public static Task<Order> update_and_get_latest(IMessageBus bus, MarkItemReady command)
{
    return bus.InvokeAsync<Order>(command);
}
```

You can also use `UpdatedAggregate` as the response body of an HTTP endpoint with Wolverine.HTTP [as shown here](/guide/http/polecat#responding-with-the-updated-aggregate).

### Passing the Aggregate to Before/Validate/Load Methods

The "[compound handler](/guide/handlers/#compound-handlers)" feature is fully supported within the aggregate handler workflow. You can pass the aggregate type as an argument to any `Before` / `LoadAsync` / `Validate` method:

```cs
public record RaiseIfValidated(Guid LetterAggregateId);

public static class RaiseIfValidatedHandler
{
    public static HandlerContinuation Validate(LetterAggregate aggregate) =>
        aggregate.ACount == 0 ? HandlerContinuation.Continue : HandlerContinuation.Stop;

    [AggregateHandler]
    public static IEnumerable<object> Handle(RaiseIfValidated command, LetterAggregate aggregate)
    {
        yield return new BEvent();
    }
}
```

## Reading the Latest Version of an Aggregate

If you want to inject the current state of an event sourced aggregate as a parameter into
a message handler method strictly for information and don't need the heavier "aggregate handler workflow," use the `[ReadAggregate]` attribute:

```cs
public record FindAggregate(Guid Id);

public static class FindLettersHandler
{
    public static LetterAggregateEnvelope Handle(FindAggregate command, [ReadAggregate] LetterAggregate aggregate)
    {
        return new LetterAggregateEnvelope(aggregate);
    }
}
```

If the aggregate doesn't exist, the HTTP request will stop with a 404 status code.
The aggregate/stream identity is found with these rules:

1. You can specify a particular request body property name or route argument
2. Look for a request body property or route argument named "EntityTypeId"
3. Look for a request body property or route argument named "Id" or "id"

## Targeting Multiple Streams at Once

It's possible to use the "aggregate handler workflow" while needing to append events to more than one event stream at a time.

::: tip
You can use read only views of event streams through `[ReadAggregate]` at will, and that will use
Polecat's `FetchLatest()` API underneath. For appending to multiple streams, use `IEventStream<T>` directly.
:::

```cs
public record TransferMoney(Guid FromId, Guid ToId, double Amount);

public static class TransferMoneyHandler
{
    [WolverinePost("/accounts/transfer")]
    public static void Handle(
        TransferMoney command,

        [WriteAggregate(nameof(TransferMoney.FromId))] IEventStream<Account> fromAccount,

        [WriteAggregate(nameof(TransferMoney.ToId))] IEventStream<Account> toAccount)
    {
        if (fromAccount.Aggregate.Amount >= command.Amount)
        {
            fromAccount.AppendOne(new Withdrawn(command.Amount));
            toAccount.AppendOne(new Debited(command.Amount));
        }
    }
}
```

### Finer-Grained Optimistic Concurrency in Multi-Stream Operations

When a handler uses multiple `[WriteAggregate]` parameters, Wolverine automatically applies version discovery only
to the **first** aggregate parameter. To opt a secondary stream into optimistic concurrency checking, use `VersionSource`:

```cs
public record TransferMoney(Guid FromId, Guid ToId, decimal Amount,
    long FromVersion, long ToVersion);

public static class TransferMoneyHandler
{
    public static void Handle(
        TransferMoney command,

        [WriteAggregate(nameof(TransferMoney.FromId),
            VersionSource = nameof(TransferMoney.FromVersion))]
        IEventStream<Account> fromAccount,

        [WriteAggregate(nameof(TransferMoney.ToId),
            VersionSource = nameof(TransferMoney.ToVersion))]
        IEventStream<Account> toAccount)
    {
        if (fromAccount.Aggregate.Amount >= command.Amount)
        {
            fromAccount.AppendOne(new Withdrawn(command.Amount));
            toAccount.AppendOne(new Debited(command.Amount));
        }
    }
}
```

## Enforcing Consistency Without New Events

The `AlwaysEnforceConsistency` option tells Polecat to perform an optimistic concurrency check on the stream even if no events
are appended:

```cs
[AggregateHandler(AlwaysEnforceConsistency = true)]
public static class MyAggregateHandler
{
    public static void Handle(DoSomething command, IEventStream<MyAggregate> stream)
    {
        // Even if no events are appended, Polecat will verify
        // the stream version hasn't changed since it was fetched
    }
}
```

For convenience, there is a `[ConsistentAggregateHandler]` attribute that automatically sets `AlwaysEnforceConsistency = true`.

### Parameter-level usage with `[ConsistentAggregate]`

```cs
public static class MyHandler
{
    public static void Handle(DoSomething command,
        [ConsistentAggregate] IEventStream<MyAggregate> stream)
    {
        // AlwaysEnforceConsistency is automatically true
    }
}
```

## Overriding Version Discovery

By default, Wolverine discovers a version member on your command type by looking for a property or field named `Version`
of type `int` or `long`. The `VersionSource` property lets you explicitly specify which member supplies the expected stream version:

```cs
public record TransferMoney(Guid FromId, Guid ToId, decimal Amount, long FromVersion);

[AggregateHandler(VersionSource = nameof(TransferMoney.FromVersion))]
public static class TransferMoneyHandler
{
    public static IEnumerable<object> Handle(TransferMoney command, Account account)
    {
        yield return new Withdrawn(command.Amount);
    }
}
```

For HTTP endpoints, `VersionSource` can resolve from route arguments, query string parameters, or request body members:

```cs
[WolverinePost("/orders/{orderId}/ship/{expectedVersion}")]
[EmptyResponse]
public static OrderShipped Ship(
    ShipOrder command,
    [Aggregate(VersionSource = "expectedVersion")] Order order)
{
    return new OrderShipped();
}
```

On an HTTP endpoint the expected version is checked once the stream is loaded and a missing aggregate has been dealt
with, so a stream that does not exist answers 404 (or what `OnMissing` asks for) whatever the version. When an
endpoint loads several aggregates, every version check runs after all of their missing aggregate handling, so a missing
aggregate answers 404 even when another one is stale.

A message handler checks the version as it loads the stream, so a missing stream with a non-zero expected version fails
with a `ConcurrencyException`. That is the same on every transport. Wolverine has no default error policy for
`ConcurrencyException`, so unless you add one, such as
`opts.OnException<ConcurrencyException>().RetryWithCooldown(50.Milliseconds(), 250.Milliseconds())`, the message moves
to the dead letter queue on its first failure. A caller of `IMessageBus.InvokeAsync()` gets the `ConcurrencyException`
itself, and a gRPC service that forwards to the handler answers `Aborted` (see [gRPC error handling](/guide/grpc/errors)).

## Strong Typed Identifiers

You can use strong typed identifiers from tools like [Vogen](https://github.com/SteveDunn/Vogen) and [StronglyTypedId](https://github.com/andrewlock/StronglyTypedId)
within the "Aggregate Handler Workflow." You can also use hand rolled value types that wrap either `Guid` or `string`
as long as they conform to Polecat's rules about value type identifiers.

```cs
public record IncrementStrongA(LetterId Id);

public static class StrongLetterHandler
{
    public static AEvent Handle(IncrementStrongA command, [WriteAggregate] StrongLetterAggregate aggregate)
    {
        return new();
    }
}
```

## Natural Keys

Polecat supports [natural keys](https://polecat.jasperfx.net/events/natural-keys) on aggregates, allowing you to look up event streams by a domain-meaningful identifier (like an order number) instead of the internal stream id. Wolverine's aggregate handler workflow fully supports natural keys, letting you route commands to the correct aggregate using a business identifier.

### Defining the Aggregate with a Natural Key

First, define your aggregate with a `[NaturalKey]` property and mark the methods that set the key with `[NaturalKeySource]`:

<!-- snippet: sample_wolverine_polecat_natural_key_aggregate -->
<a id='snippet-sample_wolverine_polecat_natural_key_aggregate'></a>
```cs
public record PcNkOrderNumber(string Value);

public class PcNkOrderAggregate
{
    public Guid Id { get; set; }

    [NaturalKey]
    public PcNkOrderNumber OrderNum { get; set; } = null!;

    public decimal TotalAmount { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public bool IsComplete { get; set; }

    [NaturalKeySource]
    public void Apply(PcNkOrderCreated e)
    {
        OrderNum = e.OrderNumber;
        CustomerName = e.CustomerName;
    }

    public void Apply(PcNkItemAdded e)
    {
        TotalAmount += e.Price;
    }

    public void Apply(PcNkOrderCompleted e)
    {
        IsComplete = true;
    }
}

public record PcNkOrderCreated(PcNkOrderNumber OrderNumber, string CustomerName);
public record PcNkItemAdded(string ItemName, decimal Price);
public record PcNkOrderCompleted;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PolecatTests/natural_key_aggregate_handler_workflow.cs#L135-L171' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_polecat_natural_key_aggregate' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Using Natural Keys in Command Handlers

When your command carries the natural key value instead of a stream id, Wolverine can resolve it automatically. The command property should match the aggregate's natural key type:

<!-- snippet: sample_wolverine_polecat_natural_key_commands -->
<a id='snippet-sample_wolverine_polecat_natural_key_commands'></a>
```cs
public record AddPcNkOrderItem(PcNkOrderNumber OrderNum, string ItemName, decimal Price);
public record AddPcNkOrderItems(PcNkOrderNumber OrderNum, (string Name, decimal Price)[] Items);
public record CompletePcNkOrder(PcNkOrderNumber OrderNum);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PolecatTests/natural_key_aggregate_handler_workflow.cs#L173-L178' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_polecat_natural_key_commands' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wolverine uses the natural key type on the command property to call `FetchForWriting<TAggregate, TNaturalKey>()` under the covers, resolving the stream by the natural key in a single database round-trip.

### Handler Examples

Here are the handlers that process those commands, using `[WriteAggregate]` and `IEventStream<T>`:

<!-- snippet: sample_wolverine_polecat_natural_key_handlers -->
<a id='snippet-sample_wolverine_polecat_natural_key_handlers'></a>
```cs
public static class PcNkOrderHandler
{
    public static PcNkItemAdded Handle(AddPcNkOrderItem command,
        [WriteAggregate] PcNkOrderAggregate aggregate)
    {
        return new PcNkItemAdded(command.ItemName, command.Price);
    }

    public static IEnumerable<object> Handle(AddPcNkOrderItems command,
        [WriteAggregate] PcNkOrderAggregate aggregate)
    {
        foreach (var (name, price) in command.Items)
        {
            yield return new PcNkItemAdded(name, price);
        }
    }

    public static void Handle(CompletePcNkOrder command,
        [WriteAggregate] IEventStream<PcNkOrderAggregate> stream)
    {
        stream.AppendOne(new PcNkOrderCompleted());
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PolecatTests/natural_key_aggregate_handler_workflow.cs#L180-L205' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_polecat_natural_key_handlers' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Naming the Key and Reading by Key <Badge type="tip" text="7.0" />

Polecat has the same generic attributes as Marten, `[WriteAggregate<TKey>]` and `[ReadAggregate<TKey>]` (and
`[Aggregate<TKey>]` for HTTP), and reads by natural key with `FetchLatest<TAggregate, TNaturalKey>()`:

<!-- snippet: sample_wolverine_polecat_natural_key_type_argument -->
<a id='snippet-sample_wolverine_polecat_natural_key_type_argument'></a>
```cs
public static class PcNkSeatHandlers
{
    public static PcNkSeat? LastSeat;
    public static PcNkSeat? LastMaybe;
    public static PcNkSeatView? LastView;

    // Name the key type when the message carries more than one key, or to say so up front
    public static PcNkSeatHeld Handle(HoldPcNkSeat command, [WriteAggregate<PcNkSeatCode>] PcNkSeat seat)
        => new(command.Holder);

    // Reads by natural key
    public static void Handle(ViewPcNkSeat query, [ReadAggregate<PcNkSeatCode>] PcNkSeat seat) => LastSeat = seat;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PolecatTests/natural_keys_in_7_0.cs#L332-L346' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_polecat_natural_key_type_argument' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Nullable keys, the version check, exclusive loads, an unknown key on a write (404 over HTTP) and the decider workflow
(`[AggregateHandler]`) by natural key all work just like they do on Marten, so see
[Natural Keys](/guide/durability/marten/event-sourcing#natural-keys) on the Marten page for the whole story. Mapped
natural keys work too, so a read model of the same streams can be loaded through the aggregate's lookup by the
aggregate's own key:

<!-- snippet: sample_wolverine_polecat_mapped_natural_key -->
<a id='snippet-sample_wolverine_polecat_mapped_natural_key'></a>
```cs
// A read model of the same streams, found through PcNkSeat's lookup by the seat's code
public class PcNkSeatView
{
    public Guid Id { get; set; }

    [MappedNaturalKey<PcNkSeat>]
    public PcNkSeatCode Code { get; set; } = null!;

    public int Holds { get; set; }

    public void Apply(PcNkSeatAdded e) => Code = e.Code;

    public void Apply(PcNkSeatHeld e) => Holds++;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PolecatTests/natural_keys_in_7_0.cs#L312-L327' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_polecat_mapped_natural_key' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [What Each Store Supports](/guide/durability/marten/event-sourcing#what-each-store-supports) for the full table.

For more details on how natural keys work at the Polecat level, see the [Polecat natural keys documentation](https://polecat.jasperfx.net/events/natural-keys).

## Dynamic Consistency Boundary (DCB)

::: tip
The [Dynamic Consistency Boundary](https://dcb.events/) pattern enables event-sourced handlers to work across **multiple event streams simultaneously** within a single consistency boundary. This is essential for domain logic that naturally spans multiple entities.
:::

::: info Tutorial
For a complete application built this way, see the jasperfx.net tutorial
[Event Sourcing with Dynamic Consistency Boundaries](https://jasperfx.net/news/event-sourcing-with-dynamic-consistency-boundaries). It walks through the HotelManagement sample with
Wolverine, Marten and Bobcat, and the Wolverine side of it is the same with Polecat.
:::

Traditional aggregate handlers work with a single event stream at a time. But some business decisions require state from multiple streams -- for example, subscribing a student to a course requires checking both the student's enrollment history and the course's capacity. The DCB pattern solves this by loading events from multiple streams based on **event tags**, projecting them into a single aggregate state, and appending new events atomically.

### How It Works

1. A `Load()` or `Before()` method returns an `EventTagQuery` that specifies which tagged events to load
2. Polecat loads all matching events and projects them into your aggregate type using the standard `Apply()` methods
3. Your handler receives the projected state and makes decisions
4. Returned events are appended atomically through the `IEventBoundary<T>` interface

### Example: University Course Subscription

This example is ported from the [AxonIQ DCB demo](https://dcb.events/). A student subscribing to a course must enforce rules spanning both the student and course boundaries:

- Student must be enrolled in faculty
- Student can't subscribe to more than 3 courses
- Course must exist and have vacant spots
- Student not already subscribed

First, define your domain events and strong-typed IDs:

<!-- snippet: sample_wolverine_dcb_university_ids -->
<a id='snippet-sample_wolverine_dcb_university_ids'></a>
```cs
namespace MartenTests.Dcb.University;

/// <summary>
/// Strong-typed ID for a course. Uses string value with "Course:" prefix.
/// </summary>
public record CourseId(string Value)
{
    public static CourseId Random() => new($"Course:{Guid.NewGuid()}");
    public static CourseId Of(string raw) => new(raw.StartsWith("Course:") ? raw : $"Course:{raw}");
    public override string ToString() => Value;
}

/// <summary>
/// Strong-typed ID for a student. Uses string value with "Student:" prefix.
/// </summary>
public record StudentId(string Value)
{
    public static StudentId Random() => new($"Student:{Guid.NewGuid()}");
    public static StudentId Of(string raw) => new(raw.StartsWith("Student:") ? raw : $"Student:{raw}");
    public override string ToString() => Value;
}

/// <summary>
/// Strong-typed ID for the faculty. Single-instance in this demo.
/// </summary>
public record FacultyId(string Value)
{
    public static readonly FacultyId Default = new("Faculty:ONLY_FACULTY_ID");
    public static FacultyId Of(string raw) => new(raw.StartsWith("Faculty:") ? raw : $"Faculty:{raw}");
    public override string ToString() => Value;
}

/// <summary>
/// Composite ID for a student-course subscription.
/// </summary>
public record SubscriptionId(CourseId CourseId, StudentId StudentId);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Dcb/University/UniversityIds.cs#L1-L38' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_dcb_university_ids' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_wolverine_dcb_university_events -->
<a id='snippet-sample_wolverine_dcb_university_events'></a>
```cs
namespace MartenTests.Dcb.University;

public record CourseCreated(FacultyId FacultyId, CourseId CourseId, string Name, int Capacity);

public record CourseRenamed(FacultyId FacultyId, CourseId CourseId, string Name);

public record CourseCapacityChanged(FacultyId FacultyId, CourseId CourseId, int Capacity);

public record StudentEnrolledInFaculty(FacultyId FacultyId, StudentId StudentId, string FirstName, string LastName);

public record StudentSubscribedToCourse(FacultyId FacultyId, StudentId StudentId, CourseId CourseId);

public record StudentUnsubscribedFromCourse(FacultyId FacultyId, StudentId StudentId, CourseId CourseId);

public record AllCoursesFullyBookedNotificationSent(FacultyId FacultyId);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Dcb/University/UniversityEvents.cs#L1-L17' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_dcb_university_events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Next, define the aggregate state that spans both boundaries. This single type projects events tagged with either a `CourseId` or `StudentId`:

<!-- snippet: sample_wolverine_dcb_subscription_state -->
<a id='snippet-sample_wolverine_dcb_subscription_state'></a>
```cs
namespace MartenTests.Dcb.University;
/// Built from events tagged with BOTH CourseId and StudentId.
/// This is the core DCB pattern — the consistency boundary spans multiple streams.
///
/// Ported from the Axon SubscribeStudentToCourseCommandHandler.State which uses
/// EventCriteria.either() to load events matching CourseId OR StudentId.
/// </summary>
public partial class SubscriptionState
{
    // Required so the aggregate can be registered as a single-stream projection
    // (LiveStreamAggregation), which is what makes the JasperFx.Events source generator
    // emit the dispatcher that FetchForWritingByTags<SubscriptionState> resolves. For the
    // boundary (tag-query) path this Id is not stream-bound — it just satisfies the
    // single-stream projection shape, the same way Marten's own DCB aggregates carry one.
    public string Id { get; set; } = null!;
    public CourseId? CourseId { get; private set; }
    public int CourseCapacity { get; private set; }
    public int StudentsSubscribedToCourse { get; private set; }

    public StudentId? StudentId { get; private set; }
    public int CoursesStudentSubscribed { get; private set; }
    public bool AlreadySubscribed { get; private set; }

    public void Apply(CourseCreated e)
    {
        CourseId = e.CourseId;
        CourseCapacity = e.Capacity;
    }

    public void Apply(CourseCapacityChanged e)
    {
        CourseCapacity = e.Capacity;
    }

    public void Apply(StudentEnrolledInFaculty e)
    {
        StudentId = e.StudentId;
    }

    public void Apply(StudentSubscribedToCourse e)
    {
        if (e.CourseId == CourseId)
            StudentsSubscribedToCourse++;
        if (e.StudentId == StudentId)
            CoursesStudentSubscribed++;
        if (e.StudentId == StudentId && e.CourseId == CourseId)
            AlreadySubscribed = true;
    }

    public void Apply(StudentUnsubscribedFromCourse e)
    {
        if (e.CourseId == CourseId)
            StudentsSubscribedToCourse--;
        if (e.StudentId == StudentId)
            CoursesStudentSubscribed--;
        if (e.StudentId == StudentId && e.CourseId == CourseId)
            AlreadySubscribed = false;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Dcb/University/SubscriptionState.cs#L1-L61' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_dcb_subscription_state' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Identity-less Boundary Models <Badge type="tip" text="7.4" />

A boundary model is built from `Apply` / `Create` methods, and the JasperFx.Events source generator emits the evolver that `FetchForWritingByTags<T>()` (and `AggregateByTagsAsync<T>()`) resolve at runtime. A *true* boundary model has **no single-stream identity** -- it spans multiple streams by tag -- so it has no `Id` property and no `[AggregateIdentity]` member for the generator to key the evolver on.

From Wolverine 7.4 (on JasperFx 3.36, [jasperfx#1454](https://github.com/JasperFx/jasperfx/issues/1454)), using the type as a `[DcbModel]`, `[BoundaryModel]` or `[ReadDcbModel]` parameter is enough. The source generator sees that use and treats the type as a boundary model, with no attribute on it:

```cs
// No [BoundaryAggregate] and no Id: the [DcbModel] use below makes it a boundary model
public class ParkingLotSpaces
{
    public int Spaces { get; private set; }
    public int Taken { get; private set; }

    public void Apply(ParkingLotOpened e) => Spaces = e.Spaces;
    public void Apply(ParkingSpaceTaken e) => Taken++;
}

public static class TakeParkingSpaceHandler
{
    public static EventTagQuery Load(TakeParkingSpace command)
        => EventTagQuery.For(command.Lot).AndEventsOfType<ParkingLotOpened, ParkingSpaceTaken>();

    public static ParkingSpaceTaken Handle(TakeParkingSpace command, [DcbModel] ParkingLotSpaces? lot)
    {
        if (lot is null || lot.Taken >= lot.Spaces) throw new InvalidOperationException("The parking lot is full");
        return new ParkingSpaceTaken(command.Lot, command.Driver);
    }
}
```

`[BoundaryAggregate]` (from `JasperFx.Events.Aggregation`) is still the explicit form, and you still need it when the source generator can't see the use:

- **The model lives in another assembly than the handler.** The generator writes the evolver into the model's own assembly, which is where the runtime looks for it (`typeof(T).Assembly`), and it can only infer a boundary model from a use in that same assembly. Put `[BoundaryAggregate]` on the type in its own assembly. The generator warns about such a use with `JFXEVT022`.
- **The boundary is fetched only by code the compiler can't see,** such as a model type chosen at runtime.

```cs
using JasperFx.Events.Aggregation;

[BoundaryAggregate]
public partial class SubscriptionState
{
    // No Id property, no [AggregateIdentity] -- spans streams by tag only
    public CourseId? CourseId { get; private set; }
    public StudentId? StudentId { get; private set; }

    public void Apply(StudentEnrolledInFaculty e) => StudentId = e.StudentId;
    public void Apply(CourseCreated e) => CourseId = e.CourseId;
    // ... remaining Apply methods
}
```

A model that nothing can fold -- no identity, no `[BoundaryAggregate]` and no evolver from the generator, which in practice means one in another assembly -- used to fail on the first fetch with `InvalidProjectionException : No source-generated dispatcher found`. From 7.4 Wolverine refuses it when it generates the handler's code, with an `InvalidBoundaryModelException` that names the type and says to mark it `[BoundaryAggregate]` in its own assembly.

Requirements:

- The model's assembly must reference the `JasperFx.Events.SourceGenerator` analyzer. See [Making sure the generator ran](https://shared-libs.jasperfx.net/codegen/diagnostics#making-sure-the-generator-ran-at-all) for the `JFXEVT900` build error that catches a missing generator at build time instead of at runtime.

::: tip
An aggregate that carries an `Id` (or an `[AggregateIdentity]` member) -- like the `SubscriptionState` shown above, which keeps an `Id` and is registered as a live single-stream projection -- already gets an evolver and needs no marker either.
:::

See the [Polecat DCB documentation](https://polecat.jasperfx.net/events/dcb) for the canonical reference; the note here covers the Wolverine handler-side workflow.

### Using the `[DcbModel]` Attribute

The `[DcbModel]` attribute on a handler parameter triggers the DCB workflow. Your handler class must include a `Load()` (or `LoadAsync()`, `Before()`, `BeforeAsync()`) method that returns an `EventTagQuery`:

<!-- snippet: sample_wolverine_dcb_model_handler -->
<a id='snippet-sample_wolverine_dcb_model_handler'></a>
```cs
public static class DcbModelSubscribeStudentHandler
{
    public static EventTagQuery Load(DcbModelSubscribeStudentToCourse command)
        => EventTagQuery
            .For(command.CourseId)
            .AndEventsOfType<CourseCreated, CourseCapacityChanged, StudentSubscribedToCourse,
                StudentUnsubscribedFromCourse>()
            .Or(command.StudentId)
            .AndEventsOfType<StudentEnrolledInFaculty, StudentSubscribedToCourse, StudentUnsubscribedFromCourse>();

    public static StudentSubscribedToCourse Handle(
        DcbModelSubscribeStudentToCourse command,
        [DcbModel] SubscriptionState state)
    {
        if (state.StudentId == null)
            throw new InvalidOperationException("Student with given id never enrolled the faculty");

        if (state.CourseId == null)
            throw new InvalidOperationException("Course with given id does not exist");

        return new StudentSubscribedToCourse(FacultyId.Default, command.StudentId, command.CourseId);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Dcb/agnostic_dcb_model.cs#L148-L174' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_dcb_model_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`[DcbModel]` lives in Wolverine core and works the same on Marten, Polecat and Fisher. `[BoundaryModel]`, from
`Wolverine.Polecat` (and its Marten and Fisher twins), is the older, store-specific spelling of the same attribute.
It still works, but prefer `[DcbModel]` in new code.

The `EventTagQuery` uses a fluent API to define which events to load:

- `EventTagQuery.For(tag)` -- start with a tag value (e.g., a `CourseId`)
- `.AndEventsOfType<T1, T2, ...>()` -- filter to specific event types for that tag
- `.Or(tag)` -- add another tag to query (e.g., a `StudentId`)

Polecat loads all events matching **any** of the tag criteria, projects them into your aggregate using the standard `Apply()` methods, and provides the result to your handler.

### Using `IEventBoundary<T>` Directly

For more control over event appending, you can accept `IEventBoundary<T>` as a parameter instead of the aggregate type:

```cs
public static void Handle(
    SubscribeStudentToCourse command,
    [DcbModel] IEventBoundary<SubscriptionState> boundary)
{
    var state = boundary.Aggregate;

    // validation logic...

    boundary.AppendOne(new StudentSubscribedToCourse(
        FacultyId.Default, command.StudentId, command.CourseId));
}
```

### Return Value Handling

The DCB workflow supports the same return value patterns as the standard aggregate handler workflow:

- Single event objects are appended via `boundary.AppendOne()`. A single event return that is `null` appends nothing, <!-- Jeremy to review -->
  so a handler with nothing to decide can return `null` (7.0, as the aggregate handler workflow already did)
- `IEnumerable<object>` or `Events` collections are appended via `boundary.AppendMany()`
- `IAsyncEnumerable<object>` events are appended one at a time
- `OutgoingMessages` and `ISideEffect` are handled as cascading messages, not events
- An `IEvent` tagged at decision time with `AsEvent().WithTag(...)`, an `IEnumerable<IEvent>`, or a `null` `IEvent`
  <Badge type="tip" text="7.2" />. See [Tagging an event at decision time](/guide/durability/marten/event-sourcing#tagging-an-event-at-decision-time)
  on the Marten page; it works the same on Polecat.

### Validation on Boundary Existence

Use the `Required` property to enforce that the projected aggregate state is not null:

```cs
public static StudentSubscribedToCourse Handle(
    SubscribeStudentToCourse command,
    [DcbModel(Required = true)] SubscriptionState state)
{
    // state is guaranteed to be non-null
    // ...
}
```

### Reading a Boundary Model without Writing <Badge type="tip" text="7.2" />

A GET endpoint or query handler that only reads a boundary model uses `[ReadDcbModel]` rather than `[BoundaryModel]` or
`[DcbModel]`. The `Load()` method returning an `EventTagQuery` is the same; Polecat folds the matching events with
`AggregateByTagsAsync<T>()` instead of opening the boundary with `FetchForWritingByTags<T>()`, so there is no
transaction and nothing is appended, and no match is a 404 (described in OpenAPI) for a required model:

<!-- snippet: sample_read_dcb_model_get_endpoint -->
<a id='snippet-sample_read_dcb_model_get_endpoint'></a>
```cs
public static class MartenRoomAvailabilityEndpoint
{
    public static EventTagQuery Load(Guid roomId)
        => EventTagQuery.For(new RoomId(roomId)).AndEventsOfType<RoomOpened, RoomBooked>();

    // No session, no async: the read happens before this runs, and no match is a 404
    [WolverineGet("/marten/rooms/{roomId}/availability")]
    public static RoomAvailabilityView Get(Guid roomId, [ReadDcbModel] RoomAvailability room)
        => new(room.Sessions, room.Booked, room.Sessions - room.Booked);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Dcb/ImpliedTags/read_dcb_model_6574.cs#L283-L296' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_read_dcb_model_get_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A `[ReadDcbModel] IReadOnlyList<IEvent>` parameter gets the matching events from `QueryByTagsAsync()`. See
[Reading a boundary without writing](/guide/handlers/persistence#read-dcb-model) for the details.

### Implied Tags <Badge type="tip" text="7.0" />

As with Marten, an event can carry its own DCB tags with Polecat 6, so no `WithTag()` is needed where it is appended:
`[DcbTag]` members, tag rules (`opts.Events.TagWith<TEvent>(...)` or `TagEventsBy(...)`), and tag types discovered
from the strong-typed identity of an aggregate projection (on by default). The tags are applied wherever Polecat builds
the event, including a `[DcbModel]` or `[BoundaryModel]` handler's appends and an HTTP endpoint's. See
[Implied Tags](/guide/durability/marten/event-sourcing#implied-tags) on the Marten page for the full walk-through.

<!-- snippet: sample_polecat_implied_dcb_tags_events -->
<a id='snippet-sample_polecat_implied_dcb_tags_events'></a>
```cs
public record WorkshopId(Guid Value);

public record AttendeeId(Guid Value);

// Tagged through [DcbTag] members only
public record WorkshopScheduled([property: DcbTag] WorkshopId Workshop, int Capacity);

public record WorkshopExtended([property: DcbTag] WorkshopId Workshop, int ExtraSeats);

// Tagged through a tag rule only: the attendee is a plain Guid, which no [DcbTag] member could tag
public record AttendeeRegistered(Guid Attendee, string Name);

public record AttendeeCheckedIn(Guid Attendee);

// Both: [DcbTag] tags the workshop, a tag rule tags the attendee
public record SeatReserved([property: DcbTag] WorkshopId Workshop, Guid Attendee);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PolecatTests/Dcb/ImpliedTags/WorkshopDomain.cs#L12-L31' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_implied_dcb_tags_events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_polecat_implied_dcb_tags_configuration -->
<a id='snippet-sample_polecat_implied_dcb_tags_configuration'></a>
```cs
opts.Services.AddPolecat(m =>
    {
        m.ConnectionString = Servers.SqlServerConnectionString;
        m.DatabaseSchemaName = "implied_dcb_tags";

        // A [DcbTag] member or a tag rule never registers its tag type
        m.Events.RegisterTagType<WorkshopId>("workshop").ForAggregate<SeatAllocation>();
        m.Events.RegisterTagType<AttendeeId>("attendee").ForAggregate<SeatAllocation>();

        // Tag rules for the events that carry the attendee as a plain Guid
        m.Events.TagWith<AttendeeRegistered>(e => new AttendeeId(e.Attendee));
        m.Events.TagWith<AttendeeCheckedIn>(e => new AttendeeId(e.Attendee));
        m.Events.TagWith<SeatReserved>(e => new AttendeeId(e.Attendee));

        // No RegisterTagType<RoomId>(): tag type discovery (on by default) registers the
        // projection's identity as a tag type
        m.Projections.Add<RoomScheduleProjection>(ProjectionLifecycle.Live);
    })
    .UseLightweightSessions()
    // Forward committed events, with their implied tags, to Wolverine handlers
    .IntegrateWithWolverine(i => i.UseFastEventForwarding = true);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PolecatTests/Dcb/ImpliedTags/implied_dcb_tags_6207.cs#L46-L70' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_implied_dcb_tags_configuration' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_polecat_implied_dcb_tags_handler -->
<a id='snippet-sample_polecat_implied_dcb_tags_handler'></a>
```cs
// A decision over both: the workshop's events are tagged by [DcbTag], the attendee's by a tag rule, and the
// SeatReserved it appends gets both tags the same way, with no WithTag anywhere
public record ReserveSeat(WorkshopId Workshop, AttendeeId Attendee);

public static class ReserveSeatHandler
{
    public static EventTagQuery Load(ReserveSeat command)
        => EventTagQuery.For(command.Workshop).AndEventsOfType<WorkshopScheduled, WorkshopExtended, SeatReserved>()
            .Or(command.Attendee).AndEventsOfType<AttendeeRegistered>();

    public static SeatReserved Handle(ReserveSeat command, [DcbModel] SeatAllocation? allocation)
    {
        if (allocation is not { Scheduled: true }) throw new InvalidOperationException("The workshop was never scheduled");
        if (!allocation.Registered) throw new InvalidOperationException("The attendee never registered");
        if (allocation.Reserved >= allocation.Capacity) throw new InvalidOperationException("The workshop is full");

        return new SeatReserved(command.Workshop, command.Attendee.Value);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PolecatTests/Dcb/ImpliedTags/WorkshopDomain.cs#L85-L107' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_implied_dcb_tags_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A concurrent decision over the same boundary fails with a `DcbConcurrencyException`, which a retry policy
(`opts.OnException<DcbConcurrencyException>().RetryTimes(3)`) decides again, and which Wolverine.Http maps to a
`409 Conflict`.

### The Boundary on the Trace <Badge type="tip" text="7.0" />

When Wolverine loads a boundary for a Polecat handler or HTTP endpoint, it records the same <!-- Jeremy to review -->
`wolverine.dcb.boundary.loaded` activity event as it does on Marten, with the queried tags, the folded sequences and the
last seen sequence, and a `wolverine.dcb.boundary.conflict` event when the save is refused. See
[The Boundary on the Trace](/guide/durability/marten/event-sourcing#the-boundary-on-the-trace) on the Marten page for
the tags.
