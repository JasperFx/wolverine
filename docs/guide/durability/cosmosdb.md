# CosmosDb Integration

Wolverine supports an [Azure CosmosDB](https://learn.microsoft.com/en-us/azure/cosmos-db/) backed message persistence strategy
option as well as CosmosDB-backed transactional middleware and saga persistence. To get started, add the `WolverineFx.CosmosDb` dependency to your application:

```bash
dotnet add package WolverineFx.CosmosDb
```

and in your application, tell Wolverine to use CosmosDB for message persistence:

```cs
var builder = Host.CreateApplicationBuilder();

// Register CosmosClient with DI
builder.Services.AddSingleton(new CosmosClient(
    "your-connection-string",
    new CosmosClientOptions
    {
        // Required if you use CosmosDB saga persistence. See "Serializer Configuration" below
        SerializerOptions = new CosmosSerializationOptions
        {
            PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase
        }
    }
));

builder.UseWolverine(opts =>
{
    // Tell Wolverine to use CosmosDB, specifying the database name
    opts.UseCosmosDbPersistence("your-database-name");

    // The CosmosDB integration supports basic transactional
    // middleware just fine
    opts.Policies.AutoApplyTransactions();
});
```

## Serializer Configuration

::: warning
If you use CosmosDB **saga persistence**, the `CosmosClient` you register **must** be configured to camel
case its property names. Wolverine refuses to start otherwise.
:::

CosmosDB rejects any document that does not carry a lowercase `id` property. The CosmosDB SDK's default
serializer writes .NET property names verbatim, so a saga with the usual PascalCase `Id` is serialized as
`"Id"` -- and CosmosDB will not store it. Tell the client to camel case its property names:

```cs
var client = new CosmosClient("your-connection-string", new CosmosClientOptions
{
    SerializerOptions = new CosmosSerializationOptions
    {
        PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase
    }
});
```

Skip this and the first saga persist fails with:

```
400 Bad Request: The input content is invalid because the required properties - 'id; ' - are missing
```

Worse, because the saga was never stored, every follow-up message for that saga then fails with an
[`UnknownSagaException`](/errors/unknown-saga-exception) -- which looks like an unrelated bug and sends you looking in the wrong place.

To keep that from ever reaching production, Wolverine checks the registered `CosmosClient` at startup: it
serializes a probe instance of each saga with the client's own serializer, and throws an actionable
`InvalidOperationException` naming the offending saga types if the resulting document would have no `id`.
Applications that use CosmosDB only for message persistence are unaffected -- every document Wolverine
writes itself already carries an explicit `id` mapping -- and start regardless of the naming policy.

If you would rather not change the naming policy for the whole client, map the saga's identity member onto
the document id yourself instead:

```cs
public class OrderSaga : Saga
{
    // The SDK's default serializer is Newtonsoft based, so use Newtonsoft's [JsonProperty] here. A
    // System.Text.Json [JsonPropertyName] only has an effect if you also register a System.Text.Json
    // based CosmosSerializer on the client
    [JsonProperty("id")]
    public string Id { get; set; }

    // ... rest of the saga
}
```

The same rule applies to any of your own documents that Wolverine writes for you through
[`ICosmosDbOp`](#storage-side-effects-icosmosdbop) or the [transactional middleware](#transactional-middleware):
they need a lowercase `id` in the JSON too, whether from camel casing or an explicit mapping.

## Aspire Integration

The cleanest way to integrate Wolverine with .NET Aspire for Cosmos DB is via the `Aspire.Azure.Data.Cosmos` client NuGet, which registers a `CosmosClient` in DI. Wolverine's `UseCosmosDbPersistence()` reads `CosmosClient` from DI automatically.

**AppHost** (`Aspire.Hosting.Azure.CosmosDB` NuGet):
```csharp
var cosmos = builder.AddAzureCosmosDB("cosmos")
    .AddCosmosDatabase("wolverine");

builder.AddProject<Projects.MyWorker>("worker")
    .WithReference(cosmos)
    .WaitFor(cosmos);
```

**Service project** (`Aspire.Azure.Data.Cosmos` NuGet registers `CosmosClient` in DI):
```csharp
using Azure.Identity;

var builder = Host.CreateApplicationBuilder(args);

// Aspire.Azure.Data.Cosmos reads the connection from configuration and
// registers CosmosClient in DI — Wolverine picks it up automatically
builder.AddAzureCosmosClient("cosmos", configureClientOptions: options =>
{
    // Aspire builds the client for you, so this is where saga persistence gets its
    // camel casing. See "Serializer Configuration" above
    options.SerializerOptions = new CosmosSerializationOptions
    {
        PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase
    };
});

builder.UseWolverine(opts =>
{
    opts.UseCosmosDbPersistence("wolverine");
    opts.Policies.AutoApplyTransactions();
});

await builder.Build().RunAsync();
```

For local development with the Cosmos DB emulator, Aspire automatically wires up the emulator endpoint when you call `.RunAsEmulator()` in the AppHost:

```csharp
var cosmos = builder.AddAzureCosmosDB("cosmos")
    .RunAsEmulator()
    .AddCosmosDatabase("wolverine");
```

## Container Setup

Wolverine uses a single CosmosDB container, named `wolverine` by default, with a partition key path of
`/partitionKey`. The container is automatically created during database migration if it does not exist, but the
database it lives in is not: create the database ahead of time.

All Wolverine document types are stored in the same container, differentiated by a `docType` field:
- `incoming` - Incoming message envelopes
- `outgoing` - Outgoing message envelopes
- `deadletter` - Dead letter queue messages
- `node` - Node registration documents
- `node-record` - Node event history records
- `node-sequence` - Node number assignment
- `agent-assignment` - Agent assignment documents
- `agent-restriction` - Agent restriction documents
- `lock` - Distributed lock documents
- `control-message` - Wolverine's internal control messages between nodes

### How Incoming Envelopes Are Partitioned

Cosmos DB only enforces a document id as unique *within one logical partition*, so the partition key Wolverine picks for
an incoming envelope document decides what the inbox can recognize as a duplicate. Wolverine follows your
[message identity](/guide/durability/#message-identity) setting here:

* Under the default `MessageIdentity.IdOnly`, an incoming envelope document is partitioned by the message's identity, so
  every message gets its own logical partition. The same message id received at two different addresses is the same
  message, and Cosmos DB rejects the second copy as a duplicate just like the relational message stores do. As a bonus,
  that spreads the inbox evenly across partitions
* Under `MessageIdentity.IdAndDestination`, the destination is part of the message identity, so the incoming envelope
  documents are partitioned by destination

::: info
Versions of Wolverine before 6.51 partitioned every incoming envelope document by its destination. If you're upgrading
with messages still sitting in the inbox, you don't need to do anything. Wolverine still finds, updates, and deletes
those older documents where they are, and they drain away through normal processing. The one gap while they do is that a
redelivery of one of those older messages isn't rejected when it's stored. The new copy is written to the new partition,
the older document is still sitting in its destination partition, and Cosmos DB only sees a conflict within the same
partition.
:::

### Several Applications in One Database <Badge type="tip" text="6.45" />

The container is the unit of clustering. The node registry, leadership, agent assignments and the single
durability agent all live in it, so **every application pointed at the same container joins one Wolverine
cluster**. That durability agent fires due scheduled messages and recovers the envelopes of dead nodes into the
local queues of whichever node holds it, and nothing stops that node belonging to a different application. If it
has no handler for the message, the message is acknowledged and lost.

Give each application its own container with `UseContainer()`. They can still share the database, and its
throughput:

<!-- snippet: sample_cosmos_use_own_container -->
<a id='snippet-sample_cosmos_use_own_container'></a>
```cs
// Shares the database with other applications, but keeps a container - and so a Wolverine
// cluster - of its own
opts.UseCosmosDbPersistence("your-database-name", cosmos =>
{
    cosmos.UseContainer("wolverine-orders");
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/CosmosDbTests/DocumentationSamples.cs#L50-L59' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_cosmos_use_own_container' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wolverine creates the named container on startup in the same way. It does not move existing documents, so
envelopes and sagas already in the old container are not read from the new one -- switch while there is nothing
in flight.

## Message Persistence

The [durable inbox and outbox](/guide/durability/) options in Wolverine are completely supported with
CosmosDB as the persistence mechanism. This includes scheduled execution (and retries), dead letter queue storage,
and the ability to replay designated messages in the dead letter queue storage.

### What Commits Together <Badge type="tip" text="7.3" />

Nothing, really. A CosmosDB transactional batch only covers one partition key, and your handler's documents, the
inbox, the outbox and the dead letter queue are in different partitions. So every write is its own operation, and
Wolverine orders them so that a failure in between causes a duplicate rather than a lost message wherever it can.
Your handlers on CosmosDB need to be idempotent. Here's what you can count on:

* **The durable inbox.** The incoming envelope is created, not upserted, so a redelivery of the same message is
  recognized as a duplicate, even two copies at the same moment.
* **`Eager` idempotency is a claim on a lease.** Before 7.3 the CosmosDB transactional middleware never ran this
  check at all, so `[Transactional(IdempotencyStyle.Eager)]` and `AutoApplyTransactions(IdempotencyStyle.Eager)` did
  nothing. Now the check creates a *claim* on the message before your handler runs, held for
  `DurabilitySettings.IdempotencyLease` (five minutes by default). When the handler commits, the claim becomes the
  `Handled` record, and when it fails, the claim is given back so the retry runs. A copy of the message that arrives
  while the claim is held, even at the same moment, isn't run alongside it and isn't thrown away either: it's retried
  once the lease runs out. By then the first attempt has either committed, and the copy is discarded as the duplicate
  it is, or its process died, and the copy takes the claim over and runs. So a process that dies in the middle of a
  handler costs that message one lease of waiting, not the message.
* **The outbox is written at the commit.** Outgoing and scheduled messages are held in memory while your handler runs
  and written once its own writes are done, right before they're sent, and before the claim becomes `Handled`. A
  process that dies before then leaves nothing to send. One that dies between your handler's writes and the outbox
  writes leaves the message to be delivered again, so your handler runs again and publishes them then.
* **Marking the message handled** at a durable endpoint happens after your handler finishes. If the process dies in
  between, recovery runs the handler again.
* **Changes to an inbox document** (a retry being scheduled, a node's messages being released, the mark as handled)
  only replace the document as it was read, by its ETag (7.3). Before that, a mark as `Handled` from another node that
  landed in between was overwritten, and the message ran again.
* **Dead letters.** Moving a message to dead letter storage writes the dead letter first and deletes the inbox
  document second, and a replay writes the inbox document first and deletes the dead letter second. A failure in
  between leaves the message in both places.
* **Sagas.** The saga document is written with optimistic concurrency, but separately from the outbox and the inbox.
* **Logical deduplication with `[Deduplicated]`** isn't supported, and a handler that asks for it fails at startup.
* **Multi-tenancy.** There's one CosmosDB message store, not one per tenant.

The lease is a trade-off. Too short, and a copy of a slow handler that's still running is let through as though the
first attempt had died, so the work runs twice. Too long, and a message whose process died waits that much longer to be
handled. Set it comfortably above your slowest handler:

```cs
opts.Durability.IdempotencyLease = 2.Minutes();
```

Wolverine turns on time to live for its container (`DefaultTimeToLive = -1`, so nothing else expires) so that CosmosDB
can remove a claim no copy ever came back for. A container that Wolverine isn't allowed to change keeps those claims,
which is harmless: a claim's lease is judged by the expiry written on it, not by when CosmosDB removes it.

## Saga Persistence

The CosmosDB integration can serve as a [Wolverine Saga persistence mechanism](/guide/durability/sagas). The only limitation is that
all saga identity values must be `string` types. The saga id is used as the CosmosDB document id.

Because it is the document id, the saga's identity member has to serialize as the lowercase `id` CosmosDB
requires -- which means the registered `CosmosClient` needs the camel case naming policy described in
[Serializer Configuration](#serializer-configuration). Wolverine enforces this at startup.

### Saga Partitioning <Badge type="tip" text="6.19" />

By default, **every saga in your application shares a single logical partition**. A saga is your own class, so
nothing writes the container's `/partitionKey` property into it, and CosmosDB puts a document with no partition
key value into one "undefined" partition. Wolverine reads and writes sagas there consistently, so this works -- 
but a CosmosDB logical partition is capped at **20 GB** and **10,000 RU/s**, and that cap therefore applies to
your application's entire saga workload no matter how far the container itself is scaled out. The symptom, if
you reach it, is 429 throttling that does *not* improve when you add RU/s, because the limit is per logical
partition rather than per container.

Opt into a partition per saga, keyed by the saga id, with `PartitionSagasById()`:

<!-- snippet: sample_cosmos_partition_sagas_by_id -->
<a id='snippet-sample_cosmos_partition_sagas_by_id'></a>
```cs
opts.UseCosmosDbPersistence("your-database-name", cosmos =>
{
    // Each saga document gets its own logical partition, keyed by the saga id
    cosmos.PartitionSagasById();
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/CosmosDbTests/DocumentationSamples.cs#L16-L24' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_cosmos_partition_sagas_by_id' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With this on, Wolverine stamps `partitionKey` = the saga id onto the document as it writes it, so loading,
updating and deleting a saga is a single-partition point operation -- the access pattern CosmosDB is at its best
on -- and sagas spread across every physical partition the container has.

::: warning
This changes **where a saga document lives**, so it is opt in rather than the default. Saga documents written
before you turned it on stay in the undefined partition, where a point read keyed on the saga id will not find
them: an in-flight saga would look like it had never been started. Turn it on for a new application, or migrate
your existing saga documents first.
:::

Migrating means rewriting each existing saga document with its partition key, then removing the copy in the
undefined partition. Wolverine deliberately does not do this for you: saga documents carry no `docType`
discriminator, so nothing in the container distinguishes them from the documents your own code and
`Storage.Store()` side effects put in that same undefined partition, and a blanket migration would re-home
those too. Only your application knows which documents are its sagas -- for example, by saga id:

<!-- snippet: sample_cosmos_migrate_saga_to_its_own_partition -->
<a id='snippet-sample_cosmos_migrate_saga_to_its_own_partition'></a>
```cs
public static async Task MigrateSagaAsync(Container container, string sagaId)
{
    // The legacy copy, in the undefined partition
    var response = await container.ReadItemAsync<JObject>(sagaId, PartitionKey.None);
    var document = response.Resource;

    document["partitionKey"] = sagaId;

    await container.UpsertItemAsync(document, new PartitionKey(sagaId));
    await container.DeleteItemAsync<JObject>(sagaId, PartitionKey.None,
        new ItemRequestOptions { IfMatchEtag = response.ETag });
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/CosmosDbTests/DocumentationSamples.cs#L28-L43' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_cosmos_migrate_saga_to_its_own_partition' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Run it with the application's saga traffic stopped, so that nothing writes a new revision of the legacy document
between the copy and the delete.

### Optimistic Concurrency

Saga writes are protected by optimistic concurrency. Wolverine captures the document's `ETag` when it reads the saga
and passes it back as an `IfMatchEtag` on the subsequent write, so updating (or deleting, when the saga completes)
a saga is a compare-and-swap rather than a blind upsert. If another message changed the same saga in between,
CosmosDB rejects the write with a `412 Precondition Failed` and Wolverine raises a [`SagaConcurrencyException`](/errors/saga-concurrency-exception).
Without this, two messages for one saga id arriving at the same time on two nodes would both read the same
revision and the slower write would silently overwrite the faster one.

Starting a saga is protected the same way. A new saga has no `ETag` to compare against, so Wolverine writes it
with a conditional create instead of an upsert. If a saga with that id already exists, CosmosDB rejects the
create with a `409 Conflict` and Wolverine raises a `SagaConcurrencyException`, so a duplicate start message can
no longer overwrite a saga that is already running. That covers both a message that only starts a saga and a
`StartOrHandle` message whose load found nothing because another node was starting the same saga at the same
moment. With a retry policy, the retry finds the saga the other message created and handles it as an existing
saga. Marten, Azure Blob Storage and Amazon S3 reject a duplicate start the same way.

`Insert<T>` return values, `Storage.Store()`/`Storage.Insert()` storage actions and `CosmosDbOps.Store()` are
explicit "write this document" side effects rather than saga starts, so they remain upserts.

Because a concurrency violation just means "you read a stale copy, go read it again", the usual response is to
retry the message -- the retry re-reads the saga and re-applies the change against the current state:

```cs
opts.Policies.OnException<SagaConcurrencyException>().RetryTimes(3);
```

If you do not configure a policy for it, `SagaConcurrencyException` is treated like any other unhandled exception
and the message will eventually be moved to the dead letter queue.

## Transactional Middleware

Wolverine's CosmosDB integration supports [transactional middleware](/guide/durability/marten/transactional-middleware)
using the CosmosDB `Container` type. When using `AutoApplyTransactions()`, Wolverine will automatically detect
handlers that use `Container` and apply the transactional middleware.

## Storage Side Effects (ICosmosDbOp)

Use `ICosmosDbOp` as return values from handlers for a cleaner approach to CosmosDB operations:

```cs
public static class MyHandler
{
    public static ICosmosDbOp Handle(CreateOrder command)
    {
        var order = new Order { id = command.Id, Name = command.Name };
        return CosmosDbOps.Store(order);
    }
}
```

Available side effect operations:
- `CosmosDbOps.Store<T>(document)` - Upsert a document
- `CosmosDbOps.Delete(id, partitionKey)` - Delete a document by id and partition key

## Entity Attribute Loading

The CosmosDb integration supports the [Entity attribute usage](/guide/handlers/persistence.html#automatically-loading-entities-to-method-parameters)
for both message handlers and HTTP endpoints. The identity is always a `string`, and the document is read by its `id`
from the "undefined" partition, which is where a document with no `partitionKey` value of its own lands when it's
written through `CosmosDbOps.Store()` or the storage side effects. A document that does carry a `partitionKey` value
lives in that partition instead, and `[Entity]` will not find it.

## Outbox Pattern

You can use the `ICosmosDbOutbox` interface to combine CosmosDB operations with outgoing messages
in a single logical transaction:

```cs
public class MyService
{
    private readonly ICosmosDbOutbox _outbox;

    public MyService(ICosmosDbOutbox outbox)
    {
        _outbox = outbox;
    }

    public async Task DoWorkAsync(Container container)
    {
        _outbox.Enroll(container);

        // Send messages through the outbox
        await _outbox.SendAsync(new MyMessage());

        // Flush outgoing messages
        await _outbox.SaveChangesAsync();
    }
}
```

## Dead Letter Queue Management

Dead letter messages are stored in the same CosmosDB container with `docType = "deadletter"` and can be
managed through the standard Wolverine dead letter queue APIs. Messages can be marked as replayable and
will be moved back to the incoming queue.

## Distributed Locking

The CosmosDB integration implements distributed locking using document-based locks with ETag-based
optimistic concurrency. Lock documents have a 5-minute expiration time and are automatically
reclaimed if a node fails to renew them.
