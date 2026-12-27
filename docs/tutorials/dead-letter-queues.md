# Dead Letter Queues

It's an imperfect world, and sooner or later one of your message handlers is going to throw an exception
it can't recover from: a malformed message, a downstream system that never comes back, or just plain bad
data. When Wolverine decides that a message can *never* succeed, it stops retrying and sets the message aside
in a **dead letter queue** (DLQ) so that it's out of the way but not lost. You can come back later, fix whatever
was wrong, and replay it.

This tutorial walks through the whole story: how a message ends up in the DLQ, *where* it actually goes
(it depends on your transport), and how to inspect and replay dead lettered messages.

::: tip
This page ties together two reference areas. For the full error-handling API see [Error Handling](/guide/handlers/error-handling),
and for the database-backed storage details see [Dead Letter Storage](/guide/durability/dead-letter-storage).
[Building a Resilient System](/tutorials/resiliency) is the tutorial for the retries that come before a message gets here.
:::

For what this looks like in production, this eight minute video triages dead letters with CritterWatch and an AI agent:

@[youtube](5iWi8quh9cU)

## When Does a Message Get Dead Lettered?

A message lands in the dead letter queue when Wolverine has exhausted every retry/requeue option you've configured
for the exception that was thrown. With no error policies at all, there are no retries to exhaust, so the message
is moved to the dead letter queue the **first time** it fails.

The set of actions Wolverine can take on a failure is:

| Action               | Description                                                                                   |
|----------------------|-----------------------------------------------------------------------------------------------|
| Retry                | Immediately retry the message inline                                                           |
| Retry with Cooldown  | Wait a short time, then retry inline                                                           |
| Requeue              | Put the message at the back of the line for the receiving endpoint                            |
| Schedule Retry       | Retry the message at a later time                                                             |
| Discard              | Log, then drop the message. It is never retried and never dead lettered                       |
| Move to Error Queue  | Send the message to the dead letter queue and stop                                            |
| Pause the Listener   | Stop processing on the listener for a set duration                                            |

The key thing to understand is the *default*: if you don't explicitly `Discard()` a message, Wolverine will
send it to a dead letter queue once it runs out of retries. Dead lettering is the safety net, not
something you usually have to opt into.

## A Minimal Setup

Let's make a handler fail and watch the message get dead lettered. Here's a handler that throws whenever the
payment gateway it depends on is broken:

<!-- snippet: sample_dead_letters_failing_handler -->
<a id='snippet-sample_dead_letters_failing_handler'></a>
```cs
public record ProcessOrder(int OrderId, string PaymentMethod);

public class InvalidPaymentException(string message) : Exception(message);

public static class ProcessOrderHandler
{
    public static void Handle(ProcessOrder command, PaymentGateway gateway)
    {
        if (gateway.IsBroken)
        {
            throw new InvalidPaymentException("The payment gateway refused the payment method");
        }

        // ... otherwise process the order normally
        gateway.Processed.Add(command.OrderId);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/DeadLetters/Orders.cs#L17-L35' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dead_letters_failing_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Some failures are transient and worth retrying; others are hopeless and should go straight to the DLQ. You
express that with error-handling policies. To retry a few times with a back-off and *then* dead letter the
message if it never recovers, reach for `RetryWithCooldown`. A message that exhausts the cooldown attempts is
dead lettered automatically:

<!-- snippet: sample_exponential_backoff -->
<a id='snippet-sample_exponential_backoff'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Retry the message again, but wait for the specified time
        // The message will be dead lettered if it exhausts the delay
        // attempts
        opts
            .OnException<SqlException>()
            .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds());
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/Samples/error_handling.cs#L145-L157' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_exponential_backoff' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For an exception that retrying can't help, skip the retries entirely and move the message straight to
the error queue:

<!-- snippet: sample_dead_letters_straight_to_error_queue -->
<a id='snippet-sample_dead_letters_straight_to_error_queue'></a>
```cs
// There's no point in trying this one again as is. Park it right away
// for a person to look at
opts.Policies.OnException<InvalidPaymentException>().MoveToErrorQueue();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/DeadLetters/Orders.cs#L41-L45' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dead_letters_straight_to_error_queue' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `MoveToErrorQueue()` action lives on Wolverine's error-policy fluent interface. You can declare these
rules globally on `opts.Policies`, per message type with a static `Configure(HandlerChain)` method, or with
attributes on the handler. The attribute form looks like this:

<!-- snippet: sample_configuring_error_handling_with_attributes -->
<a id='snippet-sample_configuring_error_handling_with_attributes'></a>
```cs
public class AttributeUsingHandler
{
    [ScheduleRetry(typeof(IOException), 5)]
    [RetryNow(typeof(SqlException), 50, 100, 250)]
    [RequeueOn(typeof(InvalidOperationException))]
    [MoveToErrorQueueOn(typeof(DivideByZeroException))]
    [MaximumAttempts(2)]
    public void Handle(InvoiceCreated created)
    {
        // handle the invoice created message
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/Samples/error_handling.cs#L242-L256' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_error_handling_with_attributes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip Dead Letter or Discard?
Dead letter a message when somebody might fix the cause and replay it, like the broken gateway above. `Discard()` a message
when nobody ever would, like a malformed message that could never be processed, so that it doesn't pile up.
See [Error Handling](/guide/handlers/error-handling).
:::

## Where Does the Message Actually Go?

This is the part that trips people up, because there are *two* different dead letter mechanisms and which one
Wolverine uses depends on your transport.

### 1. The Database-Backed Dead Letter Table

If you've configured [durable message storage](/guide/durability/) (PostgreSQL, SQL Server, Marten, etc.) and you're
using the local queues, or a transport that isn't using native dead lettering, Wolverine moves the
failed message into a `wolverine_dead_letters` table in your database. Each row is a `DeadLetterEnvelope` and
captures the failure context: the message type, the originating endpoint (`ReceivedAt`), the `ExceptionType` and
`ExceptionMessage`, timestamps, a `Replayable` flag, and the full serialized `Envelope` plus the deserialized
`Message` body.

Because these dead letters live in your own database, you can browse and manage them with SQL, the CLI, a REST
API, or the programmatic API. All of them are covered below.

### 2. Native Transport Dead Letter Queues

Some brokers have their own dead-letter concept, and for two of them Wolverine uses *that* by default instead of the database
table:

- **RabbitMQ** declares a `wolverine-dead-letter-queue` and wires up the native
  [dead letter exchange](https://www.rabbitmq.com/dlx.html) on your queues. See
  [RabbitMQ Dead Letter Queues](/guide/messaging/transports/rabbitmq/deadletterqueues).
- **Amazon SQS** routes to a `wolverine-dead-letter-queue` SQS queue by default. See
  [SQS Dead Letter Queues](/guide/messaging/transports/sqs/deadletterqueues).
- **Azure Service Bus** uses its native dead letter queueing for `Inline` endpoints, and a Wolverine-managed dead letter queue
  for buffered and durable ones. See [Azure Service Bus Dead Letter Queues](/guide/messaging/transports/azureservicebus/deadletterqueues).
- **Kafka, Azure Event Hubs, Redis, GCP Pub/Sub and Pulsar** can dead letter natively too, but only when you opt in. Until you do, their
  dead letters go to the database table. See the page for your transport.

The trade-off: native transport DLQs are managed by the broker, so the database-backed tooling in the rest of this page
(CritterWatch, the `storage` commands, the REST API, the SQL `replayable` trick) does **not** see them.

## Forwarding Native Dead Letters to the Database

You don't have to choose. Keep the broker's native dead letter queue, and have Wolverine copy everything that lands in it
to the dead letter table of your database:

<!-- snippet: sample_dead_letters_forward_native_to_database -->
<a id='snippet-sample_dead_letters_forward_native_to_database'></a>
```cs
opts.UseRabbitMq()
    .AutoProvision()

    // Read the RabbitMQ dead letter queue in the background, and copy every
    // message in it to the dead letter table of the application's database
    .EnableDeadLetterQueueRecovery();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/DeadLetters/Orders.cs#L50-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dead_letters_forward_native_to_database' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`EnableDeadLetterQueueRecovery()` starts a background listener on the native dead letter queue. Each message it finds is written
to `wolverine_dead_letters` with its exception type and message, where it can be queried and replayed like any other dead letter. It needs
[durable message storage](/guide/durability/), and it's there for RabbitMQ, Amazon SQS and Azure Service Bus. See
[Recovering Native Dead Letters to Durable Storage](/guide/messaging/transports/rabbitmq/deadletterqueues#recovering-native-dead-letters-to-durable-storage).

::: warning CritterWatch needs this
[CritterWatch](https://jasperfx.net/our-products/critterwatch/) manages the dead letters in your database. It can't see, replay or discard
a message that only exists in a broker's native dead letter queue. If you use native dead lettering and want to manage your dead letters in
CritterWatch, turn on the recovery.
:::

The other way to get there is to turn native dead lettering off, so that dead letters go straight to the database. For RabbitMQ:

<!-- snippet: sample_disable_rabbit_mq_dead_letter_queue -->
<a id='snippet-sample_disable_rabbit_mq_dead_letter_queue'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Disable dead letter queueing by default
        opts.UseRabbitMq()
            .DisableDeadLetterQueueing()

            // or conventionally
            .ConfigureListeners(l =>
            {
                // Really does the same thing as the first usage
                l.DisableDeadLetterQueueing();
            });

        // Disable the dead letter queue for this specific queue
        opts.ListenToRabbitQueue("incoming").DisableDeadLetterQueueing();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L528-L548' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_disable_rabbit_mq_dead_letter_queue' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

and the equivalent for SQS is `DisableAllNativeDeadLetterQueues()`.

## Inspecting and Replaying Dead Letters

Everything in this section applies to the **database-backed** dead letter table. To inspect a *native* transport
DLQ, use that broker's own tooling, or [forward it to the database](#forwarding-native-dead-letters-to-the-database).

### With CritterWatch

[CritterWatch](https://jasperfx.net/our-products/critterwatch/) is the management console for Wolverine, and it's the preferred and
supported way to manage dead letters. It shows the dead letters of all your applications in one place, and lets you look
at the messages and exceptions, then replay, edit, or discard them.

The rest of this section is what comes with Wolverine itself.

### From the Command Line

If you've opted into JasperFx command-line parsing (`await app.RunJasperFxCommands(args)`), Wolverine adds a
`storage` command. To see how many messages are sitting in the dead letter table:

```bash
dotnet run -- storage counts
```

The output includes a "Dead Letter" row alongside Incoming, Outgoing, Scheduled, and Handled counts.

Once you've fixed whatever caused the failures, replay the dead lettered messages back into active processing:

```bash
dotnet run -- storage replay
```

You can narrow the replay to a single exception type with the `--exception-type` (`-t`) flag:

```bash
dotnet run -- storage replay --exception-type MyApp.Orders.InvalidPaymentException
```

Use the full type name of the exception, including its namespace, because that's what is stored.

Replaying doesn't reprocess the messages on the spot. It marks them `replayable` in the table. Wolverine's
durability agent then moves them back into the incoming table on its next polling cycle, so recovery is
near-real-time rather than instantaneous.

### With Plain SQL

Under the hood, replaying simply flips a flag. You can do exactly the same thing by hand:

```sql
update wolverine_dead_letters set replayable = true where exception_type = 'MyApp.Orders.InvalidPaymentException';
```

The durability agent picks these rows up and moves them back into active incoming message handling.

### From the REST API

If you'd rather build your own tooling, the MIT-licensed `WolverineFx.Http` package has an optional HTTP API for dead letter management. Register it in your
application startup. These endpoints can show and change message data, so always require authorization for them:

<!-- snippet: sample_register_dead_letter_endpoints -->
<a id='snippet-sample_register_dead_letter_endpoints'></a>
```cs
app.MapDeadLettersEndpoints()

    // It's a Minimal API endpoint group,
    // so you can add whatever authorization
    // or OpenAPI metadata configuration you need
    // for just these endpoints
    //.RequireAuthorization("Admin")
    ;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Program.cs#L293-L303' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_register_dead_letter_endpoints' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

That gives you three endpoints:

- `POST /dead-letters/`: query/page through dead letters, filtered by message type, exception type, date range, tenant, etc.
- `POST /dead-letters/replay`: mark specific envelope ids as replayable.
- `DELETE /dead-letters/`: permanently delete specific dead letters.

See [Dead Letter Storage](/guide/durability/dead-letter-storage) for the full request/response shapes.

### Programmatically

The same operations are available in code through the `IDeadLetters` service hanging off your `IMessageStore`:

<!-- snippet: sample_dead_letters_replay_by_exception_type -->
<a id='snippet-sample_dead_letters_replay_by_exception_type'></a>
```cs
public static async Task ReplayAsync(IMessageStore store)
{
    // Mark everything that failed with a particular exception type as replayable
    await store.DeadLetters.MarkDeadLetterEnvelopesAsReplayableAsync(typeof(InvalidPaymentException).FullName!);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/DeadLetters/Orders.cs#L63-L69' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dead_letters_replay_by_exception_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`IDeadLetters` also exposes `QueryAsync`, `SummarizeAllAsync`, `ReplayAsync`, `DiscardAsync`, and
`EditAndReplayAsync` (which lets you fix up a message body before replaying it) for more fine-grained control.

`DeadLetterEnvelopeQuery` filters by message type, exception type, exception message, time range, and the `Replayable` flag. The filter is applied in the database, so `TotalCount` and paging stay coherent
for the subset (unlike filtering a page in memory after it comes back):

<!-- snippet: sample_dead_letters_query -->
<a id='snippet-sample_dead_letters_query'></a>
```cs
public static async Task<DeadLetterEnvelopeResults> StillStuckAsync(IMessageStore store)
{
    // Everything still stuck (not yet queued for replay) after a fix went out.
    // Leave Replayable as null to get both kinds
    return await store.DeadLetters.QueryAsync(
        new DeadLetterEnvelopeQuery(TimeRange.AllTime()) { Replayable = false },
        CancellationToken.None);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/DeadLetters/Orders.cs#L71-L80' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dead_letters_query' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

You can also filter on envelope header values with `Header(name, value)` (or the `Headers` dictionary). Every
occurrence of a recurring schedule carries the `RecurringMessage.HeaderKey` header, so this finds, replays,
or discards the dead letters produced by one schedule:

<!-- snippet: sample_dead_letters_query_by_header -->
<a id='snippet-sample_dead_letters_query_by_header'></a>
```cs
public static async Task ReplayOneScheduleAsync(IMessageStore store)
{
    var query = new DeadLetterEnvelopeQuery { MessageType = "NightlyReport" }
        .Header(RecurringMessage.HeaderKey, "nightly-report");

    var fromTheSchedule = await store.DeadLetters.QueryAsync(query, CancellationToken.None);

    // The same query works for the bulk operations
    await store.DeadLetters.ReplayAsync(query, CancellationToken.None);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/DeadLetters/Orders.cs#L82-L93' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dead_letters_query_by_header' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Headers are stored inside the serialized envelope rather than in their own column, so the header filter is applied
after the other criteria by reading every candidate dead letter. `TotalCount` and paging are still computed over
the header matches. Narrow the query with a message type or time range where you can.

There's more in [Dead Letter Storage](/guide/durability/dead-letter-storage), like grouping dead letters by the kind of failure, scrubbing sensitive
data before it's stored, and archiving.

## Keeping the Dead Letter Table from Growing Forever

A busy system can accumulate a lot of dead letters, and an oversized table will eventually drag on performance.
Since 7.0 dead letter expiration is on by default, so Wolverine expires and expunges old dead letters automatically
after 10 days. Turn it off with `opts.Durability.DeadLetterQueueExpirationEnabled = false`, or change the retention period:

<!-- snippet: sample_enabling_dead_letter_queue_expiration -->
<a id='snippet-sample_enabling_dead_letter_queue_expiration'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // This is the retention period. The default is 10 days
        opts.Durability.DeadLetterQueueExpiration = 3.Days();

        // Already true by default since Wolverine 7.0
        opts.Durability.DeadLetterQueueExpirationEnabled = true;

    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/BootstrappingSamples.cs#L40-L52' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_enabling_dead_letter_queue_expiration' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wolverine uses the message's `DeliverBy` value as the expiration if it has one; otherwise it adds the configured
`DeadLetterQueueExpiration` to the current time. Expired rows are deleted by background processes, so cleanup is
not quite real time.

## Diagnostic Headers on Dead Letter Messages <Badge type="tip" text="6.21" />

Whenever Wolverine moves a failed message to a *native* dead letter destination (a RabbitMQ dead letter
queue, a Kafka DLQ topic (or tiered retry topic), an Azure Event Hubs dead letter hub, the Azure Service Bus `$DeadLetterQueue`, an SQS dead letter
queue, a Pulsar DLQ or retry-letter topic, a Redis dead letter stream, a GCP Pub/Sub dead letter topic, or a
NATS dead-letter subject), it stamps one standard set of diagnostic headers on the moved message:

| Header | Description |
|--------|-------------|
| `exception-type` | Full type name of the exception that caused the failure |
| `exception-message` | The exception message |
| `exception-stack` | The exception stack trace, truncated to 8,192 characters |
| `failed-at` | Unix timestamp (milliseconds) when the failure occurred |
| `original-destination` | The Wolverine endpoint Uri the message was originally received from |
| `original-partition` | The broker partition the message was received from (partitioned brokers such as Kafka and Azure Event Hubs only) |
| `original-offset` | The broker offset of the original message (offset-tracking brokers such as Kafka and Azure Event Hubs only) |
| `original-exchange` | The exchange the original message was received from (RabbitMQ only, written when `KeepOriginalMessage` is on) |
| `original-routing-key` | The routing key the original message was received with (RabbitMQ only, written when `KeepOriginalMessage` is on) |

The delivery attempt count travels on the standard `attempts` envelope header that Wolverine already maps on
every transport, so tooling can read attempts, exception type, and origin without deserializing the message
body. The header names intentionally align with the `exception_type` and `exception_message` columns of the
[database dead letter storage](/guide/durability/dead-letter-storage), so failed messages can be grouped the
same way whether they landed in a broker DLQ or the database table.

Two transport-specific notes:

- **Azure Service Bus** also sets the broker-native `DeadLetterReason` (exception type) and
  `DeadLetterErrorDescription` (exception message) properties, and copies the headers above onto the dead
  lettered message's application properties.
- **Redis** writes the headers as top-level fields on the dead letter stream entry alongside the serialized
  envelope, plus `message-type`, `envelope-id`, and `attempts` fields.

## Where to Go Next

- [Building a Resilient System](/tutorials/resiliency): the tutorial for retries, cooldowns and circuit breakers, which is everything that happens before a message is dead lettered.
- [Error Handling](/guide/handlers/error-handling): the full set of retry, requeue, discard, and pause policies that decide *when* a message is dead lettered, plus exception filtering and the circuit breaker.
- [Dead Letter Storage](/guide/durability/dead-letter-storage): the database table, expiration, and the complete Dead Letters REST API reference.
- [Managing Message Storage](/guide/durability/managing): the broader `storage` and `resources` CLI tooling.
- [RabbitMQ Dead Letter Queues](/guide/messaging/transports/rabbitmq/deadletterqueues) and [SQS Dead Letter Queues](/guide/messaging/transports/sqs/deadletterqueues): native transport DLQ configuration.
