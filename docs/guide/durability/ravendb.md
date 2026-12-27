# RavenDb Integration <Badge type="tip" text="3.0" />

Wolverine supports a [RavenDb](https://ravendb.net/) backed message persistence strategy
option as well as RavenDb-backed transactional middleware and saga persistence. To get started, add the `WolverineFx.RavenDb` dependency to your application:

```bash
dotnet add package WolverineFx.RavenDb
```

and in your application, tell Wolverine to use RavenDb for message persistence:

<!-- snippet: sample_bootstrapping_with_ravendb -->
<a id='snippet-sample_bootstrapping_with_ravendb'></a>
```cs
var builder = Host.CreateApplicationBuilder();

// You'll need a reference to RavenDB.DependencyInjection
// for this one
builder.Services.AddRavenDbDocStore(raven =>
{
    // configure your RavenDb connection here
});

builder.UseWolverine(opts =>
{
    // That's it, nothing more to see here
    opts.UseRavenDbPersistence();
    
    // The RavenDb integration supports basic transactional
    // middleware just fine
    opts.Policies.AutoApplyTransactions();
});

// continue with your bootstrapping...
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/RavenDbTests/DocumentationSamples.cs#L14-L36' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_bootstrapping_with_ravendb' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Also see [RavenDb's own documentation](https://ravendb.net/docs/article-page/6.0/csharp/start/guides/aws-lambda/existing-project) for bootstrapping RavenDb inside of a .NET application. 

## Aspire Integration

RavenDB has an excellent Aspire integration story. The `CommunityToolkit.Aspire.Hosting.RavenDB` package adds RavenDB to the AppHost, and `CommunityToolkit.Aspire.RavenDB.Client` registers `IDocumentStore` in DI. Since Wolverine's `UseRavenDbPersistence()` reads `IDocumentStore` from DI, it works with no extra configuration.

**AppHost** (`CommunityToolkit.Aspire.Hosting.RavenDB` NuGet):
```csharp
var ravendb = builder.AddRavenDB("ravendb")
    .AddDatabase("wolverine");

builder.AddProject<Projects.MyWorker>("worker")
    .WithReference(ravendb)
    .WaitFor(ravendb);
```

**Service project** (`CommunityToolkit.Aspire.RavenDB.Client` NuGet registers `IDocumentStore` in DI):
```csharp
var builder = Host.CreateApplicationBuilder(args);

// Registers IDocumentStore in DI — Wolverine picks it up automatically
builder.AddRavenDBClient("ravendb");

builder.UseWolverine(opts =>
{
    // That's it — UseRavenDbPersistence() reads IDocumentStore from DI
    opts.UseRavenDbPersistence();
    opts.Policies.AutoApplyTransactions();
});

await builder.Build().RunAsync();
```

## Message Persistence

The [durable inbox and outbox](/guide/durability/) options in Wolverine are completely supported with 
RavenDb as the persistence mechanism. This includes scheduled execution (and retries), dead letter queue storage 
using the `DeadLetterMessage` collection, and the ability to replay designated messages in the dead letter queue
storage.

### What Commits Together <Badge type="tip" text="7.3" />

A RavenDB session saves everything it holds in one transaction, so Wolverine puts its own documents into the
handler's `IAsyncDocumentSession`. When the transactional middleware applies, the one `SaveChangesAsync()` at the end
of the handler commits all of this together, or none of it:

* The documents your handler stored, changed or deleted
* The outgoing messages it published or cascaded, and the messages it scheduled
* The saga document, for a saga
* The `Handled` document of an `Eager` idempotency check. Before 7.3 the RavenDb transactional middleware never ran
  that check at all, so `[Transactional(IdempotencyStyle.Eager)]` and `AutoApplyTransactions(IdempotencyStyle.Eager)`
  did nothing
* The mark of the incoming envelope as `Handled`, for a message received at a durable endpoint. Before 7.3 the mark
  was saved on its own right after the handler's session, and a process that died in between left the work committed
  and the message to be run again by recovery

Moving a message to dead letter storage (and its fault messages), replaying a dead letter, and claiming a page of
envelopes in recovery are one session each, too.

The mark also works as a fence <Badge type="tip" text="7.3" />. If a node stalls in the middle of a handler while its
message is recovered and handled by another node, the stale node's save finds the message already `Handled`, and
RavenDB refuses the whole save, so none of that handler's work is committed a second time. Wolverine then discards the
message as a duplicate, just like it does on PostgreSQL. A handler with `Eager` idempotency isn't fenced off by its
own `Handled` document. Handler code you generated ahead of time with an earlier version doesn't carry the mark in its
save at all, so it gets neither the single save nor the fence until you regenerate it with `codegen write`.

Where RavenDB does not match PostgreSQL:

* **Two copies of one message at the same moment, with `Eager` idempotency.** RavenDB has no row lock to hold while
  the handler runs, so both copies can run the handler, but only one of them can commit. The other fails with a
  `ConcurrencyException`, and its retry is discarded as a duplicate. Anything your handler does outside of the session,
  like calling a web service, can happen twice.
* **Logical deduplication with `[Deduplicated]`** isn't supported, and a handler that asks for it fails at startup.
* **Multi-tenancy.** There's one RavenDB message store, not one per tenant.
* **`[Idempotent]` or `AutoApplyIdempotencyOnNonTransactionalHandlers()` on a handler without the transactional
  middleware** writes the `Handled` document after the handler finishes, on its own. That's the same with every store.

### Dead letter replay

Wolverine reserves the RavenDB subscription `WolverineDeadLetterReplay` in each database. All replicas
sharing the database should use the same message identity settings and process the same dead letters.
The subscription covers the entire dead letter collection. It does not isolate different applications.

On first use the subscription includes existing replayable messages. Later starts resume from RavenDB's
acknowledged checkpoint. Nodes with the Messaging workload participate unless they are warming up.
One worker moves batches to the inbox while the others wait for the connection to become free.
Inbox recovery then dispatches the messages to handlers.

The worker saves each inbox insert and dead letter deletion together. A replayed message comes back
into the inbox with no attempts and no scheduled time, so it runs straight away with a fresh retry
budget, the same as with the other message stores. Handlers should tolerate redelivery.

A dead letter that cannot be replayed does not hold up the rest of its batch. When its stored envelope
cannot be read, or its inbox identity is still in use (a handled message kept for idempotency, or the
same message in flight), Wolverine logs it, leaves it in the dead letter queue and clears its
`Replayable` flag. Once the problem is fixed, mark it for replay again.

The worker retries every other failure with a growing delay: a batch that fails to save, RavenDB being
unreachable, or the subscription being deleted or disabled while the host runs. A deleted subscription
is created again. None of these stop replay until the host restarts.

Wolverine leaves a disabled subscription disabled. When the reserved name has a different query or
archive policy, Wolverine logs an error and skips replay rather than overwriting the subscription, since
the name may belong to something else and two Wolverine versions would otherwise keep rewriting it.
Neither fails host startup. The worker keeps checking, so replay starts on its own once the subscription
is enabled, corrected or deleted in RavenDB Studio. While it waits, and while it retries a failure, the
RavenDB durability agent's health check reports Degraded. `RavenDbDeadLetterReplayHealth` is registered
in the container and can also be added as a health check of its own. If someone advanced the
checkpoint past a message, clear its `Replayable` flag, save the change, then mark the message for
replay again.

Retries, and the RavenDB subscription worker itself, can be tuned:

```cs
opts.ConfigureRavenDbDeadLetterReplay(replay =>
{
    // The first retry waits this long, doubling up to MaxRetryDelay
    replay.RetryDelay = 5.Seconds();
    replay.MaxRetryDelay = 1.Minutes();

    // The worker reconnects on its own for MaxErroneousPeriod before handing a failure to Wolverine
    replay.ConfigureWorker = worker => worker.MaxDocsPerBatch = 100;
});
```

Versions before 7.2 created a new unnamed subscription on every host start. Once every host runs 7.2 or
later, opt in to removing them at startup:

```cs
opts.ConfigureRavenDbDeadLetterReplay(replay => replay.RemoveLegacySubscriptionsOnStartup = true);
```

or remove them on demand with `await documentStore.RemoveLegacyWolverineReplaySubscriptionsAsync()`.
Either deletes only subscriptions whose query is Wolverine's replay query, whose name is not
`WolverineDeadLetterReplay`, and that have no connected client, so an old host still running keeps its
subscription.

## Saga Persistence

The RavenDb integration can serve as a [Wolverine Saga persistence mechanism](/guide/durability/sagas). The only limitation is that
your `Saga` types can _only_ use strings as the identity for the `Saga`. 

<!-- snippet: sample_ravendb_saga -->
<a id='snippet-sample_ravendb_saga'></a>
```cs
public class Order : Saga
{
    // Just use this for the identity
    // of RavenDb backed sagas
    public string Id { get; set; } = null!;

    // Handle and Start methods...
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/RavenDbTests/DocumentationSamples.cs#L40-L50' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_ravendb_saga' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

There's nothing else to do, if RavenDb integration is applied to your Wolverine, it's going to kick in
for saga persistence as long as your `Saga` type has a string identity property.

## Transactional Middleware

::: warning
The RavenDb transactional middleware **only** supports the RavenDb `IAsyncDocumentSession` service
:::

The normal configuration options for transactional middleware in Wolverine apply to the RavenDb backend, so either
mark handlers explicitly with `[Transactional]` like so:

<!-- snippet: sample_using_transactional_with_raven -->
<a id='snippet-sample_using_transactional_with_raven'></a>
```cs
public class CreateDocCommandHandler
{
    [Transactional]
    public async Task Handle(CreateDocCommand message, IAsyncDocumentSession session)
    {
        await session.StoreAsync(new FakeDoc { Id = message.Id });
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/RavenDbTests/DocumentationSamples.cs#L58-L68' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_transactional_with_raven' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or if you choose to do this more conventionally (which folks do tend to use quite often):

```csharp
        builder.UseWolverine(opts =>
        {
            // That's it, nothing more to see here
            opts.UseRavenDbPersistence();
            
            // The RavenDb integration supports basic transactional
            // middleware just fine
            opts.Policies.AutoApplyTransactions();
        });
```

and the transactional middleware will kick in on any message handler or HTTP endpoint that uses
the RavenDb `IAsyncDocumentSession` like this handler signature:

<!-- snippet: sample_raven_using_handler_for_auto_transactions -->
<a id='snippet-sample_raven_using_handler_for_auto_transactions'></a>
```cs
public class AlternativeCreateDocCommandHandler
{
    // Auto transactions would kick in just because of the dependency
    // on IAsyncDocumentSession
    public async Task Handle(CreateDocCommand message, IAsyncDocumentSession session)
    {
        await session.StoreAsync(new FakeDoc { Id = message.Id });
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/RavenDbTests/DocumentationSamples.cs#L70-L81' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_raven_using_handler_for_auto_transactions' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The transactional middleware will also be applied for any usage of the `RavenOps` [side effects](/guide/handlers/side-effects) model
for Wolverine's RavenDb integration:

<!-- snippet: sample_using_ravendb_side_effects -->
<a id='snippet-sample_using_ravendb_side_effects'></a>
```cs
public record RecordTeam(string Team, int Year);

public static class RecordTeamHandler
{
    public static IRavenDbOp Handle(RecordTeam command)
    {
        return RavenOps.Store(new Team { Id = command.Team, YearFounded = command.Year });
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/RavenDbTests/transactional_middleware.cs#L50-L61' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_ravendb_side_effects' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## System Control Queues

Wolverine uses a "control queue" for low latency communication between running nodes to coordinate
[agent assignments](/guide/durability/leadership-and-troubleshooting) such as leader election and exclusive
listeners when running in the `Balanced` durability mode. The RavenDb integration
ships with a **native, database-backed control queue** that requires no additional configuration -- 
simply calling `opts.UseRavenDbPersistence()` (as shown at the top of this page) is enough.

When running in `Balanced` mode (the default), Wolverine automatically registers a RavenDb-backed control
endpoint that stores inter-node control messages in a `ControlMessages` collection. Each node polls for
messages targeted at its own node id, dispatches them, and deletes them once handled. Control messages are
also given a short expiration as a safety net for undelivered messages.

::: tip
The native control queue is only activated when the durability mode is `Balanced` and you have not already
supplied a different node control endpoint (see below). It is not used in `Solo`, `Serverless`, or
`MediatorOnly` modes, which do not require inter-node coordination.
:::

If you would rather use an external messaging broker for the control queue, you can still opt into that.
For example, with Azure Service Bus:

<!-- snippet: sample_enabling_azure_service_bus_control_queues -->
<a id='snippet-sample_enabling_azure_service_bus_control_queues'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    // One way or another, you're probably pulling the Azure Service Bus
    // connection string out of configuration
    var azureServiceBusConnectionString = builder
        .Configuration
        .GetConnectionString("azure-service-bus")!;

    // Connect to the broker in the simplest possible way
    opts.UseAzureServiceBus(azureServiceBusConnectionString)
        .AutoProvision()
        
        // This enables Wolverine to use temporary Azure Service Bus
        // queues created at runtime for communication between
        // Wolverine nodes
        .EnableWolverineControlQueues();

});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureServiceBus.Tests/DocumentationSamples.cs#L499-L521' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_enabling_azure_service_bus_control_queues' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For local development, there is also an option to let Wolverine just use its TCP transport
as a control endpoint with this configuration option:

```csharp
WolverineOptions.UseTcpForControlEndpoint();
```


In the option above, Wolverine is just looking for an unused port, and assigning that found port
as the listener for the node being bootstrapped. 

## RavenOps Side Effects

The `RavenOps` static class can be used as a convenience for RavenDb integration with Wolverine:

<!-- snippet: sample_ravenops -->
<a id='snippet-sample_ravenops'></a>
```cs
/// <summary>
/// Side effect helper class for Wolverine's integration with RavenDb
/// </summary>
public static class RavenOps
{
    /// <summary>
    /// Store a new RavenDb document
    /// </summary>
    /// <param name="document"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public static IRavenDbOp Store<T>(T document) => new StoreDoc<T>(document);

    /// <summary>
    /// Delete this document in RavenDb
    /// </summary>
    /// <param name="document"></param>
    /// <returns></returns>
    public static IRavenDbOp DeleteDocument(object document) => new DeleteByDoc(document);

    /// <summary>
    /// Delete a RavenDb document by its id
    /// </summary>
    /// <param name="id"></param>
    /// <returns></returns>
    public static IRavenDbOp DeleteById(string id) => new DeleteById(id);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Wolverine.RavenDb/IRavenDbOp.cs#L36-L65' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_ravenops' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See the Wolverine [side effects](/guide/handlers/side-effects) model for more information.

This integration also includes full support for the [storage action side effects](/guide/handlers/side-effects.html#storage-side-effects)
model when using RavenDb with Wolverine. 

## Entity Attribute Loading

The RavenDb integration is able to completely support the [Entity attribute usage](/guide/handlers/persistence.html#automatically-loading-entities-to-method-parameters).






## Inbox recovery

A live node can lose track of a durable local message after it commits the inbox document. By default,
Wolverine releases an owned `Incoming` document once its `LastOwnershipAt` timestamp is at least one hour old.
The normal polling and queue capacity rules determine when a receiver claims and delivers it.
Receiver heartbeats refresh queued and executing messages in batches roughly every third of the timeout.
At the default, that costs about one write per held document every 20 minutes, plus a single-row indexed query per recovery poll.
Shorter timeouts increase the write rate.

Set `opts.Durability.InboxStaleTime = null` on long-running hosts to turn off both the sweep and heartbeats.
`RestoreV6Defaults()` also disables them unless you explicitly set a timeout. For a rolling upgrade, disable
the sweep on all hosts first, upgrade every receiver, then enable it together. Older receivers can claim a
timestamped document without refreshing it. An owned legacy document with a missing or null timestamp
remains eligible for node removal recovery. A heartbeat or a new claim starts its clock.

<!-- Jeremy to review -->
### The ownership clock runs on the RavenDB server <Badge type="tip" text="7.5" />

`LastOwnershipAt` is written and compared on the RavenDB server's clock, never on a host's application clock, the
same way the relational message stores keep their stale clocks on the database's clock. The save that stores an
owned message, a claim, a scheduled message's promotion, a reassignment and a heartbeat all stamp the server's
current time in a patch that runs on the server. The sweep reads the server's time back in its first query, and the
patch that releases a message checks the timestamp again against the server's clock when it runs. A host whose
clock runs hours ahead can't release messages early, and a host whose clock runs behind doesn't start its clocks
already old. `DurabilitySettings.Clock` still decides when a scheduled message is due.

In a cluster, each patch takes the time of the node that runs it, so keep the RavenDB nodes' clocks synchronized,
and allow for slow saves and heartbeat interruptions when you pick the timeout. The
[serverless pass](/guide/serverless) has its own five-minute default and no receiver heartbeat.
RavenDB change vectors guard updates on one server. They cannot exclude concurrent work on divergent replicas.
Delivery remains at least once, so handlers should tolerate repeats.

<!-- Jeremy to review -->
### The inbox ownership index <Badge type="tip" text="7.5" />

The sweep, and the inbox recovery of a [serverless pass](/guide/serverless), filter and sort on `LastOwnershipAt`.
They run against a static index, `Wolverine/IncomingMessages/ByOwnership`, rather than an auto index. Left to an
auto index, the first of those queries after an upgrade would have RavenDB merge the collection's auto index into a
new one and index the whole `IncomingMessages` collection again, while the recovery queries wait for non-stale
results.

Wolverine deploys the index with the rest of its message storage: at startup unless
`AutoBuildMessageStorageOnStartup` is `None`, or through `resources setup` / `IHost.SetupResources()`. If neither has
run, the first query that needs it deploys it. A static index still builds once when it's first deployed, over
every document in the collection, but its definition is known up front and doesn't change under the queries. Until
it catches up, the sweep sees fewer candidates and a serverless pass waits for it. On a large inbox, deploy it before
the hosts that query it roll out, for example with `new IncomingMessagesByOwnership().ExecuteAsync(store)`.

Deploying a static index takes database admin access. If the application doesn't have it, Wolverine uses the index
when someone else deployed it, and otherwise logs a warning and falls back to an auto index.
