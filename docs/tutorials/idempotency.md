# Idempotency in Messaging

::: tip
Wolverine's built in idempotency detection can only be used in conjunction with configured envelope storage.
:::

Wolverine should never be trying to publish or process the exact same message at the same endpoint more than once,
but it's an imperfect world and things can go weird in real life usage. Assuming that you have some sort of [message storage](/guide/durability/) enabled,
Wolverine can use its transactional inbox support to enforce message idempotency.

As usual, we're going to reach for the EIP book and what they described as an [Idempotent Receiver](https://www.enterpriseintegrationpatterns.com/patterns/messaging/IdempotentReceiver.html):

> Design a receiver to be an Idempotent Receiver--one that can safely receive the same message multiple times.

In practical terms, this means that Wolverine is able to use its incoming message storage to "know" whether it has
already processed an incoming message and discard any duplicate message with the same Wolverine message id that *somehow, some way*
manages to arrive twice from an external transport. The mechanism is a little bit different depending on the [Wolverine listening endpoint
mode](/guide/runtime#endpoint-types), but it's always keying off the message id assigned by Wolverine.

::: warning
That protects you from the *same message* being delivered twice. It does nothing about two *different* messages that mean the same thing, like when a user clicks a button twice.
See [The Same Request, Sent Twice](#the-same-request-sent-twice) for that.
:::

Here's a handler to use as the example for the rest of this page:

<!-- snippet: sample_idempotency_transactional_handler -->
<a id='snippet-sample_idempotency_transactional_handler'></a>
```cs
public record RecordPayment(Guid PaymentId, decimal Amount);

public static class RecordPaymentHandler
{
    public static int Calls;

    // This handler uses Marten, so Wolverine's transactional middleware is applied.
    // The idempotency check is part of that same transaction
    public static void Handle(RecordPayment command, IDocumentSession session)
    {
        Calls++;
        session.Store(new Payment { Id = command.PaymentId, Amount = command.Amount });
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Idempotency/Payments.cs#L14-L29' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_idempotency_transactional_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

When the same `RecordPayment` message is delivered a second time, Wolverine discards it and the handler runs only once. That's automatic at a `Durable` endpoint,
and something you opt into at the other kinds, as explained below.

## Receiving One Message at Several Endpoints

You might be pursuing a [modular monolith architecture](/tutorials/modular-monolith) where you might be expecting the same identified
message to arrive and be processed separately in separate endpoints. In that case, use this setting:

<!-- snippet: sample_configuring_message_identity_to_use_id_and_destination -->
<a id='snippet-sample_configuring_message_identity_to_use_id_and_destination'></a>
```cs
var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "receiver2");
        
        // This setting changes the internal message storage identity
        opts.Durability.MessageIdentity = MessageIdentity.IdAndDestination;
    })
    .StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/SqlServerTests/Persistence/SqlServerMessageStore_with_IdAndDestination_Identity.cs#L54-L65' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_message_identity_to_use_id_and_destination' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It means that the uniqueness is the message id + the endpoint destination, which Wolverine stores as a `Uri` string in the 
various envelope storage databases. In all cases, Wolverine simply detects a [primary key](https://en.wikipedia.org/wiki/Primary_key) violation on the incoming envelope
storage to "know" that the message has already been handled. 

::: warning
Under `Durability.EnableInboxPartitioning` on PostgreSQL the primary key includes `status`, so re-inserting
the identity of a row sitting in the `handled` partition raises no violation. The insert checks the `handled`
partition itself instead and reports the same duplicate, except for a redelivery stored at the very moment the
first copy is being marked handled. See [PostgreSQL](/guide/durability/postgresql).
:::

::: info
There are built in error policies in Wolverine to automatically [discard](/guide/handlers/error-handling#discarding-messages) any message that is determined to be a duplicate.
This is done through exception filters and matching based on exceptions thrown by the underlying message storage database, and there's
certainly a chance you *might* have to occasionally help Wolverine out with more exception filter rules to discard these messages
that can never be successfully processed.
:::

## In Durable Endpoints

Idempotency checking is turned on by default with `Durable` endpoints. When messages are received at a `Durable` endpoint, 
this is the sequence of steps:

1. The Wolverine listener creates the Wolverine `Envelope` for the incoming message
2. The Wolverine listener will try to insert the new incoming `Envelope` into the transactional inbox storage
3. If the `IMessageStore` for the system throws a `DuplicateIncomingEnvelopeException` on that operation, that's a duplicate, so Wolverine logs that
   and discards that message by "ack-ing" the message broker (that's a little different based on the actual underlying message transport technology)
4. Assuming the message is correctly stored in the inbox storage, Wolverine "acks" the message with the broker and puts the message into the in memory channel
   for processing
5. With at least the Marten or EF Core transactional middleware support, Wolverine will try to update the storage for the current message
   with the status `Handled` as part of the message handling transaction. RavenDB does this too from 7.3 on, in the handler's own
   `SaveChangesAsync()`. CosmosDB can't, so a handler on CosmosDB that finished just before its process died runs again
6. If the envelope was not previously marked as `Handled`, the Wolverine listener will try to mark the stored message as `Handled` after the message
   completely succeeds

Also see [Handled Message Retention](#handled-message-retention).

## Buffered or Inline Endpoints

::: tip
The idempotency checking is only possible within message handlers that have the transactional middleware applied.
:::

::: info
For `Buffered` or `Inline` endpoints, Wolverine is **only** storing metadata about the message and not the actual message body
or `Envelope`. It's just enough information to feed the idempotency checks and to satisfy expected database data constraints.
:::

Idempotency checking within message handlers executing within `Buffered` or more likely `Inline` listeners will require
you to "opt in." First though, the idempotency check in this case can be done in one of two modes:

1. `Eager`: just means that Wolverine will apply some middleware around the handler such that it checks for, and claims, a skeleton placeholder in the transactional inbox storage *before* your handler runs
2. `Optimistic`: Wolverine would try to insert the skeleton message information as part of the message handling transaction to try to avoid extra database round trips

::: info
The `Eager` placeholder is written into the **same** transaction as your handler's own work, so it commits or rolls back right
along with everything else. That matters more than it sounds. A failed attempt leaves nothing behind, and only an attempt that really
committed makes the next copy a duplicate.

Marten goes one step further and takes the placeholder row as soon as the check runs, so a second copy of the same message arriving
at the same moment waits on the first one rather than running alongside it. Polecat, Fisher, and EF Core in `Lightweight` mode can't
open their transaction that early, so two copies landing at exactly the same moment can both run the handler, but only one of them
can commit.
:::

`IdempotencyStyle.Optimistic` currently behaves exactly like `IdempotencyStyle.Eager` with every persistence tool, so treat the two as one option.

`Eager` is also the mode you actually want in most cases: if your message handler involves a web service call to an external
system or really any kind of action that potentially makes state changes outside of the current transaction, the check has to
happen before the handler runs.

With all of that being said, you can either opt into the idempotency checks one at a time with an overload of the `[Transactional]`
attribute like this:

<!-- snippet: sample_using_explicit_idempotency_on_single_handler -->
<a id='snippet-sample_using_explicit_idempotency_on_single_handler'></a>
```cs
[Transactional(IdempotencyStyle.Eager)]
public static void Handle(DoSomething msg)
{
    
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Configuration/configuring_idempotency_style.cs#L110-L117' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_explicit_idempotency_on_single_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or you can use an overload of the auto apply transactions policy:

<!-- snippet: sample_setting_default_idempotency_check_level -->
<a id='snippet-sample_setting_default_idempotency_check_level'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Policies.AutoApplyTransactions(IdempotencyStyle.Eager);
    })
    .StartAsync(cancellationToken: TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Configuration/configuring_idempotency_style.cs#L40-L48' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_setting_default_idempotency_check_level' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
The idempotency check and the process of marking an incoming envelope are themselves "idempotent" within Wolverine
to keep Wolverine from making unnecessary database calls.
:::

### On RavenDB and CosmosDB <Badge type="tip" text="7.3" />

RavenDB saves the `Eager` placeholder in the same `SaveChangesAsync()` as your handler's session, along with the
outgoing messages and, from 7.3 on, the mark of a durable endpoint's message as `Handled`. Like Polecat and Fisher, it
can't hold a lock on the placeholder while your handler runs, so two copies landing at exactly the same moment can both
run the handler, but only one of them can commit.

CosmosDB has no transaction that spans your handler at all, so its `Eager` check is a claim on a lease
(`DurabilitySettings.IdempotencyLease`, five minutes by default) that becomes the `Handled` record when your handler
commits. A second copy that shows up while the claim is held is retried once the lease runs out instead of being run or
thrown away, so a process that dies in the middle of your handler delays that message rather than losing it. Outgoing
messages are written at the commit, after your handler's own writes, but they and the mark as `Handled` still aren't in
one transaction with those writes. See
[what commits together on RavenDB](/guide/durability/ravendb#what-commits-together) and
[on CosmosDB](/guide/durability/cosmosdb#what-commits-together) for the details.

On both of them, this check only runs for handlers using the transactional middleware on Wolverine 7.3 or later.

## Idempotency on Non Transactional Handlers

::: tip
Idempotency checks are automatic for any message handler that uses any kind of
transactional middleware.
:::

Every usage you've seen so far has featured utilizing Wolverine's transactional middleware support on handlers that
use [EF Core](/guide/durability/efcore/transactional-middleware), [Marten](/guide/durability/marten/transactional-middleware), or one of the other persistence integrations.

But of course, you may have message handlers that don't need to touch your underlying storage at all. For example, a message
handler might do nothing but call an external web service. You may want to make this message handler be idempotent to protect
against duplicated calls to that web service. You're in luck, because Wolverine exposes this policy to do exactly that:

<!-- snippet: sample_using_autoapplyidempotencyonnontransactionalhandlers -->
<a id='snippet-sample_using_autoapplyidempotencyonnontransactionalhandlers'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Durability.Mode = DurabilityMode.Solo;
        
        opts.Services.AddDbContextWithWolverineIntegration<CleanDbContext>(x =>
            x.UseSqlServer(Servers.SqlServerConnectionString));
        
        opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
        
        opts.Policies.AutoApplyTransactions(IdempotencyStyle.Eager);

        opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "idempotency");
        opts.UseEntityFrameworkCoreTransactions();
        opts.UseEntityFrameworkCoreWolverineManagedMigrations();
        
        // THIS RIGHT HERE
        opts.Policies.AutoApplyIdempotencyOnNonTransactionalHandlers();
    }).StartAsync(cancellationToken: TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests/idempotency_with_inline_or_buffered_endpoints_end_to_end.cs#L139-L160' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_autoapplyidempotencyonnontransactionalhandlers' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Specifically, see the call to `WolverineOptions.Policies.AutoApplyIdempotencyOnNonTransactionalHandlers()` above. What that
is doing is:

1. Inserting a call to assert that the current message doesn't already exist in your applications default envelope storage by
   the Wolverine message id. If the message is already marked as `Handled` in the inbox, Wolverine will reject and discard the current
   message processing
2. Assuming the message is all new, Wolverine will try to persist the `Handled` state in the default inbox storage. In the case
   of failures to the database storage (stuff happens), Wolverine will attempt to retry out of band, but allow the message processing
   to go through otherwise without triggering error policies so the message is not retried

::: tip
While we're talking about call outs to external web services, the Wolverine team recommends isolating the call to that web
service in its own handler with isolated error handling and maybe even a circuit breaker for outages of that service. Or at
least making that your default practice.
:::

You can also opt into this behavior on a message type by message type basis by decorating the
message handler type or handler method with the Wolverine `[Idempotent]` attribute:

<!-- snippet: sample_idempotency_idempotent_attribute -->
<a id='snippet-sample_idempotency_idempotent_attribute'></a>
```cs
public record SendReceipt(Guid PaymentId, string Email);

public static class SendReceiptHandler
{
    public static int Calls;

    // No database work here at all, so ask for the idempotency check
    [Idempotent]
    public static void Handle(SendReceipt command)
    {
        Calls++;
        // call the email service...
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Idempotency/Payments.cs#L31-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_idempotency_idempotent_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## The Same Request, Sent Twice

Everything so far is about one message being delivered more than once. But what if a user clicks *Pay* twice, or an HTTP client retries a `POST` after a timeout? Those are two different
messages with two different ids, so the inbox lets both of them through.

For that you need an id for what the sender *wants*, and that has to come from your application. It's called the deduplication id. Put the `[Deduplicated]` attribute
on a message handler or an HTTP endpoint, and Wolverine runs it only once for each id:

<!-- snippet: sample_deduplicated_message_handler -->
<a id='snippet-sample_deduplicated_message_handler'></a>
```cs
public static class RebuildProjectionHandler
{
    // Wolverine will refuse to run this handler twice for the same
    // Envelope.DeduplicationId within the deduplication window
    [Deduplicated]
    public static void Handle(RebuildProjection command)
    {
        // rebuild the projection...
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DeduplicationSamples.cs#L60-L73' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_deduplicated_message_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The id comes from the message, an HTTP header or route argument, or `DeliveryOptions.DeduplicationId`. When the handler fails, the id is released so that a retry can still work. See
[Logical Message Deduplication](/guide/durability/idempotency#logical-message-deduplication) for the details.

### In HTTP Endpoints

On an HTTP endpoint, the id is the `Idempotency-Key` request header unless you say otherwise:

<!-- snippet: sample_idempotency_deduplicated_endpoint -->
<a id='snippet-sample_idempotency_deduplicated_endpoint'></a>
```cs
public record StartPayment(decimal Amount);

public static class StartPaymentEndpoint
{
    // Runs once for each value of the Idempotency-Key request header
    [Deduplicated]
    [WolverinePost("/payments")]
    public static Payment Post(StartPayment command, IDocumentSession session)
    {
        var payment = new Payment { Id = Guid.CreateVersion7(), Amount = command.Amount };
        session.Store(payment);
        return payment;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Idempotency/Payments.cs#L48-L63' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_idempotency_deduplicated_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* The first request with a given key runs normally
* A second request with the same key is a 409 with a `ProblemDetails` body, and no second payment
* A request with no key at all is a 400

See [Idempotency Keys](/guide/http/deduplication) for the other options, like answering the repeat with the first response.

## Handled Message Retention

The way that the idempotency checks work is to keep track of messages that have already been processed in the persisted
transactional inbox storage. But of course, you don't want that storage to grow forever and choke off the performance of your
system, so Wolverine has a background process to delete messages marked as `Handled` older than a configured threshold
with the setting shown below:

<!-- snippet: sample_configuring_keepaftermessagehandling -->
<a id='snippet-sample_configuring_keepaftermessagehandling'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // The default is 5 minutes, but if you want to keep
        // messages around longer (or shorter) in case of duplicates,
        // this is how you do it
        opts.Durability.KeepAfterMessageHandling = 10.Minutes();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DocumentationSamples.cs#L204-L214' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_keepaftermessagehandling' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The default is to keep messages for at least 5 minutes. If your message broker can redeliver a message later than that, keep them for longer.

## Next Steps

* [Idempotent Message Delivery](/guide/durability/idempotency) is the full reference, including [messages from producers that aren't Wolverine](/guide/durability/idempotency#messages-from-producers-that-aren-t-wolverine)
* [Dealing with Concurrency](/tutorials/concurrency)
* [Dead Letter Queues](/tutorials/dead-letter-queues)
