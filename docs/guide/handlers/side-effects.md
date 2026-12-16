# Isolating Side Effects from Handlers

::: tip
For easier unit testing, it's often valuable to separate responsibilities of "deciding" what to do from the actual "doing." The side
effect facility in Wolverine is an example of this strategy.
:::

::: info
Unlike [cascading messages](/guide/handlers/cascading), "side effects" are processed inline with the originating message and within the same logical
transaction.
:::

At times, you may wish to make Wolverine message handlers (or HTTP endpoints) be [pure functions](https://en.wikipedia.org/wiki/Pure_function)
as a way of making the handler code itself easier to test or even just to understand. All the same, your application
will almost certainly be interacting with the outside world of databases, file systems, and external infrastructure of all types.
Not to worry though, Wolverine has some facility to allow you to declare the *[side effects](https://en.wikipedia.org/wiki/Side_effect_(computer_science))*
as return values from your handler. 

To make this concrete, let's say that we're building a message handler that will take in some textual content and an id, and then
try to write that text to a file at a certain path. In our case, we want to be able to easily unit test the logic that "decides" what
content and what file path a message should be written to without ever having any usage of the actual file system (which is notoriously
irritating to use in tests).

First off, I'm going to create a new "side effect" type for writing a file like this:

<!-- snippet: sample_writefile -->
<a id='snippet-sample_writefile'></a>
```cs
// This has to be public btw
public record WriteFile(string Path, string Contents)
{
    public Task WriteAsync()
    {
        return File.WriteAllTextAsync(Path, Contents);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/CustomReturnType.cs#L13-L23' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_writefile' title='Start of snippet'>anchor</a></sup>
<a id='snippet-sample_writefile-1'></a>
```cs
// ISideEffect is a Wolverine marker interface
public class WriteFile : ISideEffect
{
    public string Path { get; }
    public string Contents { get; }

    public WriteFile(string path, string contents)
    {
        Path = path;
        Contents = contents;
    }

    // Wolverine will call this method.
    public Task ExecuteAsync(PathSettings settings)
    {
        if (!Directory.Exists(settings.Directory))
        {
            Directory.CreateDirectory(settings.Directory);
        }

        return File.WriteAllTextAsync(Path, Contents);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/using_custom_side_effect.cs#L42-L67' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_writefile-1' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And the matching message type, message handler, and a settings class for configuration:

<!-- snippet: sample_recordtexthandler -->
<a id='snippet-sample_recordtexthandler'></a>
```cs
// An options class
public class PathSettings
{
    public string Directory { get; set; }
        = Environment.CurrentDirectory.AppendPath("files");
}

public record RecordText(Guid Id, string Text);

public class RecordTextHandler
{
    // Notice that the concrete WriteFile is the return type in the method signature
    // and not the ISideEffect interface
    public WriteFile Handle(RecordText command)
    {
        return new WriteFile(command.Id + ".txt", command.Text);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/using_custom_side_effect.cs#L20-L40' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_recordtexthandler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

At runtime, Wolverine is generating this code to handle the `RecordText` message:

```csharp
    public class RecordTextHandler597515455 : Wolverine.Runtime.Handlers.MessageHandler
    {
        public override System.Threading.Tasks.Task HandleAsync(Wolverine.Runtime.MessageContext context, System.Threading.CancellationToken cancellation)
        {
            var recordTextHandler = new CoreTests.Acceptance.RecordTextHandler();
            var recordText = (CoreTests.Acceptance.RecordText)context.Envelope.Message;
            var pathSettings = new CoreTests.Acceptance.PathSettings();
            var outgoing1 = recordTextHandler.Handle(recordText);
            
            // Placed by Wolverine's ISideEffect policy
            return outgoing1.ExecuteAsync(pathSettings);
        }
    }
```

To explain what is happening up above, when Wolverine sees that any return value from a message
handler implements the `Wolverine.ISideEffect` interface, Wolverine knows that that value
should have a method named either `Execute` or `ExecuteAsync()` that should be executed
instead of treating the return value as a cascaded message. The method discovery is completely
by method name, and it's perfectly legal to use arguments for any of the same types
available to the actual message handler like:

* Service dependencies from the application's IoC container
* The actual message
* Any objects created by middleware
* `CancellationToken`
* Message metadata from `Envelope`

You can find more usages of side effect return values in the [Marten side effect operations](/guide/durability/marten/operations).

<Badge type="tip" text="7.0" /> Wolverine also ships `CancelScheduled` and `RescheduleScheduled` side effects that cancel
or move scheduled messages, applied after the handler's transaction commits. See
[Cancelling and Rescheduling Scheduled Messages](/guide/messaging/scheduled-cancellation#from-a-message-handler-or-http-endpoint). <!-- Jeremy to review -->

Please note that it's not valid to return `ISideEffect` as the return type of your method. Wolverine will throw an exception
asking you to return the concrete type (or at least an abstract or interface type that has the `Execute` or `ExecuteAsync` method).

## Storage Side Effects <Badge type="tip" text="3.6" />

::: info
Wolverine may not be a functional programming toolset per se, but it's at least "FP-adjacent." The storage
side effects explained in this section are arguably side effect monads from functional programming where the goal
is to keep the behavioral logic function "pure" so that it can be easily tested and reasoned about without
any of the actual persistence infrastructure being involved. The actual "side effect" object will be part
of invoking the actual persistence tooling to make writes to the underlying database.
:::

It's more than likely that your application using Wolverine will be using some kind of persistence
tooling that you use to load and persist entity objects. Wolverine has first class support for designating
entity values for persistence as part of its philosophy of utilizing [pure functions](https://en.wikipedia.org/wiki/Pure_function) for the behavioral
part of message handlers or HTTP endpoint methods -- *and this is advantageous because it allows
you to write behavioral code in your message handlers or HTTP endpoints that is easy to unit test
and reason about without having to employ high ceremony layering approaches.

::: info
Returning any kind of `IStorageAction<T>` type or the `UnitOfWork<T>` type from a handler method or HTTP endpoint
method will automatically apply transactional middleware around that handler or endpoint regardless of whether auto
transactions are configured.
:::

As a quick, concrete example, let's say that you have a message handler that conditionally creates a new `Item` if
the request doesn't contain any profanity (it's late and I'm struggling to come up with sample use cases). With
the storage side effect approach, you could code that like this:

<!-- snippet: sample_using_conditional_storage_action -->
<a id='snippet-sample_using_conditional_storage_action'></a>
```cs
public record CreateItem(Guid Id, string Name);

public static class CreateItemHandler
{
    // It's always a struggle coming up with sample use cases
    public static IStorageAction<Item> Handle(
        CreateItem command, 
        IProfanityDetector detector)
    {
        // First see if the name is valid
        if (detector.HasProfanity(command.Name))
        {
            // and if not, do nothing
            return Storage.Nothing<Item>();
        }

        return Storage.Insert(new Item
        {
            Id = command.Id, 
            Name = command.Name
        });
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Persistence/StorageSamples.cs#L21-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_conditional_storage_action' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In the handler above, if we return `Wolverine.Persistence.IStorageAction<Item>`, that's recognized by Wolverine as a
side effect that means an action should be taken to persist or delete an entity by the underlying persistence mechanism. 
Assuming that your application is using an EF Core service named `ItemDbContext` to persist
the `Item` entities, the storage action side effect workflow at runtime is something like this:

```mermaid
sequenceDiagram
   note right of MessageHandler: MessageHandler is generated by Wolverine
   MessageHandler->>CreateItemHandler:Handle()
   CreateItemHandler-->>MessageHandler: storage action side effect
   note left of EfCoreStorageActionApplier: This is Wolverine relaying the side effect to the DbContext
   MessageHandler->>EfCoreStorageActionApplier:Apply(ItemDbContext, storage action side effect)
   MessageHandler->>ItemDbContext:SaveChangesAsync()
```

Wolverine itself is generating the necessary code to take the side effect object you returned and
apply that to the right persistence tool for the wrapped entity. In all cases, if you're ever
curious or having any trouble understanding what Wolverine is doing with your side effect return
types, look at the [pre-generated message handler code](/guide/codegen). 

As
a convenience, you can create these side effect return values by using the static factory methods on the `Wolverine.Persistence.Storage` class,
or just directly build a return value like:

```csharp
return new Insert<Item>(new Item{});
```

This storage side effect model can support these operations:

1. `Insert` -- some persistence tools will use their "upsert" functionality here
2. `Update`
3. `Store` -- which means "upsert" for the persistence tools like Marten or RavenDb that natively support upserts. For EF Core, this is an `Update`
4. `Delete` -- delete that entity
5. `Nothing` -- do absolutely nothing, but at least you don't have to return a null

In your method signatures, you can:

* Return `IStorageAction<T>` which allows your handler or HTTP endpoint method to have some logic about whether the wrapped entity should be inserted, updated, deleted, or do absolutely nothing depending on business rules
* Return a specific `Delete<T>` or `Insert<T>` or other storage action types
* Use any of these types in a tuple return value just like any other type of side effect value
* Return null values, in which case Wolverine is smart enough to do nothing

::: info
As of now, this usage is supported by Wolverine's [Marten](/guide/durability/marten/), [Polecat](/guide/durability/polecat/), [Fisher](/guide/durability/fisher/), [EF Core](/guide/durability/efcore/), [RavenDb](/guide/durability/ravendb), [CosmosDb](/guide/durability/cosmosdb), [Amazon S3](/guide/durability/amazon-s3) and [Azure Blob Storage](/guide/durability/azure-blob-storage) integrations.
Do note that not every persistence integration supports the `Store()` ["upsert"](https://en.wiktionary.org/wiki/upsert) capability (EF Core does not). 
:::

If you want to return a variable number of storage actions from a message handler, you'll want 
to use the `Wolverine.Persistence.UnitOfWork<T>` type as a return type as shown below:

<!-- snippet: sample_using_unit_of_work_as_side_effect -->
<a id='snippet-sample_using_unit_of_work_as_side_effect'></a>
```cs
public record StoreMany(string[] Adds);

public static class StoreManyHandler
{
    public static UnitOfWork<Todo> Handle(StoreMany command)
    {
        var uow = new UnitOfWork<Todo>();
        foreach (var add in command.Adds)
        {
            uow.Insert(new Todo { Id = add });
        }

        return uow;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.ComplianceTests/StorageActionCompliance.cs#L524-L541' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_unit_of_work_as_side_effect' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `UnitOfWork<T>` is really just a `List<IStorageAction<T>>` that can relay zero to many storage
actions to your underlying persistence tooling. 

## Event Side Effects <Badge type="tip" text="6.28" />

`Storage.Store()` and friends write *documents*. Their counterparts for an *event stream* are
`Storage.StartStream()` and `Storage.AppendEvents()`, and they work the same way -- return one from a
handler or HTTP endpoint and Wolverine relays it to your event store:

```cs
public static class InvoiceHandler
{
    // Notice there is no IDocumentSession anywhere in this class
    public static StartStream Handle(CreateInvoice command)
        => Storage.StartStream(command.Id, new InvoiceCreated(command.Amount));

    public static AppendEvents Handle(ApproveInvoice command)
        => Storage.AppendEvents(command.Id, new InvoiceApproved(command.ApprovedBy));
}
```

That handler is a pure function of its input, trivially unit testable without a database, and -- the
actual point -- **valid against Marten, Polecat, or Fisher without changing a line**. The work is
expressed entirely in terms of `JasperFx.Events.IEventOperations`, the shared write-side event API all
three implement, and each store's `IntegrateWithWolverine()` registers the variable source that hands
Wolverine the right `IEventOperations` for the active session.

Both accept streams identified by `Guid` or by string key, and several events at once:

```cs
Storage.AppendEvents(streamId, new ItemReady("shoes"), new OrderReady());
Storage.AppendEvents("order-1234", new OrderShipped());

// Start a stream for a known aggregate type
Storage.StartStream<Order>(streamId, new OrderCreated(items));

// Optimistic concurrency -- abort if the stream has moved on from this version
Storage.AppendEvents(streamId, expectedVersion: 3, new OrderShipped());
```

An `AppendEvents` carrying no events is a deliberate no-op rather than an empty write, so a decision
function is free to conclude that nothing happened:

```cs
public static AppendEvents Handle(MaybeApproveInvoice command)
    => command.Approve
        ? Storage.AppendEvents(command.Id, new InvoiceApproved("approver"))
        : Storage.AppendEvents(command.Id);
```

Like storage actions, these compose with tuple returns, so a handler can append events *and* cascade a
message:

```cs
public static (AppendEvents, InvoiceApprovalNoticed) Handle(ApproveInvoiceAndNotify command)
    => (Storage.AppendEvents(command.Id, new InvoiceApproved(command.ApprovedBy)),
        new InvoiceApprovalNoticed(command.Id));
```

### Appending to an Aggregate's Stream Without Loading It <Badge type="tip" text="7.2" />

Plenty of handlers record events whose truth doesn't depend on the aggregate at all -- a translation of
another system's report is the classic case. Taking a `[WriteModel] Product? product` parameter just so
Wolverine knows which stream to write to loads an aggregate the handler never reads. Name the aggregate
type on the append instead:

<!-- snippet: sample_stream_append_without_loading_marten -->
<a id='snippet-sample_stream_append_without_loading_marten'></a>
```cs
// Records what the warehouse system reported. Nothing about the decision needs the Product's
// current state, so it is never loaded: the event goes straight onto the Product's stream
public static AppendEvents<SaProduct> Handle(SaRecordInventory command)
    => Storage.AppendEvents<SaProduct>(command.ProductId, new SaInventoryChanged(command.Delta));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/AggregateHandlerWorkflow/stream_append_without_loading_6648.cs#L333-L340' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stream_append_without_loading_marten' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

That handler is character for character the same on Polecat and Fisher -- see
[Marten](/guide/durability/marten/event-sourcing#appending-events-without-loading-the-aggregate),
[Polecat](/guide/durability/polecat/event-sourcing#appending-events-without-loading-the-aggregate) and
[Fisher](/guide/durability/fisher/#appending-events-without-loading-the-aggregate) for each store's own example.

The API is two overloads on `Storage`, for `Guid` and string stream identities:

```cs
public static AppendEvents<T> AppendEvents<T>(Guid streamId, params object[] events) where T : class;
public static AppendEvents<T> AppendEvents<T>(string streamKey, params object[] events) where T : class;
```

<!-- snippet: sample_stream_append_without_loading_by_string_key -->
<a id='snippet-sample_stream_append_without_loading_by_string_key'></a>
```cs
// A stream identified by a string key
public static AppendEvents<SaKeyedProduct> Handle(SaRecordKeyedInventory command)
    => Storage.AppendEvents<SaKeyedProduct>(command.Sku, new SaInventoryChanged(command.Delta));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/AggregateHandlerWorkflow/stream_append_without_loading_6648.cs#L368-L374' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stream_append_without_loading_by_string_key' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`AppendEvents<T>` is an `AppendEvents` that knows its aggregate type (`AppendEvents.AggregateType`). Like the untyped `AppendEvents`, it runs unchanged on Marten, Polecat, or Fisher, it
appends in the tenant of the session the message is handled in (conjoined tenancy included), and it
composes with any other return value -- several appends, cascaded messages, `OutgoingMessages` -- in a
tuple:

<!-- snippet: sample_stream_append_beside_other_return_values -->
<a id='snippet-sample_stream_append_beside_other_return_values'></a>
```cs
// An append and a cascaded message
public static (AppendEvents<SaProduct>, SaInventoryNoticed) Handle(SaRecordAndNotify command)
    => (Storage.AppendEvents<SaProduct>(command.ProductId, new SaInventoryChanged(command.Delta)),
        new SaInventoryNoticed(command.ProductId));

// Two streams appended to, plus outgoing messages
public static (AppendEvents<SaProduct>, AppendEvents<SaProduct>, OutgoingMessages) Handle(SaMoveStock command)
    => (Storage.AppendEvents<SaProduct>(command.From, new SaInventoryChanged(-command.Quantity)),
        Storage.AppendEvents<SaProduct>(command.To, new SaInventoryChanged(command.Quantity)),
        [new SaInventoryNoticed(command.From), new SaInventoryNoticed(command.To)]);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/AggregateHandlerWorkflow/stream_append_without_loading_6648.cs#L345-L358' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stream_append_beside_other_return_values' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

From an HTTP endpoint it is a side effect, not the response body:

<!-- snippet: sample_stream_append_without_loading_from_http -->
<a id='snippet-sample_stream_append_without_loading_from_http'></a>
```cs
// The append is a side effect, not the response body
[WolverinePost("/api/stream-append-6648/{productId}/inventory")]
[EmptyResponse]
public static AppendEvents<HttpSaProduct> Post(Guid productId, HttpSaRecordInventory command)
    => Storage.AppendEvents<HttpSaProduct>(productId, new HttpSaInventoryChanged(command.Delta));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/Marten/stream_append_without_loading_6648.cs#L110-L118' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stream_append_without_loading_from_http' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It is a plain, *unversioned* append: nothing is fetched first, and if the stream doesn't exist yet the
append starts it. What the `T` adds over an untyped `Storage.AppendEvents(id, ...)` is twofold:

* A stream the append starts is recorded as `T`'s stream, the same way the aggregate handler workflow
  records it.
* Wolverine's [derived Event Model](/tutorials/event-modeling) knows the handler writes to `T`, exactly as it
  did when the handler took a `[WriteModel] T` parameter.

::: tip A missing stream is started on every store
The first `AppendEvents<T>` for a new identity starts the stream with `T` as its aggregate type -- the same
stream type `StartStream<T>()` records -- on Marten, Polecat and Fisher. That holds under Marten's
`opts.Events.UseMandatoryStreamTypeDeclaration = true` too, **from Marten 10.3.1**: the append declares its
aggregate type, so the mandatory guard lets it start the stream (Marten 10.3.0 and earlier threw
`NonExistentStreamException` on the first message for a new id). An untyped `Storage.AppendEvents(id, ...)`
declares no aggregate type, so Marten still refuses it under that setting when it would start a stream. Polecat
and Fisher have no mandatory stream type option, and their plain append starts a missing stream either way.
:::

::: warning No optimistic concurrency check
`AppendEvents<T>` asserts no expected version, so it does not fail because something else appended to the
stream after the handler started. If the handler needs the aggregate's current state to decide what
happens, or needs the stream not to have moved on, use the
[aggregate handler workflow](/guide/durability/marten/event-sourcing) instead: a `[WriteModel]` /
`[WriteAggregate]` parameter (or `FetchForWriting` by hand), with `AlwaysEnforceConsistency` when even a
no-op decision must be checked. When no write model is necessary, you don't care that much about
concurrent appends: the store's ordinary commit-time errors and Wolverine's normal
[error handling and retries](/guide/handlers/error-handling) are good enough.
:::

### Deleting Documents and Retiring Streams <Badge type="tip" text="7.0" />

The same mechanism covers the document and stream operations that used to need `MartenOps`,
`PolecatOps` or `FisherOps`. These are written against the JasperFx document and event store
contracts, so they also run unchanged on Marten, Polecat, or Fisher:

```cs
// Delete a document by its Guid or string identity
Storage.DeleteById<Invoice>(invoiceId);

// Delete every document matching an expression
Storage.DeleteWhere<Invoice>(x => x.Status == InvoiceStatus.Void);

// Mark a stream as archived
Storage.ArchiveStream(streamId);

// Permanently delete a stream and all of its events
Storage.TombstoneStream(streamId);
```

The return types are `DeleteById<T>`, `DeleteWhere<T>`, `ArchiveEventStream` and `TombstoneEventStream`.
Unlike the store-specific operations, these don't take a tenant id. They act on the session the
message is already handled in.

### Ancillary Stores

Returning one of these from a handler marked with `[Storage(typeof(IMyStore))]` appends to that
*ancillary* store rather than the application's primary one -- no extra configuration. The attribute
swaps the session the chain resolves, and these side effects follow it.

```cs
[Storage(typeof(ICritterWatchStore))]
public static AppendEvents Handle(ApproveInvoice command)
    => Storage.AppendEvents(command.Id, new InvoiceApproved(command.ApprovedBy));
```

::: tip
Appending through the event store only *queues* the work into that store's unit of work -- something
still has to commit it. Wolverine enrolls the chain in the event store's transaction for you when it
sees one of these return values, so the events commit together with any outgoing messages through the
outbox. You do not need `[Transactional]` or `AutoApplyTransactions()` for this to work.
:::

::: warning
These require an event store. An application with no Marten, Polecat, or Fisher integration fails at
bootstrapping time with an error naming the offending handler, rather than a codegen failure that
says nothing about the real mistake. If more than one event store is registered, mark the handler with
`[Storage(typeof(IYourStore))]` to say which one you mean.
:::
