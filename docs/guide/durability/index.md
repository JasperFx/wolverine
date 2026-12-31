# Durable Messaging

::: tip
For a practical walkthrough of the transactional outbox pattern with both Marten and EF Core, see the blog post
[Build Resilient Systems with Wolverine's Transactional Outbox](https://jeremydmiller.com/2024/12/08/build-resilient-systems-with-wolverines-transactional-outbox/).
:::

Wolverine can integrate with several database engines and persistence tools for:

* Durable messaging through the transactional inbox and outbox pattern
* Transactional middleware to simplify your application code
* Saga persistence
* Durable, scheduled message handling
* Durable & replayable dead letter queueing
* Node and agent assignment persistence that is necessary for Wolverine to do agent assignments (its virtual actor capability)

## Transactional Inbox/Outbox

See the blog post [Transactional Outbox/Inbox with Wolverine and why you care](https://jeremydmiller.com/2022/12/15/transactional-outbox-inbox-with-wolverine-and-why-you-care/) for more context.

One of Wolverine's most important features is durable message persistence using your application's database for reliable "[store and forward](https://en.wikipedia.org/wiki/Store_and_forward)" queueing with all possible Wolverine transport options, including the [lightweight TCP transport](/guide/messaging/transports/tcp) and external transports like the [Rabbit MQ transport](/guide/messaging/transports/rabbitmq/).

It's a chaotic world out when high volume systems need to interact with other systems. Your system may fail, other systems may be down,
there's network hiccups, occasional failures -- and you still need your systems to get to a consistent state without messages just
getting lost en route.

Consider this sample message handler from the [Middleware sample](https://github.com/JasperFx/CritterStackSamples/tree/main/Middleware) in the CritterStackSamples repository:

<!-- snippet: sample_debitaccounthandler_that_uses_imessagecontext -->
<a id='snippet-sample_debitaccounthandler_that_uses_imessagecontext'></a>
```cs
public static async Task Handle(
    DebitAccount command,
    Account account,
    IDocumentSession session,
    IMessageContext messaging)
{
    account.Balance -= command.Amount;

    // This just marks the account as changed, but
    // doesn't actually commit changes to the database
    // yet. That actually matters as I hopefully explain
    session.Store(account);

    // Conditionally trigger other, cascading messages
    if (account.Balance > 0 && account.Balance < account.MinimumThreshold)
    {
        await messaging.SendAsync(new LowBalanceDetected(account.Id));
    }
    else if (account.Balance < 0)
    {
        await messaging.SendAsync(new AccountOverdrawn(account.Id), new DeliveryOptions{DeliverWithin = 1.Hours()});

        // Give the customer 10 days to deal with the overdrawn account
        await messaging.ScheduleAsync(new EnforceAccountOverdrawnDeadline(account.Id), 10.Days());
    }

    // "messaging" is a Wolverine IMessageContext or IMessageBus service
    // Do the deliver within rule on individual messages
    await messaging.SendAsync(new AccountUpdated(account.Id, account.Balance),
        new DeliveryOptions { DeliverWithin = 5.Seconds() });
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Middleware/Account.cs#L144-L176' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_debitaccounthandler_that_uses_imessagecontext' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The handler code above is committing changes to an `Account` in the underlying database and potentially sending out additional messages based on the state of the `Account`. 
For folks who are experienced with asynchronous messaging systems who hear me say that Wolverine does not support any kind of 2 phase commits between the database and message brokers, 
you’re probably already concerned with some potential problems in that code above:

* Maybe the database changes fail, but there are “ghost” messages already queued that pertain to data changes that never actually happened
* Maybe the messages actually manage to get through to their downstream handlers and are applied erroneously because the related database changes have not yet been applied. That’s a race condition that absolutely happens if you’re not careful (ask me how I know 😦 )
* Maybe the database changes succeed, but the messages fail to be sent because of a network hiccup or who knows what problem happens with the message broker

What you need is to guarantee that both the outgoing messages and the database changes succeed or fail together, and that the new messages are not actually published until the database transaction succeeds. 
To that end, Wolverine relies on message persistence within your application database as its implementation of the [Transactional Outbox](https://microservices.io/patterns/data/transactional-outbox.html) pattern. Using the "outbox" pattern is a way to avoid the need for problematic
and slow [distributed transactions](https://en.wikipedia.org/wiki/Distributed_transaction) while still maintaining eventual consistency between database changes and the outgoing messages that are part of the logical transaction. Wolverine implementation of the outbox pattern
also includes a separate *message relay* process that will send the persisted outgoing messages in background processes (it's done by marshalling the outgoing message envelopes through in memory queues built on [System.Threading.Channels](https://learn.microsoft.com/en-us/dotnet/core/extensions/channels) if you're curious.)

If any node of a Wolverine system that uses durable messaging goes down before all the messages are processed, the persisted messages will be loaded from
storage and processed when the system is restarted. Wolverine does this through its [DurabilityAgent](https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Wolverine.RDBMS/DurabilityAgent.cs) that will run within your application through Wolverine's
[IHostedService](https://docs.microsoft.com/en-us/aspnet/core/fundamentals/host/hosted-services?tabs=visual-studio) runtime that is automatically registered in your system through the `UseWolverine()` extension method.

::: tip
Wolverine supports PostgreSQL, Sql Server, MySQL, SQLite, Oracle, RavenDb, and CosmosDB as the underlying message storage,
and [Marten](/guide/durability/marten/), [Polecat](/guide/durability/polecat/), or
[Entity Framework Core](/guide/durability/efcore/) as the application persistence framework.
:::

There are three things you need to enable for the transactional outbox (and inbox for incoming messages):

1. Set up message storage in your application, and manage the storage schema objects -- don't worry though, Wolverine comes with a lot of tooling to help you with that; see [Managing Message Storage](/guide/durability/managing#choosing-an-approach)
2. Enroll outgoing subscriber or listener endpoints in the durable storage at configuration time
3. Enable Wolverine's transactional middleware or utilize one of Wolverine's outbox publishing services

The last bullet point varies a little bit between the [Marten integration](/guide/durability/marten/) and the [EF Core integration](/guide/durability/efcore/), so see the
the specific documentation on each for more details.


## Using the Outbox for Outgoing Messages

::: tip
It might be valuable to leave some endpoints as "buffered" or "inline" for message types that have limited lifetimes.
See the blog post [Ephemeral Messages with Wolverine](https://jeremydmiller.com/2022/12/20/ephemeral-messages-with-wolverine/) for an example of this.
:::

To make the Wolverine outbox feature persist messages in the durable message storage, you need to explicitly make the 
outgoing subscriber endpoints (Rabbit MQ queues or exchange/binding, Azure Service Bus queues, TCP port, etc.) be
configured to be durable.

That can be done either on specific endpoints like this sample:

<!-- snippet: sample_make_specific_subscribers_be_durable -->
<a id='snippet-sample_make_specific_subscribers_be_durable'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.PublishAllMessages().ToPort(5555)

            // This option makes just this one outgoing subscriber use
            // durable message storage
            .UseDurableOutbox();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DocumentationSamples.cs#L82-L93' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_make_specific_subscribers_be_durable' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or globally through a built in policy:

<!-- snippet: sample_make_all_subscribers_be_durable -->
<a id='snippet-sample_make_all_subscribers_be_durable'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // This forces every outgoing subscriber to use durable
        // messaging
        opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DocumentationSamples.cs#L68-L77' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_make_all_subscribers_be_durable' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Storing Outgoing Messages Before a Handler Completes <Badge type="tip" text="7.0" />

When a handler runs inside transactional middleware, like a Marten session, an EF Core `DbContext` or one of the
other persistence integrations, the messages it sends are stored in the same database transaction as its own work.
Either all of it commits or none of it does.

A handler *without* that middleware is different. Wolverine stores each message it cascades or publishes to a
durable destination one at a time, after the handler has already returned, and sends each one as soon as it is
stored. Every one of those writes gets a few quick retries (four attempts over roughly 400 ms), but if the message
store is still refusing writes after that, the outgoing message is logged as discarded and the message that cascaded
it is *still marked as handled*. The outgoing message is lost, and an error in the logs is the only trace of it.

You can opt into a stricter behavior instead:

<!-- snippet: sample_persist_outgoing_messages_before_completion -->
<a id='snippet-sample_persist_outgoing_messages_before_completion'></a>
```cs
// Store every message a handler sends to a durable destination before any of them is sent,
// and treat a failure to store them as a failure of the message being handled
opts.Durability.PersistOutgoingMessagesBeforeCompletion = true;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/persisting_outgoing_messages_before_completion_5962.cs#L61-L67' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_persist_outgoing_messages_before_completion' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With this setting on, for a handler that has no transactional middleware:

1. When the handler returns, every message it sent to a durable destination is stored in **one batch**, before any of
   them is sent. In the relational database stores (PostgreSQL, SQL Server, MySQL, Oracle, SQLite, and the Marten,
   Polecat, Fisher and EF Core integrations that use them) the batch is a single database transaction, so either all of the
   handler's outgoing messages are stored or none of them are.
2. Storing the batch still gets the same short retries as any other durable write.
3. If the batch still can't be stored, that is a failure of the *message being handled*, and that message's
   [error handling policies](/guide/handlers/error-handling) decide what happens next, exactly as if the handler had
   thrown the exception itself. A retry runs the handler again, and a message that runs out of attempts is moved to
   the dead letter queue. Nothing the handler sent has gone out.
4. Once the batch is stored, the messages are sent, and the message being handled is marked as complete.

For `IMessageBus.InvokeAsync()`, a batch that can't be stored throws to the caller after any inline retries.

A few things to know:

* Messages to non-durable destinations are not part of the batch and are sent as before.
* The batch is atomic within one database. If one handler's outgoing messages belong in different databases, like
  separate tenant databases or an ancillary store, each database stores its own share in its own transaction, and a
  database that already committed is not rolled back if another one fails.
* The document stores that are not relational databases (RavenDB, CosmosDb) store the batch in two writes, one for
  the inbox and one for the outbox, so they are not atomic across the two.
* This setting changes nothing for handlers that already use transactional middleware. Those already store their
  outgoing messages in the handler's own transaction.
* This is still at-least-once messaging. A retry of the handler sends its outgoing messages again, and a process that
  dies after the batch is stored but before the source message is marked as handled will process that message again.

This setting is off by default.

### When a Commit Reports an Error but Went Through <Badge type="tip" text="7.5" /> {#commit-reports-an-error-but-went-through}

<!-- Jeremy to review -->
A database transaction can commit on the server and still look like a failure to your application, usually because the
network connection dropped before the reply came back. Wolverine then runs your error handling for the message, but the
handler's changes *and* its outgoing messages are already in the database.

The message itself isn't handled a second time as long as it was received through the durable inbox: a retry finds it
already marked as handled, and Wolverine won't move it to the dead letter storage.

As of 7.5, the outgoing messages go out as well. After a message handler with transactional middleware fails, Wolverine
checks the message store in the background for the messages that attempt had stored. If they're there, the commit went
through, and Wolverine releases them to the normal outbox (or inbox, for durable local queues) recovery, which sends them
within a few seconds of the database being reachable again. If the commit really did fail there's nothing stored, and
nothing is sent. Each message is still sent once, because the failed attempt never handed any of them to a sending agent.

The same check runs when Wolverine makes the commit outside of a message handler
([GH-7098](https://github.com/JasperFx/wolverine/issues/7098)):

* An HTTP endpoint with transactional middleware for Marten, Polecat, Fisher, EF Core, RavenDb or `[SqlTransaction]`. The
  client still gets the error response, because Wolverine doesn't know the outcome yet when it answers.
* `SaveChangesAndFlushMessagesAsync()` on an `IDbContextOutbox` or `IDbContextOutbox<T>`, and `SaveChangesAsync()` on an
  `IRavenDbOutbox`. The exception is still thrown to your code. If you call the same outbox again and that save succeeds,
  its messages are only sent once.

::: warning
For HTTP endpoints this check is part of the generated code. If you use pre-generated types, run `codegen write` again
after upgrading to 7.5. Endpoints generated by an earlier version keep working, just without the check.
:::

These cases are **not** covered, and their messages still wait for the stale outbox setting below, so leave
`OutboxStaleTime` on if you depend on them:

* A Marten, Polecat or Fisher session that you enrolled yourself with `IMartenOutbox`, `IPolecatOutbox` or
  `IFisherOutbox`. Your code calls `SaveChangesAsync()` on the session, so Wolverine never sees that call fail.
* CosmosDb outside of a message handler. Its outgoing messages aren't written in one transaction.

Before 7.5, all of those messages sat in the outbox until the node was stopped or the stale outbox setting picked them up
([GH-7091](https://github.com/JasperFx/wolverine/issues/7091)).

### Bumping out Stale Inbox/Outbox Messages <Badge type="tip" text="5.2" />

::: warning
Do **not** make the inbox timeout too low or you could accidentally make Wolverine try to replay messages that are happily floating
around in retries or just plain slow. Make the `InboxStaleTime` be at least longer than your longest expected message execution time
with a couple retries for good measure. Ask us how we know this is a potential problem...

Idempotency protections will help keep your system from having inconsistent state from accidentally having a message attempted to be handled multiple
times, but it's always best to not make your system work so hard.
:::

The inbox clock starts over whenever a node claims a message -- when it's received, when a different node recovers
it, or when a scheduled retry comes due -- and Wolverine only bumps messages that are waiting to run, never scheduled
ones. That means a message bouncing through durable retries isn't going to get replayed underneath itself anymore.

Wolverine also keeps the clock running for any message a node is still holding onto, whether it's sitting in a durable
listener's local queue or its handler is actually running. A few times per `InboxStaleTime` window, each durable
listener tells the database "I've still got these," so a handler that legitimately takes longer than `InboxStaleTime`
or a big local backlog isn't going to get a second copy started out from under it. That goes for a message that's been
handed off to a [batch](/guide/handlers/batching) too -- its row is kept alive until the whole batch is finished with
it -- and it works the same way when every tenant has its own database. A message a node has genuinely lost
track of gets no such heartbeat, and that's exactly the kind of stuck message this setting exists to bump.

It should *not* be possible for there to be any path where a message gets "stuck" in the outbox tables without eventually
being sent by the originating node or recovered by a different node if the original node goes down first. However, it's 
an imperfect world. If you are using one of the relational backed message stores for Wolverine (PostgreSQL, SQL Server, MySQL, SQLite, or Oracle),
you can "bump" a persisted record in the `wolverine_outgoing_envelopes` to be recovered and sent by the outbox by
setting the `owner_id` field to zero.

::: info
Since 7.0 both thresholds default to 1 hour (outside `ServerlessWithOutbox`, which has its own defaults), and the
`timestamp` columns they need are always created. Set either to `null` to turn it off, or call `opts.RestoreV6Defaults()`
for the 6.x behaviour, where they were off and opting in required a database migration.
:::

You also have this setting to force Wolverine to automatically "bump" any older messages that seem to be stalled in
the outbox table or the inbox table:

<!-- snippet: sample_configuring_outbox_stale_timeout -->
<a id='snippet-sample_configuring_outbox_stale_timeout'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Bump any persisted message in the outbox tables
        // that is more than an hour old to be globally owned
        // so that the durability agent can recover it and force
        // it to be sent
        opts.Durability.OutboxStaleTime = 1.Hours();
        
        // Same for the inbox, but it's configured independently
        // This should *never* be necessary and the Wolverine
        // team has no clue why this could ever happen and a message
        // could get "stuck", but yet, here this is:
        opts.Durability.InboxStaleTime = 10.Minutes();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DocumentationSamples.cs#L281-L298' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_outbox_stale_timeout' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Note that this will still respect the "deliver by" semantics. This is part of the polling that Wolverine normally does
against the inbox/outbox/node storage tables. Note that this will only happen if the setting above has a non-null
value.

## Using the Inbox for Incoming Messages

On the incoming side, external transport endpoint listeners can be enrolled into Wolverine's transactional inbox mechanics
where messages received will be immediately persisted to the durable message storage and tracked there until the message is
successfully processed, expires, discarded due to error conditions, or moved to dead letter storage.

To enroll individual listening endpoints or all listening endpoints in the Wolverine inbox mechanics, use
one of these options:

<!-- snippet: sample_configuring_durable_inbox -->
<a id='snippet-sample_configuring_durable_inbox'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.ListenAtPort(5555)

            // Make specific endpoints be enrolled
            // in the durable inbox
            .UseDurableInbox();

        // Make every single listener endpoint use
        // durable message storage
        opts.Policies.UseDurableInboxOnAllListeners();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DocumentationSamples.cs#L98-L113' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_durable_inbox' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<Badge type="tip" text="7.5" /> The durable inbox needs a message store, such as `PersistMessagesWithPostgresql()`,
`PersistMessagesWithSqlServer()` or Marten's `IntegrateWithWolverine()`. Without one, a durable listener on an external
transport refuses to start with an [`InvalidListenerConfigurationException`](/errors/invalid-listener-configuration-exception).
Before 7.5 it started, stored nothing, and still acknowledged each message to its broker as soon as it was received, so
a crash or restart lost every message that had not been handled yet. Anything that turns on the durable inbox counts,
including `UseDurableInboxOnAllListeners()` and the `ProcessConcurrentlyByKey()` option of the Kafka and Azure Event Hubs
transports. Durable [local queues](#local-queues) are not affected.

### Batched Inbox Writes <Badge type="tip" text="6.30" />

The durable inbox costs two database writes per message: the `INSERT` when the message arrives, and
the `UPDATE` that marks it handled when the handler finishes. Neither is issued one message at a time
under load. Wolverine coalesces both into short micro-batches:

- **Arrival**: transports that receive in batches (SQS, Azure Service Bus, Pub/Sub) hand the whole
  batch to the inbox in one round trip, and the one-at-a-time push transports (RabbitMQ, Kafka)
  accumulate deliveries for up to 5ms -- or `MaximumMessagesToReceive` (default 100), whichever comes
  first -- before one batched insert.
- **Completion**: concurrent handler completions share one batched mark-as-handled `UPDATE` (up to
  `DurabilitySettings.MarkAsHandledBatchSize` of them, default 100). One flush is in flight at a
  time and everything that completes while it runs joins the next one, so batches form from
  concurrency alone: a lone completion is flushed immediately, nothing waits on a timer, and every
  completion still waits for its own `UPDATE` to land before the message counts as handled -- a
  tracked session finishing still means the inbox row is `Handled`. A batch that fails for any
  reason falls back to marking each message individually, with retries, so nothing is lost -- only
  the round trip is shared. A message already marked handled inside a transactional middleware's own
  transaction is skipped. Since 7.3 the batch is one set-based `UPDATE` for each destination in it
  (`id = ANY(...)` on PostgreSQL, the `EnvelopeIdList` table type on SQL Server, an `IN` list on MySQL,
  SQLite and Oracle), where it used to be one `UPDATE` per message; a partitioned PostgreSQL inbox keeps
  one statement per message. A row that another execution already marked handled is left alone, so it
  keeps its own `keep_until`.

The result is that under load the inbox cost is paid per batch rather than per message on both the
way in and the way out. `MaximumMessagesToReceive(1)` on a RabbitMQ or Kafka endpoint gives strict
one-at-a-time persistence on arrival; `opts.Durability.MarkAsHandledBatchSize = 1` does the same for
completion. None of this batching exists on 5.x, so if you're seeing durable inbox overhead on 5.x, upgrading may be
all you need.

### Bounding Broker Redeliveries <Badge type="tip" text="6.30" />

There is one failure the inbox's own deduplication cannot get you out of on its own. Suppose a delivery
reaches Wolverine, is written to the inbox, and then the *settle* back to the broker fails -- a dropped
connection, an expired lock, a channel that closed underneath the ack. The broker never heard the
acknowledgement, so it redelivers. The inbox correctly recognizes the redelivery as a duplicate and refuses
it, Wolverine tries to settle it again, that settle fails again, and the broker delivers it once more.

**Nothing counted in your process can stop that loop.** Every redelivery arrives as a brand new envelope,
so `Envelope.Attempts` and the ack-attempt budget both restart at zero each time around. The broker's own
delivery count is the only counter that survives the boundary, which is exactly why
`Envelope.BrokerDeliveryCount` exists.

`MaximumBrokerRedeliveries` puts a ceiling on it. Past the limit, an undeliverable duplicate is moved to the
dead letter queue instead of being settled one more time:

```csharp
opts.Durability.MaximumBrokerRedeliveries = 5;
```

The default is **0, meaning off** -- the broker's own redelivery limit stays in charge and nothing changes.
That default is why this is additive for every existing application.

**It reads whatever native signal the transport already carries:**

| Transport | Signal | Always present? |
| --- | --- | --- |
| Azure Service Bus | `DeliveryCount` | Yes |
| Amazon SQS | `ApproximateReceiveCount` | Yes |
| RabbitMQ | the `x-death` count header | **No** -- see below |
| Everything else | n/a | No signal, so the setting has no effect |

A transport that reports no count leaves `Envelope.BrokerDeliveryCount` null and is simply unaffected.
Wolverine does not guess a count from anything else.

::: warning Three things to know before you set it
**It is a delivery count, not a redelivery count**, despite the property name. The first delivery is `1` on
both Azure Service Bus and SQS, so `MaximumBrokerRedeliveries = 3` permits three deliveries and dead-letters
on the fourth. A message delivered exactly the permitted number of times still gets to run.

**RabbitMQ only reports a count after a dead-letter cycle.** The `x-death` header is written when a message
is rejected through a dead-letter exchange; a plain `nack`-with-requeue does not add one. So on a RabbitMQ
endpoint that is requeueing rather than dead-lettering, there is no count to bound and this setting does
nothing.

**It only applies where the loop actually turns** -- the durable inbox's duplicate path. This is not a general
purpose retry limit, and it does not bound ordinary handler failures; that is what
[error handling policies](/guide/handlers/error-handling) are for. It also needs the listener to support a
native dead letter queue, since dead-lettering is the escape. Without one, Wolverine falls through to the
ordinary settle and behaves exactly as it did before.
:::

#### The in-process counterpart

`MaximumAckAttempts` (default `3`) bounds the *other* half of the same problem: how many times Wolverine
will retry a single settle before giving up and letting the broker redeliver.

The reason it is a budget carried on the envelope rather than a per-block retry count is that the durable
completion path stacks two retry blocks -- the receiver's complete block, then the transport's own channel
callback -- and each one bounded its own attempts independently. Their budgets multiplied rather than
combined, so what read as "three attempts" was really nine broker round trips, with neither block able to
see the other's count.

```csharp
opts.Durability.MaximumAckAttempts = 3;
```

The two are deliberately different tools. `MaximumAckAttempts` limits the effort spent on one delivery
inside one process; `MaximumBrokerRedeliveries` limits how many times a message may come back *around*
after that effort was abandoned. Neither one substitutes for the other, which is why both exist.

### Who Recovers the Inbox <Badge type="tip" text="6.22" />

An incoming envelope in durable storage is either owned by a specific node (its `owner_id` is that node's
assigned number) or it is *unowned* -- `owner_id = 0`, meaning "any node may claim this". Messages become
unowned when the node that owned them dies ungracefully and another node releases its ownership, and when
replayed dead letter messages are moved back into the inbox. Getting those unowned messages back into a
running listener is what "inbox recovery" means.

Which node does that recovery depends on the endpoint's `ListenerScope`:

| Listener | Recovered by | Why |
| --- | --- | --- |
| `CompetingConsumers` (the default) | The **durability agent** for that message database | Every node is listening, so whichever node holds the database's durability agent can safely claim the messages and process them locally |
| `Exclusive` (`ExclusiveNodeWithParallelism()`, `ListenWithStrictOrdering()`) | The **node currently hosting the listener** | Only one node is listening. A different node claiming the messages would strand them again |
| `PinnedToLeader` (`ListenOnlyAtLeader()`) | The **node currently hosting the listener** | Same reason |

The distinction matters because the durability agent is **assigned per message database**, and those
assignments are distributed across the cluster completely independently of the listener agents. So the node
running the durability agent for a database is frequently *not* the node running that database's exclusive
listener. If the durability agent were in charge of recovery for an exclusive endpoint, the two agents would
deadlock: the agent would refuse to recover because its local listener isn't accepting, and the listening node
would never look. (That was [GH-3590](https://github.com/JasperFx/wolverine/issues/3590), fixed in 6.22.)

So for single node listeners, Wolverine inverts the ownership:

* The per-database durability agents **never claim** inbox messages for endpoints whose `ListenerScope` is not
  `CompetingConsumers`. They keep doing everything else for those endpoints -- releasing a dead node's
  ownership, [bumping stale inbox rows](#bumping-out-stale-inbox-outbox-messages), expiring messages.
* The node that currently holds the listener recovers them itself, starting the moment the listener reaches
  `Accepting` and then re-checking on the `Durability.ScheduledJobPollingTime` cadence for as long as it stays
  `Accepting`. The repeat matters: a dead node's messages are released back to `owner_id = 0` later, by
  whichever node holds that database's durability agent, and that is usually *after* the exclusive listener has
  already restarted somewhere else.
* That sweep covers **every** database that can hold inbox rows for the listener: the main store, every tenant
  database when you use a separate database per tenant (including tenant databases provisioned at runtime), and
  any [ancillary stores](/guide/durability/marten/ancillary-stores). For a SQL Server, MySQL, Oracle or SQLite
  queue with a database per tenant, the listener for each database stamps that database's own address on the
  messages it receives, so in each database the sweep looks at that address as well as the queue's. (Before 7.5,
  those messages were never recovered.) <!-- Jeremy to review --> On PostgreSQL, such a queue listens through one agent per database, and that agent's listener recovers the messages at its database's address on whichever node runs it; the durability agent leaves them to it. (Before 7.5, the listener for each database ignored the queue's settings, such as the durable inbox and `ListenWithStrictOrdering()`, and a node that did not run it could recover its messages into a local queue.) <!-- Jeremy to review -->
* A listener that is latched, paused, or already at its `BufferingLimits` recovers nothing, exactly as with the
  durability agent -- circuit breaking behaves the way it always has.

None of this is configurable, and it works the same in `Solo` mode as in `Balanced`. The practical consequence
worth remembering: **if no node in the cluster is running an exclusive endpoint's listener, that endpoint's
unowned inbox messages stay put by design.** They are recovered promptly once a listener activates. See
[Exclusive Node Processing](/guide/messaging/exclusive-node-processing#inbox-recovery-ownership).

### One Slow Destination Doesn't Hold Up Recovery <Badge type="tip" text="7.0" />

The durability agent recovers each destination on its own, so a destination that is slow to take its messages
doesn't hold up any other destination. That could be a sequential listener whose handler is still busy, or a broker
that isn't accepting sends. Inbox and outbox recovery don't wait on each other either, and this is the same for
every message store.

While a destination is still taking what was recovered for it, later recovery passes skip it, and nothing more is
claimed for it until it has taken that. The rest of its messages stay in the database for any node to pick up, so a
stuck destination never ends up with more than one page of recovered messages in memory, and a sequential listener
is never handed a second message while it is still running the first.

The same goes for the flush after a transaction commits. If one destination makes the flush wait, the messages for
the other destinations still go out while it waits. Each destination still gets its own messages one at a time and
in the order they were published, and the flush still finishes only once every destination has its messages.

## When a Tenant Database Is Down <Badge type="tip" text="6.42" />

Let's say you're using [multi-tenancy through separate databases](/guide/handlers/multi-tenancy), and you've
got a durable listener on a single endpoint that's serving every one of your tenants. Now one tenant's
database goes down, or just stops accepting connections for a while. What happens to everybody else?

Wolverine tries hard to keep the blast radius down to the tenant that's actually broken, but the behavior is
worth knowing about before you're reading logs at two in the morning.

### A tenant database failure is scoped to that tenant

When Wolverine can't write an incoming envelope to a *tenant* database, that failure is tenant-scoped. Those
envelopes are deferred back to the broker, and the listener keeps right on running for every other tenant. You
get one warning per batch:

```
warn: Inbox write failed for 1 envelope(s) against one or more tenant databases at rabbitmq://queue/incoming.
      The listener keeps running; those envelopes are deferred back to the broker
```

That's it. No error, and no pause.

### A main store failure pauses the listener

A failure that reached the **main** store is a different animal, because at that point nothing can be
persisted at all. The listener pauses for inbox recovery:

```
warn: Inbox database unavailable for rabbitmq://queue/incoming. Signaling listener to pause.
warn: Paused listener at rabbitmq://queue/incoming — inbox database unavailable
```

::: warning
That pause is **indefinite**. Nothing resumes a paused listener except Wolverine's own health probe, which
retries on a 2 second back-off that grows by half each time up to a 30 second ceiling, and then keeps going at
that rate forever. "Paused" reads like it's temporary and self-limiting, so it's worth saying plainly: the
listener comes back when the database comes back, and not before.
:::

<!-- Jeremy to review -->
Pausing drains the listener, waiting up to `DurabilitySettings.DrainTimeout` (30 seconds by default) for the
messages it is running. <Badge type="tip" text="7.0" /> A message still running after that keeps its inbox row
until it finishes, so no other node can pick up a message that is still executing. A message that was only
waiting in the listener's queue never started, so its row is handed back as soon as the drain gives up, and it
runs once the listener is back rather than after the slowest running handler. A release that hits a database
that is still down is retried, backing off up to 30 seconds, until it lands or the host stops.
For a SQL Server, MySQL, Oracle or SQLite queue with a database per tenant, the rows the listener for each
database received are handed back in that database too. (Before 7.5 they stayed owned by the node until it
stopped.) <!-- Jeremy to review -->

<!-- Jeremy to review -->
The same holds when the node shuts down. <Badge type="tip" text="7.0" /> A message still running when the shutdown's
drain gives up keeps its inbox row out of the release of everything the node owns, so another node can't start it
while this one is still running it. Once the node is gone, another node's orphaned message sweep hands the row back
and the message runs again.

The probe only tests the **main** store. It used to run across every active tenant database, which meant one
unrelated tenant's outage could hold a listener paused for the entire time that tenant was down, even though
the main store had been healthy the whole while.

<!-- Jeremy to review -->
The listener reports `Paused` while it waits, and `Accepting` once it is back. <Badge type="tip" text="7.5" /> Before 7.5
it reported `Stopped`.

The slots of a [globally partitioned topology](/guide/messaging/partitioning#when-the-inbox-is-unavailable) pause like any
other listener. <Badge type="tip" text="7.5" /> Before 7.5 they didn't, and each message went round between the broker and
your application until the database was back.

### What the redelivery costs you

A deferred envelope goes straight back to the broker and comes straight back to you. There's no delay anywhere
on that path on any transport, so while a tenant's database is down, its stranded messages retry as fast as
that database can refuse a connection. On a real deployment that's been measured at a few hundred turns a
second from a *single* stranded message.

That's a problem in itself. Each turn used to open a connection, and a host with a hundred stranded messages
could work its way through most of its ephemeral ports -- ports it shares with the broker, the telemetry, and
every healthy tenant's connections.

So Wolverine puts a brake on it. Once a tenant's store refuses a write, that store's writes are held for a
short cycle and refused *without opening a connection*, and exactly one probe per cycle is let through to find
out whether the database is back. A success releases it immediately. The message still goes around and around
while its database is down, but it stops costing you a connection every time.

```csharp
opts.Durability.TenantWriteBrakeCycle = 2.Seconds();
```

::: tip
Two seconds is the default and honestly it's fine for most systems. Raise it if you'd rather not have a
struggling database poked so often, and accept that Wolverine will take a little longer to notice it's
recovered.
:::

An [ancillary store](/guide/durability/marten/ancillary-stores) gets the same brake <Badge type="tip" text="7.5" />, with
the same `TenantWriteBrakeCycle`. While it's down, the messages for it go back to the broker without opening a connection
to it, and one write per cycle finds out whether it's back. The brake is kept per store and shared by every listener in
the application. A write it holds back is reported as an
[AncillaryStoreBrakedException](/errors/ancillary-store-braked-exception), so you can tell it apart from the database
actually refusing you. An ancillary store with a database per tenant isn't braked as a whole, because that would hold back
its tenants whose databases work; each of its tenant databases has a brake of its own instead.

### A short wait before the message goes back <Badge type="tip" text="7.5" />

A message whose own store refused it -- one tenant's database, or an [ancillary store](/guide/durability/marten/ancillary-stores) --
now waits a little before it goes back to the broker, so it no longer goes around as fast as the store refuses it.
The listener keeps running the whole time, so the messages for every store that works keep coming. That goes for an
ancillary store too: its failure doesn't pause the listener.

A waiting message hasn't been acknowledged, so it holds one place of the broker's prefetch. Only a few wait at once on
each listener -- by default half the listener's `MaxDegreeOfParallelism`, which is a quarter of RabbitMQ's default prefetch
for a durable listener. The others go back to the broker at once, as before.

```csharp
// How long a message waits before it goes back. TimeSpan.Zero turns the wait off
opts.Durability.StoreOutageRedeliveryDelay = 1.Seconds();

// How many messages one listener holds while they wait. Keep it well below the prefetch
opts.Durability.StoreOutageWaitingLimit = 5;
```

Wolverine never probes the store that is down for this. Each message tries its own write -- or, while the store's
[brake](#what-the-redelivery-costs-you) holds it, is refused without one -- and the first one after the store is back is
stored and handled.

### What you should expect to see

| What happened | What you'll see |
| --- | --- |
| One tenant's database is down | A `Warning` per deferral, the listener still running, and that tenant's messages retrying until it's back |
| The main store is down | A `Warning` that the listener paused, then nothing until the probe succeeds |
| A tenant is down and you're using the brake | The same warnings, but one connection attempt per store per cycle instead of hundreds per second |
| An ancillary store is down <Badge type="tip" text="7.5" /> | A `Warning` per deferral, the listener still running, one connection attempt per cycle, and an `AncillaryStoreBrakedException` for each write held back |

If you see a durable listener paused and the tenant databases look healthy, check the main store. That's the only
thing that pauses a durable listener. An inline or native-ack listener pauses when the store can't take its failed
messages' retries or dead letters, described next.

## When the Store Can't Settle a Failed Message <Badge type="tip" text="7.5" /> {#store-cant-settle-a-failed-message}

<!-- Jeremy to review -->
An inline listener (`ProcessInline()`) or a native-ack listener (`ProcessInParallelWithNativeAcks()`) doesn't
write a message to the inbox when it arrives. The broker delivery is the only copy until the message is
settled. When a handler fails, some error actions settle the message by writing it to the message store:

* `ScheduleRetry()` on a transport without native scheduling, which stores the retry in the inbox
* `MoveToErrorQueue()` when dead letters go to Wolverine's own storage (`DeadLetterQueueMode.WolverineStorage`)

Before 7.5, if that write failed because the database was down, the delivery was acknowledged anyway, and the
message was gone: not in the broker, not in the inbox, not in the dead letter table. A database outage of a few
seconds could drain a whole queue.

Now the delivery is never acknowledged until its retry or dead letter is stored. What happens instead depends on
whether the store looks down:

* **The store is down.** The write failed, and a probe of the store (the same database round trip the inbox
  health probe uses) fails too. The delivery goes back to the broker straight away, and the listener pauses. It
  doesn't keep pulling messages whose failures it can't store. A probe then checks the store, starting after 1
  second and backing off by half each time to a 30 second ceiling. When the store answers, the listener starts
  again. You get one warning when the listener pauses and one when it resumes, not one per message:

```
warn: Pausing the listener at rabbitmq://queue/incoming because the message store is unavailable and cannot
      store the retries or dead letters of failed messages. Those messages are handed back to the broker, and
      the listener starts again once the store answers
warn: Resumed the listener at rabbitmq://queue/incoming: the message store is available again
```

* **The store answers, but the write still fails.** That's something about this write rather than an outage,
  like a full disk. The listener keeps running. Wolverine tries the write again a few times over about 18
  seconds while the delivery stays unacknowledged, and if it still can't be stored, the delivery goes back to the
  broker to be delivered again.

* **The store has more than one database.** With [separate tenant databases](/guide/handlers/multi-tenancy),
  including Marten or Polecat database-per-tenant, one tenant database being down must not stop the listener for
  every other tenant. The listener never pauses for these stores. A failed write gets the same retries and is
  then handed back to the broker.

Messages that were already running when the listener paused finish normally. If one of them fails and its retry
or dead letter can't be stored either, it goes back to the broker too. A message the listener had already
taken out of the inbox (a scheduled retry that came due, or a dead letter being replayed) has no broker delivery
to go back to. Its inbox row is released so any node can pick it up. If the store can't take that release
because it's down, the listener keeps the message and releases it once the store is back, so it runs again in
seconds rather than after `InboxStaleTime`.

::: warning
While the database is down, a message whose retry or dead letter can't be stored keeps coming back from the
broker. That's deliberate: being redelivered is better than being lost. It does mean `Attempts` and your
broker's redelivery counters go up during an outage, and an error policy that counts attempts may reach its
last step sooner than it otherwise would.
:::

The error action that failed is the only thing that changes here. If an error action throws for any other
reason, for example a bug in a custom action, the message is still acknowledged and logged as before. A
custom action that calls `MoveToDeadLetterQueueAsync()` and doesn't catch the `DeadLetterMoveFailedException`
it throws is safe as well. Wolverine knows the delivery went back to the broker and won't complete it afterwards.

## Local Queues

When you mark a [local queue](/guide/messaging/transports/local) as durable, you're telling Wolverine to ensure that every message published
to that queue be stored in the backing message database until it is successfully processed. Doing so makes even the local queues be able
to guarantee eventual delivery even if the current node where the message was published fails before the message is processed.

To configure individual or set durability on local queues by some kind of convention, consider these possible usages:

<!-- snippet: sample_durable_local_queues -->
<a id='snippet-sample_durable_local_queues'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Policies.UseDurableLocalQueues();

        // or

        opts.LocalQueue("important").UseDurableInbox();

        // or conventionally, make the local queues for messages in a certain namespace
        // be durable
        opts.Policies.ConfigureConventionalLocalRouting().CustomizeQueues((type, queue) =>
        {
            if (type.IsInNamespace("MyApp.Commands.Durable"))
            {
                queue.UseDurableInbox();
            }
        });
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DocumentationSamples.cs#L118-L139' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_durable_local_queues' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Message Identity <Badge type="tip" text="3.7" />

Wolverine was originally conceived for a world in which micro-services were all the rage for software architectures. 
The world changed on us though, as folks are now interested in pursuing [Modular Monolith architectures](/tutorials/modular-monolith) where
you may be trying to effectively jam what used to be separate micro-services into a single process. 

In the "classic" Wolverine configuration, incoming messages to the Wolverine transactional inboxes use the message id
of the incoming `Envelope` objects as the primary key in message stores. Which breaks down if you have something like this:

![Receiving Same Message 2 or More Times](/receive-message-twice.png)

In the diagram above, I'm trying to show what might happen (and it has happened) when the same Wolverine message is sent
through an external broker and delivered more than once to the same downstream Wolverine application. In the "classic"
mode, Wolverine will treat all but the first message as duplicate messages and reject them -- even though you mean
these messages to be handled separately by different message handlers in your modular monolith.

Not to worry, you can now opt into this setting to identify an incoming message by the combination of message id *and*
destination:

<!-- snippet: sample_configuring_message_identity_to_use_id_and_destination -->
<a id='snippet-sample_configuring_message_identity_to_use_id_and_destination'></a>
```cs
var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "receiver2");
        
        // This setting changes the internal message storage identity
        opts.Durability.MessageIdentity = MessageIdentity.IdAndDestination;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/SqlServerTests/Persistence/SqlServerMessageStore_with_IdAndDestination_Identity.cs#L54-L63' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_message_identity_to_use_id_and_destination' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This might be an important setting for [modular monolith architectures](/tutorials/modular-monolith). 

<Badge type="tip" text="7.0" /> `IdOnly` is still the default in 7.0. Since every handler type of a message type now gets
its own handler chain, and conventional or sticky routing can give each chain a broker queue of its own, Wolverine logs
a warning at startup naming the message types whose handler chains are bound to more than one durable listening
endpoint of an external transport. If your broker can deliver one message to more than one of those endpoints, every
copy has the same envelope id, and under `IdOnly` the inbox rejects all but the first. That's when you want
`IdAndDestination`. Local queues are not affected, because a local route always sends a new envelope with an id of its
own. <!-- Jeremy to review -->
