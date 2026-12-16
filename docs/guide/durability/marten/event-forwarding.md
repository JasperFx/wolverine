# Event Forwarding

::: tip
As of Wolverine 2.2, you can use `IEvent<T>` as the message type in a handler as part of the event forwarding when you
need to utilize Marten metadata
:::

::: warning
The Wolverine team recommends against combining this functionality with **also** using events as either a handler response
or cascaded messages as the behavior can easily become confusing. Instead, prefer using custom types for handler responses or HTTP response bodies
instead of the raw event types when using the event forwarding.
:::

The "Event Forwarding" feature immediately pushes any event captured by Marten through Wolverine's persistent
outbox where there is a known subscriber (either a local message handler or a known subscriber rule to that event type). 
The "Event Forwarding" publishes the new events as soon as the containing transaction is successfully committed. This is
different from the [Event Subscriptions](./subscriptions) in that there is no ordering guarantee, and does require you to 
use the Wolverine transactional middleware for Marten. 

::: tip
The strong recommendation is to use either subscriptions or event forwarding, but not both in the same application.
:::

To be clear, this will work for:

* Any event type where the Wolverine application has a message handler for either the event type itself, or `IEvent<T>` where `T` is the event type
* Any event type where there is a known message subscription for that event type or its wrapping `IEvent<T>` to an external transport

Timing wise, the "event forwarding" happens at the time of committing the transaction for the original message that spawned the
new events, and the resulting event messages go out as cascading messages only after the original transaction succeeds -- just
like any other outbox usage. **There is no guarantee about ordering in this case.** Instead, Wolverine is trying to have these
events processed as soon as possible.

To opt into this feature, set `MartenIntegration.UseFastEventForwarding = true` inside the
configure callback on `IntegrateWithWolverine()` as shown in this application bootstrapping
sample below:

<!-- snippet: sample_opting_into_wolverine_event_publishing -->
<a id='snippet-sample_opting_into_wolverine_event_publishing'></a>
```cs
builder.Services.AddMarten(opts =>
    {
        var connString = builder
            .Configuration
            .GetConnectionString("postgres")!;

        opts.Connection(connString);
        opts.DatabaseSchemaName = "telehealth";

        // Create the telehealth_sample database itself if it isn't there yet
        opts.CreateDatabasesForTenants(c =>
            c.MaintenanceDatabase(new NpgsqlConnectionStringBuilder(connString) { Database = "postgres" }.ConnectionString)
                .ForTenant()
                .CheckAgainstPgDatabase());

        // The Board and ProviderShift aggregates are kept up to date
        // in the same transaction that appends their events
        opts.Projections.Snapshot<Board>(SnapshotLifecycle.Inline);
        opts.Projections.Snapshot<ProviderShift>(SnapshotLifecycle.Inline);
    })

    // Enroll Marten in the Wolverine outbox and opt into
    // forwarding events to the Wolverine outbox on SaveChangesAsync()
    .IntegrateWithWolverine(x => x.UseFastEventForwarding = true)

    // Build Marten's and Wolverine's tables when the application starts
    .ApplyAllDatabaseChangesOnStartup();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/CQRSWithMarten/Program.cs#L61-L90' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_opting_into_wolverine_event_publishing' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip Appended events with no handler log at Debug <Badge type="tip" text="7.2" />
Every appended event is forwarded, but most events have no handler or subscription, because only projections read them.
An event that Wolverine has no route for is logged at `Debug`, as `No routes can be determined for event ItemAdded#<event id>`,
naming the event type rather than the store's `Event<T>` wrapper. Before 7.2 this was an `Information` entry for every
such event, naming ``Event`1``. Any other message published with no route still logs at `Information`.
:::

This does need to be paired with a little bit of Wolverine configuration to add
subscriptions to event types like so:

<!-- snippet: sample_configuring_wolverine_event_subscriptions -->
<a id='snippet-sample_configuring_wolverine_event_subscriptions'></a>
```cs
builder.Host.UseWolverine(opts =>
{
    // I'm choosing to process any ChartingFinished event messages
    // in a separate, local queue with persistent messages for the inbox/outbox
    opts.PublishMessage<ChartingFinished>()
        .ToLocalQueue("charting")
        .UseDurableInbox();

    // If we encounter a concurrency exception, just try it immediately
    // up to 3 times total
    opts.Policies.OnException<ConcurrencyException>().RetryTimes(3);

    // It's an imperfect world, and sometimes transient connectivity errors
    // to the database happen
    opts.Policies.OnException<NpgsqlException>()
        .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds());

    // Automatic usage of transactional middleware as
    // Wolverine recognizes that an HTTP endpoint or message handler
    // persists data
    opts.Policies.AutoApplyTransactions();
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/CQRSWithMarten/Program.cs#L30-L54' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_wolverine_event_subscriptions' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
A routing rule like `PublishMessage<ChartingFinished>()` applies to the `ChartingFinished` message type only. A handler
that takes `IEvent<ChartingFinished>` instead, to get at Marten's event metadata, handles a different message type, so
the forwarded event is not routed by that rule. It goes to the handler's own local queue
(`local://ieventchartingfinished`) instead. If you rely on a routing rule for a forwarded event, as this sample does
for the durable "charting" queue, have the handler take the plain event type.
:::

The full sample is the [CQRSWithMarten sample](https://github.com/JasperFx/CritterStackSamples/tree/main/CQRSWithMarten)
in the CritterStackSamples repository.

This forwarding of events is using an outbox that can be awaited in your tests using this extension method:

<!-- snippet: sample_save_in_martend_and_wait_for_outgoing_messages -->
<a id='snippet-sample_save_in_martend_and_wait_for_outgoing_messages'></a>
```cs
public static Task<ITrackedSession> SaveInMartenAndWaitForOutgoingMessagesAsync(this IHost host, Action<IDocumentSession> action, int timeoutInMilliseconds = 5000)
{
    var factory = host.Services.GetRequiredService<OutboxedSessionFactory>();

    return host.ExecuteAndWaitAsync(async context =>
    {
        var session = factory.OpenSession(context);
        action(session);
        await session.SaveChangesAsync();

        // Shouldn't be necessary, but real life says do it anyway
        await context.As<MessageContext>().FlushOutgoingMessagesAsync();
    }, timeoutInMilliseconds);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Wolverine.Marten/MartenTestingExtensions.cs#L33-L48' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_save_in_martend_and_wait_for_outgoing_messages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To be used in your tests such as this:

<!-- snippet: sample_execution_of_forwarded_events_can_be_awaited_from_tests -->
<a id='snippet-sample_execution_of_forwarded_events_can_be_awaited_from_tests'></a>
```cs
[Fact]
public async Task execution_of_forwarded_events_can_be_awaited_from_tests()
{
    using var host = await Host.CreateDefaultBuilder()
        .UseWolverine()
        .ConfigureServices(services =>
        {
            services.AddMarten(Servers.PostgresConnectionString)
                .IntegrateWithWolverine(opts =>
                {
                    opts.UseFastEventForwarding = true;
                    opts.SubscribeToEvent<SecondEvent>().TransformedTo(e =>
                        new SecondMessage(e.StreamId, e.Sequence));
                });
        }).StartAsync(cancellationToken: TestContext.Current.CancellationToken);

    var aggregateId = Guid.NewGuid();
    await host.SaveInMartenAndWaitForOutgoingMessagesAsync(session =>
    {
        session.Events.Append(aggregateId, new SecondEvent());
    }, 100_000);

    using var store = host.Services.GetRequiredService<IDocumentStore>();
    await using var session = store.LightweightSession();
    var events = await session.Events.FetchStreamAsync(aggregateId, token: TestContext.Current.CancellationToken);
    events.Count.ShouldBe(2);
    events[0].Data.ShouldBeOfType<SecondEvent>();
    events[1].Data.ShouldBeOfType<FourthEvent>();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/event_streaming.cs#L156-L186' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_execution_of_forwarded_events_can_be_awaited_from_tests' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Where the result contains `FourthEvent` because `SecondEvent` was forwarded as `SecondMessage` and that persisted `FourthEvent` in a handler such as:


<!-- snippet: sample_execution_of_forwarded_events_second_message_to_fourth_event -->
<a id='snippet-sample_execution_of_forwarded_events_second_message_to_fourth_event'></a>
```cs
public static Task HandleAsync(SecondMessage message, IDocumentSession session)
{
    session.Events.Append(message.AggregateId, new FourthEvent());
    return session.SaveChangesAsync();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/event_streaming.cs#L230-L236' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_execution_of_forwarded_events_second_message_to_fourth_event' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip Store-agnostic event forwarding <Badge type="tip" text="7.0" />
`MartenIntegration`, `PolecatIntegration` and `FisherIntegration` all implement the core
`Wolverine.Persistence.EventSourcing.Forwarding.IEventForwarding`, so code that sets up forwarding transformations can
be written once and applied to any of the three stores:

```cs
using IEventForwarding = Wolverine.Persistence.EventSourcing.Forwarding.IEventForwarding;

public static void ForwardSecondEvents(IEventForwarding forwarding)
{
    forwarding.SubscribeToEvent<SecondEvent>()
        .TransformedTo(e => new SecondMessage(e.StreamId, e.Sequence));
}

// Marten, Polecat or Fisher alike
services.AddMarten(connectionString).IntegrateWithWolverine(x => ForwardSecondEvents(x));
```

Each store's own `IEventForwarding` and `EventForwardingTransform<T>` (in `Wolverine.Marten`, `Wolverine.Polecat` and
`Wolverine.Fisher`) are `[Obsolete]` in 7.0 and will be removed in 8.0. Until then, those namespaces still carry the
old names, so refer to the core interface through a `using` alias as above.

From 7.2, the core interface also has `bool ForwardsEventsOnCommit`, a default member that answers `false`. Marten,
Polecat and Fisher answer it with their `UseFastEventForwarding` setting. `wolverine scaffold` reads it, without
starting the host, to warn with a `forward-trigger-event` notice when a declared automation reacts to an event the
application appends that is never forwarded to Wolverine handlers (see [scaffold](/guide/command-line)). A custom
`IEventForwarding` implementation that forwards appended events on commit should override it to return `true`.
:::

## Overriding Side-Effect Message Metadata <Badge type="tip" text="5.x" />

When a Marten projection publishes a Wolverine message from `RaiseSideEffects` via `slice.PublishMessage(...)`, the resulting Wolverine envelope is built by an internal `MessageContext` that has no inherent knowledge of the originating event's metadata. By default the outgoing message ends up with no correlation id, no causation id, and an envelope-level conversation id rooted at its own envelope id -- which means the chain Event A → side-effect command → Event B does not naturally share a correlation id.

The metadata-aware overload of `PublishMessage` (JasperFx.Events 1.29+) lets the projection author override the per-message metadata that the side-effect command's envelope (and the Marten session opened for its handler) will inherit:

```csharp
public class TodoCloserProjection : MultiStreamProjection<TodoTask, Guid>
{
    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<TodoTask> slice)
    {
        if (slice.Snapshot is null) return ValueTask.CompletedTask;

        // Carry the originating event's correlation id (and optionally its
        // causation id) onto the command we're emitting, so the handler that
        // closes the task can match against it.
        var correlationId = slice.Events()
            .Select(e => e.CorrelationId)
            .FirstOrDefault(id => id is not null);

        slice.PublishMessage(
            new CloseTodoTask(slice.Snapshot.Id),
            new MessageMetadata(slice.TenantId)
            {
                CorrelationId = correlationId,
                CausationId = slice.Events().Last().Id.ToString()
            });

        return ValueTask.CompletedTask;
    }
}
```

What the override actually does inside Wolverine:

| `MessageMetadata` field | Effect on the outgoing envelope | Effect on the receiving handler |
|---|---|---|
| `TenantId` | `envelope.TenantId` (also drives transport routing for tenanted endpoints) | `IMessageContext.TenantId`, scoped `DbContext`/`IDocumentSession` tenant |
| `CorrelationId` | `envelope.CorrelationId` (passes through `MessageBus.TrackEnvelopeCorrelation` without being clobbered) | `IMessageContext.CorrelationId`, `session.CorrelationId` (Marten) |
| `CausationId` | Stored as `envelope.Headers["causation-id"]` because Wolverine's native `Envelope.ConversationId` is `Guid`-typed and would lose information | `session.CausationId` (Marten) -- `OutboxedSessionFactory` reads the header in preference to the default `ConversationId.ToString()` chain |
| `Headers` | Each entry copied onto `envelope.Headers` (string-converted) | Available via `envelope.Headers` on the receiving side |

The metadata-less form (`slice.PublishMessage(message)`) is unchanged and remains the right call when you don't need per-message overrides.

### When you actually need this

The motivating case is a "todo-list" projection: Event A opens a task keyed by some correlation id, Event B (emitted by the handler of a side-effect command) closes the task with the same key. Without the metadata override, Event B carries a null correlation id and the close never matches.

The same shape applies to anywhere you want a chain of derived events/commands to share a business-meaningful identifier -- distributed tracing keyed on `correlation-id`, idempotency keys, tenant-scoped audit threading, etc. Pick the metadata fields that match your business need; you don't have to set all of them.
