# Idempotent Message Delivery

::: tip
There is nothing you need to do to opt into idempotent, no more than once message deduplication other than to be using the durable inbox
on any Wolverine listening endpoint where you want this behavior. 
:::

::: warning
Under `Durability.EnableInboxPartitioning` on PostgreSQL the inbox primary key gains the `status` column, so
uniqueness is only enforced *within* a status partition. A message still inside the `KeepAfterMessageHandling`
retention window sits in the `handled` partition, and the inbox insert looks there itself, so a redelivery is
still discarded. The guarantee is weaker only at the edges: a redelivery stored at the very moment the first
copy is being marked handled can run a second time, and one that arrives while a retry is parked is run in the
retry's place. See [PostgreSQL](/guide/durability/postgresql) for the full statement.
:::

When applying the [durable inbox](/guide/durability/#using-the-inbox-for-incoming-messages) to [message listeners](/guide/messaging/listeners), you also get a no more than once, 
[idempotent](https://en.wikipedia.org/wiki/Idempotence) message delivery guarantee. This means that Wolverine will discard
any received message that it can detect has been previously handled. Wolverine does this with its durable inbox storage to check on receipt of a 
new message if that message is already known by its Wolverine identifier. 

Instead of immediately deleting message storage for a successfully completed message, Wolverine merely marks that the message is handled and keeps
that message in storage for a default of 5 minutes to protect against duplicate incoming messages. To override that setting, you have this option:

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

[Improving Wolverine through Chaos Testing](https://jasperfx.net/news/improving-wolverine-through-chaos-testing) describes how these guarantees are tested against killed processes and lost databases.

## Messages from producers that aren't Wolverine

All of the above hinges on the incoming message having the same envelope id every time the broker hands it to
you. A message published by Wolverine always does, because Wolverine sends its envelope id in its own `id` header.
A message from *some other producer* -- raw JSON, a binary-mode CloudEvent, a message from a Node.js or Java
service -- doesn't have that header. Before 6.57, Wolverine gave such a message a brand new id every time it was
read, so a broker redelivery looked like a brand new message to the inbox and got handled twice.

Now, when an incoming message doesn't come with an id of its own, Wolverine derives one from the broker's own
identity for that message. Every delivery of the same message gets the same id, and a redelivery is discarded
as a duplicate just like it would be for a Wolverine-produced message. Two rules hold on every transport:

* An `id` header from Wolverine, or an id that your own custom envelope mapper assigns, always wins. The derived
  id only fills in when there's nothing else.
* Two independent subscriptions to the same message -- two Kafka consumer groups, two Pulsar subscriptions, two
  SQS queues subscribed to one SNS topic -- get two different ids, so each one still handles the message once.

Here's what each transport derives the id from:

| Transport | The id is derived from | Endpoint modes |
|---|---|---|
| [Kafka](/guide/messaging/transports/kafka) | broker, tenant, consumer group, topic, partition and offset | Durable |
| [Azure Event Hubs](/guide/messaging/transports/azureeventhubs/) | broker, consumer group, event hub, partition, sequence number and the time the event arrived | Durable |
| [Amazon SQS](/guide/messaging/transports/sqs/) | broker, tenant, queue, and the SNS notification's `MessageId` if SNS wrapped the message, the fragment set id for a fragmented message, or else the SQS `MessageId` | All |
| [GCP Pub/Sub](/guide/messaging/transports/gcp-pubsub/) | subscription and Pub/Sub message id, for both pull and push | All |
| [NATS JetStream](/guide/messaging/transports/nats) | broker, tenant (for tenants with their own connection), stream name and creation time, consumer, and stream sequence | Durable |
| [Apache Pulsar](/guide/messaging/transports/pulsar) | broker, tenant, subscription, topic and `MessageId` | Durable |
| [Redis Streams](/guide/messaging/transports/redis) | broker, tenant, database, consumer group, stream key and entry id | Durable |
| [Rabbit MQ](/guide/messaging/transports/rabbitmq/) | the AMQP `message-id`, if it's a GUID | All |
| [Azure Service Bus](/guide/messaging/transports/azureservicebus/) | the Service Bus `MessageId`, if it's a GUID | All |

A few things to know:

* The NATS id includes the stream's creation time because deleting and recreating a stream starts its sequence
  numbers over at 1. Without it, a brand new message could be mistaken for an old one the inbox still remembers.
* **MQTT and core NATS are not covered.** Neither one gives a message any identity that survives a redelivery
  (core NATS doesn't redeliver at all), so there's nothing stable to derive an id from. If you need deduplication
  for messages from non-Wolverine producers on those transports, have the producer send a GUID in the `id` header,
  or use [logical message deduplication](#logical-message-deduplication) below.
* A structured-mode CloudEvent whose `id` isn't a GUID doesn't get this protection yet, except on Amazon SQS. See
  [Deduplicating CloudEvents](/tutorials/interop#deduplicating-cloudevents).
* The inbox still only remembers a handled message for `KeepAfterMessageHandling`, and the narrow
  `EnableInboxPartitioning` caveat at the top of this page still applies.
* The derived ids are hashes, so they're effectively random. If your inbox is in SQL Server, see the note on
  [optimized envelope ids for SQL Server](/guide/durability/sqlserver#optimized-envelope-ids-for-sql-server).
* Rewinding a consumer group, cursor or subscription on purpose *within* the `KeepAfterMessageHandling` window
  will now skip the messages the inbox still remembers, exactly as it always has for Wolverine-produced messages.
  If you really mean to process them again, wait out the window or use the transport's replay support.

## Logical Message Deduplication <Badge type="tip" text="6.31" />

::: warning
Since 7.0 the storage for this is on by default: every message store provisions a
`wolverine_deduplication_hashed` table and a cleanup job for it. In 6.x it was opt-in. Set
`opts.Durability.MessageDeduplicationMode = MessageDeduplicationMode.None` (or call `opts.RestoreV6Defaults()`)
to provision nothing. The storage alone deduplicates nothing; handlers and endpoints still opt in.
:::

Everything above keys on `Envelope.Id`, which identifies **one delivery**. That's helpful to make sure that Wolverine 
doesn't handle the exact same message more than once, but that's only keying off the Wolverine assigned message identity
and doesn't really help you when what you're concerned about is some logical message being accidentally sent to Wolverine
multiple times. Using the new *logical message deduplication* is allowing you to specify business logic concerns as
the identity for another level of protection.

For example:

> The operator clicked *Rebuild* twice. The console republished the command after a timeout. A
> scheduling agent pre-published tonight's 03:00 occurrence yesterday, and the scheduler published it
> again on the night. Should the projection rebuild four times?

Each of those is a *different* delivery of the *same intent*, so each carries a different
`Envelope.Id` and every one of them gets through. What is needed is an identity for the intent, and
that is what `DeduplicationId` is.

`Envelope.DeduplicationId` is a `string`, it is set by your application, and it round-trips on every
transport Wolverine supports under the `deduplication-id` wire header. The transports that carry the whole
serialized envelope (SQS, SNS, the database-backed queues, local queues, TCP) get it from Wolverine's own
serialization, and the brokers that map Wolverine's envelope onto native headers -- Rabbit MQ, Azure Service
Bus, Kafka, NATS, Pulsar, Redis, GCP Pub/Sub and MQTT -- write and read the same header, so you don't need
any transport-specific configuration. (Two transports also consume it natively: SQS/SNS FIFO queues and
topics, and GCP Pub/Sub.)

::: warning
Before this release, the header-mapping brokers dropped the id on the floor. If you put a `[Deduplicated]`
handler behind Rabbit MQ (or any of the brokers above) on an older Wolverine version, every copy arrived
without its id and went straight to the dead letter queue with a [`MissingDeduplicationIdException`](/errors/missing-deduplication-id-exception). Reading
the id off the message itself with `[Deduplicated(ValueSource.InputMember, ...)]` or
`[DeduplicationIdentity]` side-stepped the problem, because then the id never has to cross the wire at all.
:::

::: info
We probably should have added this feature ages ago, but we did so in 6.31 to get ready for Wolverine to have a first
class chron message scheduler and use the deduplication id as a way of preventing multiple executions in a chaotic world.
:::

### Turning it on

The storage is on unless you turned it off. A handler, HTTP endpoint or gRPC method still has to ask for
deduplication itself (below). This is the configuration with the default spelled out:

<!-- snippet: sample_enabling_message_deduplication -->
<a id='snippet-sample_enabling_message_deduplication'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.PersistMessagesWithPostgresql("connection string");

        // CompareByHash is the default as of 7.0, so this line only spells it out.
        // It provisions the "wolverine_deduplication_hashed" table -- nothing else
        // about your message storage changes. Set None to provision nothing.
        // CompareByHash compares ids by a binary SHA-256, so they mean the same thing
        // on every database engine
        opts.Durability.MessageDeduplicationMode = MessageDeduplicationMode.CompareByHash;

        // How long a logical id is honoured before the reaper removes it.
        // The default is 24 hours. This IS the guarantee, so size it against
        // how long a duplicate could plausibly arrive
        opts.Durability.DeduplicationWindow = 24.Hours();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DeduplicationSamples.cs#L37-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_enabling_message_deduplication' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
If a handler asks for deduplication and `MessageDeduplicationMode` is set to `None` (or
`RestoreV6Defaults()` put it back to `None`), Wolverine logs a
warning at startup and that handler **throws on its first message**. It is deliberately a warning
rather than a startup failure: `[Deduplicated]` lives on a handler type, and handler types are
discovered by every host that scans their assembly. In a modular monolith where one module wants
deduplication and a sibling host does not, a hard failure would stop the sibling from starting
through no fault of its own configuration.

What is *not* softened is the guarantee itself. A store that cannot enforce deduplication throws
rather than answering "yes, that's new" to every id, so a misconfigured host can never quietly
process a duplicate.
:::

### How two ids are compared <Badge type="tip" text="6.45" />

`MessageDeduplicationMode` has three values. Each one uses its own table, and no mode ever alters
another mode's table:

| Mode | Table | Comparison |
|---|---|---|
| `None` (6.x default) | neither | no deduplication |
| `CompareByHash` (7.0 default) | `wolverine_deduplication_hashed` -- a binary SHA-256 is the primary key, `deduplication_id` rides along as a plain column | identical on every engine |
| `CompareByString` | `wolverine_deduplication`, exactly as it has always been -- `deduplication_id` is the primary key | whatever the column's collation says |

`CompareByString` is what Wolverine shipped in 6.31, and it compares the ids as strings -- which in a
relational database means the column's collation decides, not your application. On PostgreSQL and SQLite
that is a byte comparison and the ids behave as written. On SQL Server and MySQL the default collations
are case-insensitive, and MySQL's is accent-insensitive too, so `Abc` and `abc` are one claim and so are
`José` and `Jose`; SQL Server's `varchar` additionally substitutes `?` for any character outside its code
page. The consequence is work wrongly refused as a duplicate -- never a duplicate let through -- and the
same ids behaving differently on different engines.

`CompareByHash` stores the SHA-256 of the id's UTF-8 bytes in a binary column and makes that the primary
key. Binary has no collation, so the comparison is the same everywhere. The readable `deduplication_id`
is still stored next to it, so a stuck claim can be identified by eye, but it deliberately carries no
unique constraint of its own -- if it did, a case-insensitive collation would still refuse `abc` after
`Abc` and nothing would have been fixed.

The two tables are separate because moving a primary key from a text column onto a binary one is not a
migration that can be applied in place -- on SQLite it is a full table rebuild. A second table means the
switch costs nothing: Wolverine creates the one the configured mode needs and leaves the other alone.

::: warning Upgrading
`Durability.EnableMessageDeduplication` was removed in 7.0; `true` meant `CompareByHash`, now the default.
An application that used the original `wolverine_deduplication` table provisions `wolverine_deduplication_hashed`
on its first deploy of 6.45 or later, unless it sets `CompareByString`. Nothing happens to the existing
`wolverine_deduplication` table: it is not altered, not dropped, and the claims in it are not lost. They
simply stop being consulted and are reaped on their own `expires`, so the table empties itself within
`DeduplicationWindow` and can be dropped by hand at any point after that.

Switching is lossless in both directions for the same reason. Setting
`MessageDeduplicationMode = MessageDeduplicationMode.CompareByString` goes back to the original table
with its claims intact, and switching forward again finds the hashed table still as it was.
:::

### Deduplicating a message handler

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

and on the publishing side:

<!-- snippet: sample_publishing_with_a_deduplication_id -->
<a id='snippet-sample_publishing_with_a_deduplication_id'></a>
```cs
public static ValueTask ScheduleNightlyRebuild(IMessageBus bus, string projectionName, DateTimeOffset occurrence)
{
    return bus.PublishAsync(new RebuildProjection(projectionName, occurrence), new DeliveryOptions
    {
        // The logical identity of the WORK, not of this particular delivery.
        // An operator double-click, a console republish, and an agent that
        // pre-published this occurrence yesterday all produce this same id
        DeduplicationId = $"{projectionName}|{occurrence:O}"
    });
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DeduplicationSamples.cs#L75-L88' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_publishing_with_a_deduplication_id' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A logical id is a `string` rather than a `Guid` on purpose: it is meant to be legible in the database
when someone is working out why a job did not fire.

The second message with that id never reaches your handler. It is discarded, acknowledged to the
broker, and logged at `Information` -- a duplicate that vanished without a trace would be
indistinguishable from a message that was lost.

### Where the id comes from

By default a message handler reads `Envelope.DeduplicationId`. You can point at a member of the
message itself instead, so publishers do not have to set `DeliveryOptions`:

<!-- snippet: sample_deduplicated_from_the_message_body -->
<a id='snippet-sample_deduplicated_from_the_message_body'></a>
```cs
public static class CreateOrderHandler
{
    // Derive the logical id from a member of the message itself rather than
    // asking every publisher to set DeliveryOptions
    [Deduplicated(ValueSource.InputMember, nameof(CreateOrder.Sku))]
    public static void Handle(CreateOrder command)
    {
        // create the order...
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DeduplicationSamples.cs#L90-L103' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_deduplicated_from_the_message_body' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`ValueSource.Header` reads an envelope header, and `ValueSource.Anything` uses the chain type's
natural default.

### Deriving the id on the publishing side <Badge type="tip" text="6.31" />

Everything above is the *receiving* half. On the publishing side, asking every call site to remember
`DeliveryOptions.DeduplicationId` is exactly the kind of repetition that eventually gets forgotten at
one call site and silently un-protects a message. So a message type can declare its own logical
identity once, the same way it can already declare a topic name with `[Topic]` or a saga id with
`[SagaIdentity]`:

<!-- snippet: sample_deduplication_identity_on_a_member -->
<a id='snippet-sample_deduplication_identity_on_a_member'></a>
```cs
// The message type declares its own logical identity once, and every publisher
// gets it -- no DeliveryOptions at any call site
public record ArchiveInvoice([property: DeduplicationIdentity] string InvoiceNumber, DateOnly AsOf);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DeduplicationSamples.cs#L13-L19' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_deduplication_identity_on_a_member' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

or, for a contract whose members you cannot decorate, name the member from the type:

<!-- snippet: sample_deduplication_identity_naming_a_member -->
<a id='snippet-sample_deduplication_identity_naming_a_member'></a>
```cs
// The same thing for a contract whose members you cannot decorate
[DeduplicationIdentity(nameof(ReceiveShipment.ShipmentId))]
public record ReceiveShipment(Guid ShipmentId, string Warehouse);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DeduplicationSamples.cs#L21-L27' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_deduplication_identity_naming_a_member' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Either form is applied as an `IEnvelopeRule` when the message is routed, so it reaches every
transport, the local queues, and the outbox alike. Non-string members are converted with
`ToString()`.

When the identity is not a single member -- or the message type is generated and you cannot put an
attribute on it at all -- configure it instead:

<!-- snippet: sample_deriving_deduplication_ids -->
<a id='snippet-sample_deriving_deduplication_ids'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.PersistMessagesWithPostgresql("connection string");
        opts.Durability.MessageDeduplicationMode = MessageDeduplicationMode.CompareByHash;

        // Compose the logical id from more than one member, or from anything
        // else you can reach from the message
        opts.MessageDeduplication.ByMessage<RebuildProjection>(
            x => $"{x.ProjectionName}|{x.OccurrenceUtc:O}");

        // Or, for generated message types you can neither decorate nor be
        // bothered writing a lambda for, use the first member that matches
        // one of these names
        opts.MessageDeduplication.ByMemberNamed("IdempotencyKey", "DeduplicationId");

        // Same thing as ByMessage<T>(), reached through the message type policies
        opts.Policies.ForMessagesOfType<CreateOrder>()
            .DeduplicateBy(x => $"{x.Sku}|{x.Quantity}");
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DeduplicationSamples.cs#L107-L130' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_deriving_deduplication_ids' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
Deriving an id does not deduplicate anything by itself. It only *stamps* `Envelope.DeduplicationId`.
Enforcement is still `[Deduplicated]` on the receiving handler or endpoint, plus
`Durability.MessageDeduplicationMode`. The two halves are deliberately separate: the publisher and
the consumer are frequently different applications, and the publisher should not have to know whether
anyone downstream is deduplicating.
:::

Precedence, when more than one of these could apply to the same message:

1. An explicit `DeliveryOptions.DeduplicationId` at the call site always wins.
2. Then anything registered on `opts.MessageDeduplication` (including
   `Policies.ForMessagesOfType<T>().DeduplicateBy()`), in registration order. Configuration beats the
   attribute on purpose -- an application should be able to override an identity baked into a
   contract it merely consumes.
3. Then `[DeduplicationIdentity]` on the message type.

No rule ever overwrites an id that is already set, and a rule that returns null or an empty string
leaves the message without one -- which is how you opt a particular message out.

### Required or optional?

`Required` defaults to `true`, and a message that arrives at a `[Deduplicated]` handler with no
logical id is dead-lettered with a `MissingDeduplicationIdException`.

That default is deliberately the strict one. The lenient reading is the dangerous one: a handler that
asked for deduplication and then quietly processed every unkeyed message would report itself as
protected while providing nothing, and the failure is invisible -- the traffic succeeds, the
duplicates run, and no log line distinguishes it from a working configuration.

Set `Required = false` when a mixed stream is genuinely expected:

<!-- snippet: sample_deduplication_with_optional_id -->
<a id='snippet-sample_deduplication_with_optional_id'></a>
```cs
public static class MixedTrafficHandler
{
    // Some publishers set a logical id and some do not. Those that do are
    // protected; those that do not are handled exactly as if the feature
    // were off, and pay no database round trip
    [Deduplicated(Required = false)]
    public static void Handle(CreateOrder command)
    {
        // ...
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DeduplicationSamples.cs#L153-L167' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_deduplication_with_optional_id' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Unkeyed messages on such a handler pay no database round trip at all.

### Applying it across many handlers

<!-- snippet: sample_requiring_deduplication_ids_by_policy -->
<a id='snippet-sample_requiring_deduplication_ids_by_policy'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.PersistMessagesWithPostgresql("connection string");
        opts.Durability.MessageDeduplicationMode = MessageDeduplicationMode.CompareByHash;

        // Apply logical deduplication to every handler matching a filter, instead
        // of decorating each one. Useful when the rule is "every create-style
        // command is deduplicated" and some of the handlers are not yours
        opts.Policies.RequireDeduplicationId(chain =>
            chain.MessageType.CanBeCastTo<ICreateCommand>());
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DeduplicationSamples.cs#L135-L150' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_requiring_deduplication_ids_by_policy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The filter is required rather than optional. Applying logical deduplication to *every* handler would
demand an id on traffic that has no business carrying one, and with `Required` defaulting to `true`
that turns into a dead-lettered message per unkeyed send.

### The deduplication window

`DeduplicationWindow` defaults to 24 hours, and it is the whole guarantee: past that window the same
logical id is accepted again.

It is deliberately **not** `KeepAfterMessageHandling`. That setting exists to absorb a broker
redelivery and defaults to five minutes, which would turn "idempotent" into "idempotent for a while" -- 
worse than no guarantee, because it holds in testing and fails in production. Size the window against
how long a duplicate could plausibly arrive: an operator double-click is seconds, a console republish
is minutes, an agent pre-publishing tomorrow's occurrences is a day.

When one handler's duplicates arrive on a different timescale from the rest, give it its own window
with `WindowInSeconds` on the attribute, as `[DeduplicatedWithResponse]` does for HTTP endpoints. `0`,
the default, uses `DeduplicationWindow`; a negative value fails when the chain is built.

<!-- snippet: sample_deduplicated_with_its_own_window -->
<a id='snippet-sample_deduplicated_with_its_own_window'></a>
```cs
public record DeviceStateReported(string DeviceId, string State);

public static class DeviceStateHandler
{
    // The vendor echoes a report within a minute or two, but legitimately
    // reports the same state again hours later. Ten minutes refuses the
    // echoes without refusing the genuine repeat
    [Deduplicated(WindowInSeconds = 600)]
    public static void Handle(DeviceStateReported message)
    {
        // ...
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DeduplicationSamples.cs#L169-L185' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_deduplicated_with_its_own_window' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Each claim stores its own expiry, so changing a window later leaves claims already recorded alone. The
same property works on `[Deduplicated]` HTTP endpoints and gRPC methods.

A background reaper deletes expired claims on its own timer
(`Durability.DeduplicationCleanupPollingTime`, default 5 minutes), in bounded batches, in its own
transaction. It logs how many claims it removed each cycle -- a count that keeps climbing is the signal
that the window is too long, the cadence too slow, or the volume higher than the settings assume.

An expired claim is still honoured until the reaper removes it, so a repeat can be refused for up to one
cleanup interval after its window. Keep a handler's `WindowInSeconds` well above that interval, or
shorten `DeduplicationCleanupPollingTime`.

### Failed handlers do not poison the id

If your handler throws, a retry gets through. This matters more than it sounds: without it, the first
failed attempt would permanently claim that logical id, every retry would be discarded as a duplicate
of its own failed attempt, and the work would silently never happen while the logs reported successful
deduplication.

Wolverine gets there two different ways, and which one you get depends on where the claim can be
written.

**The claim rides your transaction.** On a chain that commits through a Marten, Polecat or Fisher session -- an
`[Aggregate]`/`[WriteAggregate]` handler, an endpoint with `AutoApplyTransactions`, anything with a
`SaveChangesAsync` -- the claim is queued onto that same unit of work. It is written if and only if your
transaction commits. A handler that throws never commits, so it never claimed; an HTTP endpoint that
answers a `ProblemDetails` 404 returns before the commit, so it never claimed either. There is nothing
to undo, which also means there is no window in which a prompt retry could see a claim for work that
never happened.

::: warning
With a **database per tenant** this does not apply, however the chain commits. The claims live in the
main database and the session commits to a tenant one, so queueing the claim onto that unit of work
would be riding the wrong transaction. Wolverine refuses it and uses the compensating path below
instead -- which means a handler that throws *did* claim, and relies on the release to undo it.
:::

EF Core chains get the same treatment when the EF Core middleware runs in its default
`TransactionMiddlewareMode.Eager` mode against a single, non-tenanted `DbContext` and a relational message
store. The claim is written on the `DbContext`'s own connection, inside the transaction the middleware
began, before your handler runs. Because EF Core already holds the transaction at that point, a
concurrent caller with the same key waits on the first one's uncommitted claim and is refused once it
commits, rather than doing its work and losing at commit time. `Lightweight` mode, a database-per-tenant
`DbContext`, and EF Core sagas keep the compensating path below.

Starting with Wolverine 7.4, a message handler in a [SQL transaction](/guide/durability/postgresql#sql-transactions)
for plain ADO.NET (`AutoApplySqlTransactions()` or `[SqlTransaction]`) gets the same treatment, on a single,
non-tenanted relational message store: the claim is written in the transaction Wolverine opened for the handler. HTTP
endpoints, sagas and database-per-tenant message storage keep the compensating path below.

The one case this cannot decide up front is two genuinely concurrent callers under the same key.
Neither one's claim is committed yet, so neither is visible to the other, and both proceed. The
deduplication table's primary key settles it at commit time: one transaction wins, and the loser is
refused exactly as if it had been caught by the up-front check -- a 409 on HTTP, a discard on a handler. On
Marten, the loser's commit can also fail on its own work before it ever gets to the claim, like two
`[WriteAggregate]` callers appending to the same stream at the same version. In that case Wolverine
checks whether the key was claimed in the meantime and refuses the loser the same way. If the key isn't
claimed, the original failure is rethrown unchanged.
Worth knowing that the loser does its work and throws it away at commit rather than being refused
before doing any, so a handler with side effects *outside* the transaction should account for that.

On an HTTP endpoint on Marten, Polecat or Fisher, the second caller can also fail before it ever gets to
its commit, because it read the first caller's committed work: a `Validate` method that answers 409
"already open", a 404, an exception from your own rule. The claim was committed in the same transaction
as that work, so Wolverine checks the key again for any failure before the commit (an answer of 400 or
above, or an exception) and refuses the caller as the duplicate it is. A failure with no claim for its
key goes out as your endpoint answered it. To make that possible, the response is held back until the
commit.

An endpoint or `Validate` method that calls `SaveChangesAsync` itself commits its claim with that save.
On Marten, Polecat and Fisher, a failure after that save is the request's own: it goes out as your endpoint
answered it, and a retry with the same key is refused as a duplicate.

**The claim is compensated.** Everywhere else -- a Buffered or Inline endpoint, an HTTP endpoint with no
transactional middleware, a `[Transactional]` handler on a plain relational message store -- the claim
is written up front on its own connection, and Wolverine gives it back when the chain fails. A cancelled
execution counts as a failure here too: if the host shuts down, a handler times out, or a gRPC caller cancels
the call while your handler is running, the claim is still given back. The release doesn't observe the
execution's `CancellationToken`, so the cancellation that failed the work can't also cancel the release.

HTTP endpoints have a second way to fail on that path, and it is not an exception: a FluentValidation
400, a `ProblemDetails` returned from a `Validate` method, a 404 from `[WriteAggregate]` on a missing
stream. The handler never ran, so the claim is released there too -- any response of 400 or above gives
the key back, and the release is registered to run before the response is flushed so a prompt retry
cannot beat it. A 2xx or a 3xx keeps it, so an idempotency key means "this succeeded once" rather than
"this was attempted once".

For a handler that fails and gets retried, the guarantee you see is the same either way. The difference is
cost: the transactional path pays one round trip, shared with whatever read your handler was already doing,
where the compensating path pays one to claim and another to release. Where the two paths do differ is when
the process dies in the middle of your handler, and that's the next section.

### When a node dies mid-handler

On the compensating path, the claim is already committed before your handler starts, and the only thing that
gives it back is the release Wolverine runs when the handler fails. If the node is killed outright in the
middle of your handler -- a pod eviction, an out of memory kill, somebody pulling the plug -- that release
never runs, and the claim is left sitting in the deduplication table. A graceful shutdown is different: the
cancelled handler fails, and the release runs as usual, so only a hard kill strands the claim.

If you're using the durable inbox, Wolverine isn't going to lose that message, and another node will recover it
from the inbox and run it again. That recovered copy is the *same* envelope, with the same `Envelope.Id`, as
the one that died. To keep the stranded claim from refusing that recovered copy as a duplicate of itself,
Wolverine records which envelope took each claim. When a copy of that same envelope comes back, it takes the
claim over and runs. A *different* envelope with the same deduplication id is still refused, exactly as before,
so the operator double-click is still caught.

::: tip
This is automatic for message handlers on the PostgreSQL, SQL Server, MySQL and SQLite message stores. Marten,
EF Core in its `Eager` mode, Polecat and Fisher don't need it at all, because their claim rides your
transaction: a crash before the commit takes the claim away with it.
:::

A couple of things you might want to know about this:

* The envelope is recorded in a new, nullable `envelope_id` column on the deduplication table (in both the
  `CompareByString` and `CompareByHash` shapes). If you already have the table, your next schema migration
  just adds that column, and nothing else about the table changes. Claims written before the upgrade have no
  envelope recorded, so they keep the old behaviour and refuse everything until they expire.
* If you run with `AutoCreate.None` and haven't applied that migration yet,
  nothing breaks. The first time a deduplicated handler claims an id, Wolverine checks whether the table has the
  `envelope_id` column, once per process. If it doesn't, your claims work exactly the way they did before the
  upgrade, and Wolverine logs a single warning telling you the table should be migrated to get crash-safe
  claims. That check isn't repeated, so after you apply the migration by hand, restart the application to pick
  the column up.
* Taking a claim over is about the envelope, not about whether the work finished. If the node died *after*
  your handler did its work but before the inbox marked the message as handled, the recovered copy will take
  the claim over and run again. That's the usual at-least-once promise of the durable inbox on a plain
  relational store, and the same thing an idempotent handler already has to cope with.
* HTTP endpoints and gRPC methods have no envelope, so they keep the original behaviour. gRPC methods can claim
  on a lease instead, as the next section describes.

### Claiming on a lease <Badge type="tip" text="7.3" />

A gRPC `[Deduplicated]` method has no envelope for a recovered copy to take its claim over with, so Wolverine gives
it a different way out of a stranded claim: a **lease**. The call claims its key with a short expiry instead of the
whole deduplication window. When the call succeeds, Wolverine extends the claim to the window. When it fails, the
release runs as usual. If the process is killed while the call runs, nothing extends or releases the claim, and the
next call with the same key after the lease has run out takes it over and runs. A hard kill then costs a retry the
lease, not the window.

The lease is off unless you turn it on, either for the whole application with
`Durability.DeduplicationLease` or per method with `[Deduplicated(LeaseInSeconds = ...)]`. How to size it, and what
a lease that is too short costs, is described in [gRPC deduplication](/guide/grpc/deduplication#claiming-the-key-on-a-lease).

The PostgreSQL, SQL Server, MySQL and SQLite message stores support leased claims, and so do the Marten, Polecat,
Fisher and EF Core integrations, whose gRPC claims go through those stores. Leased claims use the columns the
deduplication table already has, so there's no migration.

If you've written your own `IDeduplicationStore`, it keeps working unchanged: a store that doesn't support leases
is given the ordinary claim for the whole window, as before. To support leases, implement
`ILeasedDeduplicationStore` alongside it:

```csharp
public interface ILeasedDeduplicationStore
{
    // Claim the id until leaseExpires. True when the caller now holds the claim: nobody held it, or the claim
    // that held it had expired by utcNow and this call took it over
    Task<bool> TryClaimWithLeaseAsync(string deduplicationId, DateTimeOffset leaseExpires, DateTimeOffset utcNow,
        CancellationToken cancellation = default);

    // Move the claim's expiry to expires once the work has succeeded. False when there is no claim on the id
    Task<bool> ExtendClaimAsync(string deduplicationId, DateTimeOffset expires,
        CancellationToken cancellation = default);
}
```

Taking an expired claim over has to be atomic, for the same reason claiming is: two retries that arrive together
must not both get through. Wolverine's relational stores do it with one conditional `UPDATE` keyed on the id and on
the old expiry having passed.

### Metrics and tracing

Each message with an id that a `[Deduplicated]` handler claims or refuses is counted on the
`wolverine.deduplication.outcomes` counter, tagged by `wolverine.deduplication.outcome`, `wolverine.message.type`,
`wolverine.message.handler` and `source` (the service name):

| Outcome | The message was |
|---|---|
| `claimed` | let through, and its claim on the id is kept |
| `duplicate` | refused, because its id is already claimed |

`wolverine.message.handler` names the handler type, the same value as the `message.handler` span tag. When a message
type is handled by several separate handler chains, each chain claims the id for itself and counts its own outcome.

A message without an id is not counted, and neither is one missing a required id, or one whose handler fails and
gives its claim back. When the claim rides your transaction, `claimed` is counted once that transaction commits, even
when something after the commit fails, such as the outbox flush.

`claimed` means the claim is kept, not that the handler ran. When the claim doesn't ride your transaction, middleware
that stops the message without throwing, such as a `Before` method that returns `HandlerContinuation.Stop`, keeps the
claim, so the message counts as `claimed`. A copy of an envelope that takes its claim over, as described above, counts
as `claimed` too, so one message can be counted more than once.

The same outcome is added to the message's span as a `wolverine.deduplication.{outcome}` event. Handlers generated
ahead of time with `codegen write` start counting once they're generated again. HTTP endpoints count on
`wolverine.http.deduplication.outcomes` instead, as described in
[Idempotency Keys](/guide/http/deduplication#metrics-and-tracing), and gRPC methods count on
`wolverine.grpc.deduplication.outcomes`, as described in [gRPC deduplication](/guide/grpc/deduplication#metrics-and-tracing).

### Why a separate table

::: info
This section does not apply to RavenDb or CosmosDb backed message persistence.
:::

The claims live in their own table (`wolverine_deduplication_hashed`, or `wolverine_deduplication` under
`CompareByString`) rather than as a column on
`wolverine_incoming_envelopes`, for three reasons:

1. **Partitioning.** With `EnableInboxPartitioning` the inbox is `PARTITION BY LIST (status)`, and
   PostgreSQL will not create a unique index on a partitioned table unless the index carries the
   partition key. Marking an envelope handled updates `status`, which moves the row between
   partitions -- so a `(deduplication_id, status)` index would let the same logical id exist once as
   `Incoming` and once as `Handled`, silently, and only for users who enabled partitioning.
2. **Retention.** A deduplication marker has to outlive the inbox row it came from, and the inbox is
   reaped on a five-minute default.
3. **Migration cost.** `wolverine_incoming_envelopes` is small, hot, and written by every running
   node. Adding a column is a migration; changing one later needs an `ACCESS EXCLUSIVE` lock that
   queues behind in-flight inbox writes. Its own table means the inbox schema never moves for this
   feature at all.

### Scope and limitations

- **Supported on:** message handlers, [Wolverine.HTTP endpoints](/guide/http/deduplication), and
  [Wolverine gRPC services](/guide/grpc/deduplication).
- **Storage:** the RDBMS message stores -- PostgreSQL, SQL Server, MySQL and SQLite (and therefore
  Marten, Polecat and Fisher backed applications). Other stores report themselves as unsupported and fail loudly rather
  than passing every duplicate through.
- **Scope:** logical ids are unique per message store, not per tenant. With a database per tenant the
  claims are kept in the main database, as `[DeduplicatedWithResponse]` claims are, and under
  conjoined (single-database) tenancy they share the one database. Either way an id is global across
  tenants, so include the tenant in it if two tenants can legitimately use the same one.
- **Several handlers of one message:** when a message type has more than one handler chain -- one per
  handler type, or sticky handlers -- each chain claims the id
  for itself (6.52), so one handler running does not make the others discard the message as a duplicate.
  A message type with a single handler chain stores its ids exactly as before.
- **Fire-and-forget only.** Replaying the *original response* of a deduplicated `InvokeAsync<T>` is
  Stripe-style idempotency-key machinery -- storing and returning the prior result -- and is not part
  of this feature. HTTP endpoints get a useful answer regardless, because a status code is a
  response; see below.
