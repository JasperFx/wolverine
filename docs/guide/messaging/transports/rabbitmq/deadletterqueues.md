# Dead Letter Queues

::: info
The end result is the same regardless, but Wolverine bypasses this functionality to move messages
to the dead letter queue in `Buffered` or `Durable` queue endpoints.
:::

By default, Wolverine's Rabbit MQ transport supports the [native dead letter exchange](https://www.rabbitmq.com/dlx.html) 
functionality in Rabbit MQ itself. If running completely with default behavior, Wolverine will:

* Declare a queue named `wolverine-dead-letter-queue` as the system dead letter queue for the entire application -- but don't worry, that can be overridden queue by queue
* Add the `x-dead-letter-exchange` argument to each non-system queue created by Wolverine in Rabbit MQ

Great, but someone will inevitably want to alter the dead letter queue functionality to use differently named queues like so:

<!-- snippet: sample_overriding_rabbit_mq_dead_letter_queue -->
<a id='snippet-sample_overriding_rabbit_mq_dead_letter_queue'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Use a different default deal letter queue name
        opts.UseRabbitMq()
            .CustomizeDeadLetterQueueing(new DeadLetterQueue("error-queue"))

            // or conventionally
            .ConfigureListeners(l => { l.DeadLetterQueueing(new DeadLetterQueue($"{l.QueueName}-errors")); });

        // Use a different dead letter queue for this specific queue
        opts.ListenToRabbitQueue("incoming")
            .DeadLetterQueueing(new DeadLetterQueue("incoming-errors"));
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L420-L437' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_overriding_rabbit_mq_dead_letter_queue' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
You will need this if you are interoperating against NServiceBus!
:::

But wait there's more! Other messaging tools or previous usages of Rabbit MQ in your environment may have already declared
the Rabbit MQ queues without the `x-dead-letter-exchange` argument, meaning that Wolverine will not be able to declare queues
for you, or might do so in a way that interferes with *other* messaging tools. To avoid all that hassle, you can opt out
of native Rabbit MQ dead letter queues with the `InteropFriendly` option:

<!-- snippet: sample_overriding_rabbit_mq_dead_letter_queue_interop_friendly -->
<a id='snippet-sample_overriding_rabbit_mq_dead_letter_queue_interop_friendly'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Use a different default deal letter queue name
        opts.UseRabbitMq()
            .CustomizeDeadLetterQueueing(
                new DeadLetterQueue("error-queue", DeadLetterQueueMode.InteropFriendly))

            // or conventionally
            .ConfigureListeners(l =>
            {
                l.DeadLetterQueueing(new DeadLetterQueue($"{l.QueueName}-errors",
                    DeadLetterQueueMode.InteropFriendly));
            });

        // Use a different dead letter queue for this specific queue
        opts.ListenToRabbitQueue("incoming")
            .DeadLetterQueueing(new DeadLetterQueue("incoming-errors", DeadLetterQueueMode.InteropFriendly));
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L442-L464' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_overriding_rabbit_mq_dead_letter_queue_interop_friendly' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Enhanced Dead Lettering with Exception Metadata

By default, Wolverine uses RabbitMQ's native NACK mechanism to move failed messages to the dead letter exchange. While simple, this approach does not include any information about *why* the message failed.

With `EnableEnhancedDeadLettering()`, Wolverine will instead publish failed messages directly to the dead letter queue with exception metadata headers, then ACK the original message. This gives you structured failure information on each dead-lettered message:

| Header | Description |
|--------|-------------|
| `exception-type` | Full type name of the exception |
| `exception-message` | The exception message |
| `exception-stack` | The exception stack trace, truncated to 8,192 characters |
| `failed-at` | Unix timestamp (milliseconds) when the failure occurred |
| `original-destination` | The Wolverine endpoint Uri the message was originally received from |

The delivery attempt count is carried by the standard `attempts` envelope header. See
[diagnostic headers on dead letter messages](/tutorials/dead-letter-queues#diagnostic-headers-on-dead-letter-messages)
for the full cross-transport header structure.

```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseRabbitMq()
            .EnableEnhancedDeadLettering();
    }).StartAsync();
```

::: tip
These same metadata headers are automatically included for all other Wolverine transports (SQS, Azure Service Bus, GCP Pub/Sub, NATS, Kafka, Redis, Pulsar) when messages are moved to dead letter queues.
:::

::: warning
Enhanced dead lettering bypasses RabbitMQ's native dead letter exchange (DLX) mechanism. Messages are published to the DLQ by Wolverine rather than being NACK'd. If you rely on native DLX routing or policies, this mode may not be appropriate.
:::

When the Rabbit MQ listener publishes the dead letter copy itself (`InteropFriendly` mode on an inline or buffered
listener, or enhanced dead lettering on an inline listener), the copy always goes out with a publisher confirm and `mandatory: true`, whatever your publisher confirm settings are.
Wolverine only acks the original message once the broker has confirmed the copy. If the copy can't be published after
a few quick attempts (the broker refuses it, or the dead letter queue doesn't exist), the original is nacked with
requeue so the broker delivers it again. It isn't acked or lost.

And lastly, if you don't particularly want to have any Rabbit MQ dead letter queues and you quite like the [database backed 
dead letter queues](/guide/durability/dead-letter-storage) you get with Wolverine's message durability, you can use the `WolverineStorage` option:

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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L469-L489' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_disable_rabbit_mq_dead_letter_queue' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Keeping the Original Message

In `InteropFriendly` mode and with enhanced dead lettering, Wolverine publishes a new message to the dead letter queue and builds it from the envelope, the same way it builds every message it sends. For a message from a system that doesn't use Wolverine, some AMQP properties and headers of that new message differ from what the sending system published:

- `type` holds Wolverine's message type name.
- A `message_id` that isn't a GUID is replaced with a new GUID.
- Number and boolean header values are written as strings.

If a tool that reads the dead letter queue needs the message as the sending system published it, for example to show it or to publish it again, set `KeepOriginalMessage` on the dead letter queue. Wolverine then publishes the received message with its body, AMQP properties and headers, and makes these changes:

| Property or header | Change |
|--------------------|--------|
| Diagnostic headers | Added: the headers listed in [Enhanced Dead Lettering](#enhanced-dead-lettering-with-exception-metadata), and `failure-group`, `failure-title` and `attempts`. They replace received headers with the same names. |
| `original-exchange` | Added: the exchange the message was published to. Empty for the default exchange. |
| `original-routing-key` | Added: the routing key the message was published with. |
| `expiration` | Removed, so the message doesn't expire in the dead letter queue. |
| `user_id` | Removed. RabbitMQ refuses a message whose `user_id` isn't the user Wolverine connects with, so a message the sending system published with its own `user_id` couldn't reach the dead letter queue. |

The message reaches the dead letter queue through a different route than the one it was first published to, so `original-exchange` and `original-routing-key` keep the first route.

`KeepOriginalMessage` works only where the Rabbit MQ listener publishes the dead letter copy itself: in `InteropFriendly` mode on an inline or buffered listener, and with enhanced dead lettering on an inline listener. A buffered listener with enhanced dead lettering sends failed messages through Wolverine's buffered receiver, which builds them from the envelope and ignores `KeepOriginalMessage`.

Use `ConfigureMessageCopy` to change the message before Wolverine publishes it. Wolverine calls it with the envelope and the AMQP properties after making the changes listed in the table, and publishes the properties as `ConfigureMessageCopy` leaves them. Wolverine calls `ConfigureMessageCopy` only when `KeepOriginalMessage` is set.

`KeepOriginalMessage` replaces the dead letter queue endpoint's envelope mapper. If you use such a mapper to change dead-lettered messages, make the same changes in `ConfigureMessageCopy`.

[Dead letter queue recovery](#recovering-native-dead-letters-to-durable-storage) fills in the id and message type of each message it stores from `message_id` and `type`. With `KeepOriginalMessage`, these are the sending system's values: a message whose `message_id` isn't a GUID gets a new id, and its message type is the sending system's `type`.

The following sample makes the message persistent and copies some diagnostic headers to `x-` names that another tool expects. The message keeps the delivery mode that the sending system chose, and RabbitMQ can lose a message that isn't persistent when it restarts:

<!-- snippet: sample_rabbit_mq_keep_original_message_on_the_dead_letter_copy -->
<a id='snippet-sample_rabbit_mq_keep_original_message_on_the_dead_letter_copy'></a>
```cs
opts.ListenToRabbitQueue(queueName)
    .DeadLetterQueueing(new DeadLetterQueue(deadLetterQueueName, DeadLetterQueueMode.InteropFriendly)
    {
        KeepOriginalMessage = true,
        ConfigureMessageCopy = (envelope, copy) =>
        {
            copy.Persistent = true;
            // At this point Wolverine has already created the headers
            copy.Headers!["x-original-exchange"] = copy.Headers["original-exchange"];
            copy.Headers["x-original-routing-key"] = copy.Headers["original-routing-key"];
            copy.Headers["x-exception-type"] = copy.Headers["exception-type"];
            copy.Headers["x-exception-message"] = copy.Headers["exception-message"];
            copy.Headers["x-dead-letter-reason"] = "consumer-processing-failed";
        }
    });
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/dead_letter_copy_keeping_the_original_message.cs#L268-L284' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rabbit_mq_keep_original_message_on_the_dead_letter_copy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`ConfigureMessageCopy` must not throw an exception. If it throws, Wolverine doesn't publish to the dead letter queue. An inline listener gives the received message back to RabbitMQ, which delivers it again. Each delivery fails the same way, so the message stays in its queue until the code is fixed. A buffered listener acknowledged the message when it arrived, so RabbitMQ no longer has it: Wolverine logs an error, and the message is lost. The sample reads only headers that Wolverine sets before it calls `ConfigureMessageCopy`. To read a header that the sending system doesn't always set, use `TryGetValue`: for example, `copy.Headers["tenant-id"]` throws a `KeyNotFoundException` when the message has no `tenant-id` header.

::: warning
`KeepOriginalMessage` keeps the message that RabbitMQ delivered last:

- With `RetryOnce()`, `RetryTimes()` and `RetryWithCooldown()`, Wolverine calls the handler again with the same delivered message, so the dead letter queue gets the message that the sending system published.
- With `Requeue()`, `RequeueIndefinitely()`, `PauseThenRequeue()` and `MaximumAttempts`, Wolverine puts the message at the end of the queue. RabbitMQ can't move a delivered message there, so Wolverine publishes a new message built from the envelope and removes the delivered one. If the new message fails for the last time, the dead letter queue gets it instead of the message that the sending system published.
:::

## Recovering Native Dead Letters to Durable Storage <Badge type="tip" text="6.9" />

With native dead lettering, failed messages land in a RabbitMQ dead letter queue and are only visible
through RabbitMQ tooling. Tools that manage Wolverine's *durable* dead letters (for example
[CritterWatch](https://critterwatch.jasperfx.net/)) can't see or replay them.

`EnableDeadLetterQueueRecovery()` starts a background listener that consumes the native dead letter
queue(s) and copies each message into Wolverine's durable dead letter storage (the
`wolverine_dead_letters` table), where it becomes queryable and replayable through `IDeadLetters`:

```csharp
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Durable message storage is required — the recovered dead letters
        // are written to the wolverine_dead_letters table.
        opts.PersistMessagesWithPostgresql(connectionString);

        opts.UseRabbitMq()
            .AutoProvision()
            // Consume the native dead letter queue and copy the messages into
            // Wolverine's durable dead letter storage.
            .EnableDeadLetterQueueRecovery();

        opts.ListenToRabbitQueue("orders");
    }).StartAsync();
```

With no arguments, the default `wolverine-dead-letter-queue` is consumed. Pass explicit queue names
to recover from custom-named dead letter queues:

```csharp
opts.UseRabbitMq()
    .EnableDeadLetterQueueRecovery("orders-errors", "shipments-errors");
```

Dead letter recovery belongs to the broker you enable it on. A [named broker](./multiple-brokers.html)
that enables recovery has its dead letter queues read over its own connection, so brokers on different
virtual hosts or clusters each recover their own dead letters <Badge type="tip" text="7.0" />:

```csharp
opts.UseRabbitMq()
    .EnableDeadLetterQueueRecovery("orders_DLQ");

opts.AddNamedRabbitMqBroker(new BrokerName("payments"), f => f.VirtualHost = "payments")
    .EnableDeadLetterQueueRecovery(x =>
    {
        x.QueueNames.Add("payments_DLQ");

        // How many dead letters are taken at a time, 10 by default
        x.PrefetchCount = 20;
    });
```

A dead letter queue that cannot be consumed, such as one that does not exist yet, is retried with a
backoff and does not stop the recovery of the other queues.

Recovery also covers the [per-tenant virtual hosts or brokers](./multi-tenancy.html) added with `AddTenant()`
<Badge type="tip" text="7.0" />. A tenant aware listener dead letters a tenant's failed messages in that
tenant's virtual host, so every tenant gets its own recovery over its own connection, reading the same
dead letter queues the broker recovers wherever a tenant aware listener dead letters into them. Each
tenant retries on its own, so one tenant's outage does not stop the others, and the recovered dead
letters carry the tenant id. Global listeners only listen on the broker's own connection, so their
dead letter queues are recovered there alone.

The original exception type and message are reconstructed from the RabbitMQ `x-death` metadata (and
from the [enhanced dead lettering](#enhanced-dead-lettering-with-exception-metadata) headers when
those are present).

::: tip
The same `EnableDeadLetterQueueRecovery()` syntax is available on the
[Amazon SQS](../sqs/deadletterqueues.html) and
[Azure Service Bus](../azureservicebus/deadletterqueues.html) transports, so "bridge my native dead
letters into durable storage" is a one-call decision on every native-dead-letter transport.
:::




