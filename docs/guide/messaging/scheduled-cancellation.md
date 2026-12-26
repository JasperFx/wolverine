# Cancelling and Rescheduling Scheduled Messages <Badge type="tip" text="7.0" />

Scheduling a message for later is easy. Changing your mind is the hard part. A booking gets cancelled, so its
payment reminder and check-in notice should never go out. A booking moves, so they should go out later. Starting
with Wolverine 7.0, you can cancel or reschedule scheduled messages straight from `IMessageBus`, or as a side effect
returned from a message handler or an HTTP endpoint, wherever Wolverine is holding those messages:

* In the message store (the database backed [durable inbox](/guide/durability/)), including ancillary stores and the
  tenant's own database when you use a database per tenant
* In Wolverine's in-memory scheduler, which is what you get with no message store at all. With a message store, a
  message scheduled to a buffered local queue is kept in the message store in 7.0, unless you turn
  `AlwaysMakeScheduledMessagesDurable` off or call `RestoreV6Defaults()` <!-- Jeremy to review -->
* In the durable outbox, for a message bound for a broker that schedules natively but that hasn't been sent to the
  broker yet. See [Messages still in the outbox](#messages-still-in-the-outbox) below.
* In a message broker that scheduled the message natively. Azure Service Bus can cancel and reschedule those if you
  opt in. For the other brokers Wolverine can't take them back, but it will tell you so instead of pretending. See
  [Natively scheduled messages](#natively-scheduled-messages) below.

[Cancelling and Rescheduling Scheduled Messages in Wolverine 7](https://jasperfx.net/news/cancelling-scheduled-messages-in-wolverine-7) introduces the feature.

## Identifying scheduled messages

The easiest way to find your scheduled messages again later is to tag them with a business identifier as the
`GroupId` when you schedule them:

```cs
await bus.ScheduleAsync(new PaymentReminder(bookingId), 3.Days(),
    new DeliveryOptions { GroupId = $"booking/{bookingId}" });
```

or from a handler, as a cascading message:

```cs
return new PaymentReminder(bookingId).ScheduleToGroup($"booking/{bookingId}", 3.Days());
```

You can also cancel or reschedule by envelope id, by message type, by an execution time window, by saga id, or by
any combination of those through a `ScheduledMessageQuery`. Every cancel or reschedule has to name at least one
filter, so you can't wipe out every scheduled message in the system by accident.

## From IMessageBus

<!-- snippet: sample_cancel_and_reschedule_scheduled_messages_from_the_bus -->
<a id='snippet-sample_cancel_and_reschedule_scheduled_messages_from_the_bus'></a>
```cs
[Fact]
public async Task cancel_scheduled_messages_by_group_id()
{
    var bookingId = newBooking();
    var bus = theHost.MessageBus();

    // Tag each scheduled message with the booking it belongs to
    await bus.ScheduleAsync(new BookingReminder(bookingId), 1.Hours(),
        new DeliveryOptions { GroupId = $"booking/{bookingId}" });
    await bus.ScheduleAsync(new BookingReminder(bookingId), 2.Hours(),
        new DeliveryOptions { GroupId = $"booking/{bookingId}" });

    // Later, when the booking is cancelled
    var result = await bus.CancelScheduledGroupAsync($"booking/{bookingId}");

    result.Cancelled.ShouldBe(2);
    result.TooLate.ShouldBe(0);
    result.NotCancellable.ShouldBe(0);
}

[Fact]
public async Task reschedule_scheduled_messages_by_group_id()
{
    var bookingId = newBooking();
    var bus = theHost.MessageBus();

    await bus.ScheduleAsync(new BookingReminder(bookingId), 1.Hours(),
        new DeliveryOptions { GroupId = $"booking/{bookingId}" });

    // Move it, here to almost right away
    var result = await bus.RescheduleScheduledGroupAsync($"booking/{bookingId}",
        DateTimeOffset.UtcNow.AddMilliseconds(250));

    result.Rescheduled.ShouldBe(1);

    await BookingReminderHandler.WaitForAsync(bookingId);
}

[Fact]
public async Task cancel_through_the_handle_from_schedule_with_cancellation()
{
    var bus = theHost.MessageBus();

    var scheduled = await bus.ScheduleWithCancellationAsync(new BookingReminder(newBooking()), 1.Hours());

    var result = await scheduled.CancelAsync();
    result.Cancelled.ShouldBe(1);

    // It is gone now, so a second try is too late
    (await scheduled.CancelAsync()).TooLate.ShouldBe(1);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/Scheduled/cancelling_and_rescheduling_scheduled_messages.cs#L48-L102' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_cancel_and_reschedule_scheduled_messages_from_the_bus' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The full set of operations:

| Method                                                        | What it does                                                         |
|---------------------------------------------------------------|----------------------------------------------------------------------|
| `CancelScheduledAsync(ScheduledMessageQuery)`                 | Cancel every waiting scheduled message matching the query            |
| `CancelScheduledAsync(Guid envelopeId)`                       | Cancel one scheduled message by its envelope id                      |
| `CancelScheduledGroupAsync(string groupId)`                   | Cancel every waiting message scheduled with that `GroupId`           |
| `RescheduleScheduledAsync(ScheduledMessageQuery, DateTimeOffset)` | Move every waiting scheduled message matching the query          |
| `RescheduleScheduledAsync(Guid envelopeId, DateTimeOffset)`   | Move one scheduled message by its envelope id                        |
| `RescheduleScheduledGroupAsync(string groupId, DateTimeOffset)` | Move every waiting message scheduled with that `GroupId`           |
| `ScheduleWithCancellationAsync(message, time or delay)`       | Schedule a message and get back an `IScheduledMessage` handle         |

The `IScheduledMessage` handle only carries the envelope ids (and the tenant), so you can hold onto it, or just
its `EnvelopeIds`, and cancel or reschedule much later from somewhere else entirely.

## What you get back

Every one of these calls returns a `ScheduledMessageChangeResult`:

* `Cancelled` or `Rescheduled` is how many waiting messages were changed
* `TooLate` is how many matching messages were already due or already running, so Wolverine left them alone and
  they may still run. When you cancel by envelope id, an id Wolverine no longer has waiting counts as too late as
  well, and that includes a message that already ran and is gone
* `NotCancellable` is how many matching messages a message broker scheduled natively, which Wolverine can't cancel
  or move there. With Azure Service Bus and `EnableNativeScheduledCancellation()`, that's only a message whose
  sequence number Wolverine can't find

Wolverine never half cancels a message. A scheduled message is either still waiting and gets changed, or it's too
late. "Due" is decided by the application's clock, meaning the `TimeProvider` you registered in your container, or
the system clock if you didn't. A message whose time has come is left for the scheduler even if it hasn't actually
been picked up yet, because Wolverine can't promise that it hasn't been.

## From a message handler or HTTP endpoint

You can return `CancelScheduled` or `RescheduleScheduled` as [side effects](/guide/handlers/side-effects) from a
message handler:

<!-- snippet: sample_cancel_and_reschedule_side_effects -->
<a id='snippet-sample_cancel_and_reschedule_side_effects'></a>
```cs
public static class BookingCommandsHandler
{
    // Cancel every reminder still waiting for this booking
    public static CancelScheduled Handle(CancelBooking command)
        => CancelScheduled.ForGroup($"booking/{command.BookingId}");

    // Move them all to the new time instead
    public static RescheduleScheduled Handle(MoveBooking command)
        => RescheduleScheduled.ForGroup($"booking/{command.BookingId}", command.NewTime);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/Scheduled/cancelling_and_rescheduling_scheduled_messages.cs#L312-L325' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_cancel_and_reschedule_side_effects' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

or from a Wolverine.Http endpoint:

<!-- snippet: sample_cancel_and_reschedule_scheduled_messages_from_http_endpoints -->
<a id='snippet-sample_cancel_and_reschedule_scheduled_messages_from_http_endpoints'></a>
```cs
public static class ScheduledMessageEndpoints
{
    // Marten makes this endpoint transactional, so the reminders are cancelled once the booking change commits
    [WolverinePost("/bookings/{bookingId}/cancel")]
    public static CancelScheduled Cancel(string bookingId, IDocumentSession session)
    {
        session.Store(new WebBooking { Id = bookingId, Cancelled = true });
        return CancelScheduled.ForGroup($"booking/{bookingId}");
    }

    // No transaction here, so the reminders move right after the endpoint runs
    [NonTransactional]
    [WolverinePost("/bookings/{bookingId}/move")]
    public static RescheduleScheduled Move(string bookingId, MoveWebBooking request)
        => RescheduleScheduled.ForGroup($"booking/{bookingId}", request.NewTime);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/ScheduledMessageEndpoints.cs#L25-L44' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_cancel_and_reschedule_scheduled_messages_from_http_endpoints' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Both come with `ForGroup()`, `ForMessages()` (by envelope id) and `Matching()` (by query) factory methods. When the
handler or endpoint runs inside a transaction, like a Marten session or an EF Core `DbContext` with the
transactional middleware, the change is applied once that transaction commits, right alongside the outgoing
messages. If the handler fails or the transaction rolls back, nothing is cancelled or moved:

<!-- snippet: sample_cancel_scheduled_side_effect_with_marten -->
<a id='snippet-sample_cancel_scheduled_side_effect_with_marten'></a>
```cs
public static class MartenBookingHandler
{
    public static void Handle(MartenBookingReminder reminder)
    {
    }

    // The booking change and the cancellation of its reminders go together: the reminders are only cancelled once
    // the Marten transaction commits
    public static CancelScheduled Handle(CancelMartenBooking command, IDocumentSession session)
    {
        session.Insert(new Booking { Id = command.BookingId, Cancelled = true });
        return CancelScheduled.ForGroup($"booking/{command.BookingId}");
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/ScheduledJobs/cancelling_scheduled_messages_with_marten.cs#L239-L256' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_cancel_scheduled_side_effect_with_marten' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Without a transaction, the change is applied right after the handler or endpoint method runs.

A saga can do the same for its own timeouts, by its saga id or by a group, and the change waits for the saga to be
saved. See [Cancelling and Rescheduling a Saga's Timeouts](/guide/durability/sagas#cancelling-and-rescheduling-a-saga-s-timeouts).

::: warning
The change is applied after the commit, not inside the same database transaction. If the process dies in the tiny
window between the commit and the cancellation, the scheduled messages are still there. If that matters to you, make
the scheduled message handler check the current state of the business entity before it does anything.
:::

## Multi-tenancy

The message bus applies its own `TenantId` to the query when the query doesn't name one. With a database per
tenant, the operation goes to that tenant's database. In a single shared database, only the messages scheduled for
that tenant are touched:

<!-- snippet: sample_cancel_scheduled_messages_for_a_tenant -->
<a id='snippet-sample_cancel_scheduled_messages_for_a_tenant'></a>
```cs
[Fact]
public async Task the_tenants_bus_cancels_in_the_tenants_database()
{
    await scheduleAsync("red", "1");
    await scheduleAsync("blue", "1");

    var red = theHost.MessageBus();
    red.TenantId = "red";

    var result = await red.CancelScheduledGroupAsync("booking/1");

    result.Cancelled.ShouldBe(1);
    (await waitingAsync("red", "1")).ShouldBe(0);
    (await waitingAsync("blue", "1")).ShouldBe(1);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/MultiTenancy/cancelling_scheduled_messages_per_tenant_database_6187.cs#L63-L81' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_cancel_scheduled_messages_for_a_tenant' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Natively scheduled messages

Several message brokers can hold a message until a scheduled time all by themselves, and Wolverine happily uses that
when it can: Azure Service Bus, Amazon SQS (for delays of 15 minutes or less), Pulsar, Redis Streams and NATS among
them. Once the broker has the message though, Wolverine has nothing left to cancel. Wolverine remembers the messages
this process scheduled natively until they're due, so cancelling or rescheduling reports them as `NotCancellable`
rather than quietly claiming success. That memory is per process and isn't durable.

The exception is Azure Service Bus, which can cancel a message it scheduled if you opt in. See
[Azure Service Bus](#azure-service-bus) below.

If you need those messages to stay cancellable, tell Wolverine to keep scheduled messages for that endpoint in its own
store with `DisableNativeScheduledSend()`. They're held in the durable inbox (or the in-memory scheduler without a
message store) and sent to the broker when they're due:

```cs
opts.PublishMessage<PaymentReminder>()
    .ToAzureServiceBusQueue("reminders")
    .DisableNativeScheduledSend();
```

<!-- snippet: sample_natively_scheduled_messages_are_not_cancellable -->
<a id='snippet-sample_natively_scheduled_messages_are_not_cancellable'></a>
```cs
[Fact]
public async Task a_message_scheduled_natively_in_a_broker_is_not_cancellable()
{
    var bookingId = newBooking();
    var bus = theHost.MessageBus();

    // Routed to a broker endpoint that schedules natively
    await bus.ScheduleAsync(new PartnerNotice(bookingId), 1.Hours(),
        new DeliveryOptions { GroupId = $"booking/{bookingId}" });

    var result = await bus.CancelScheduledGroupAsync($"booking/{bookingId}");

    // Wolverine says so instead of pretending
    result.Cancelled.ShouldBe(0);
    result.NotCancellable.ShouldBe(1);
}

[Fact]
public async Task an_endpoint_that_disables_native_scheduling_keeps_its_messages_cancellable()
{
    var bookingId = newBooking();
    var bus = theHost.MessageBus();

    // stub://audit is configured with DisableNativeScheduledSend()
    await bus.ScheduleAsync(new PartnerAudit(bookingId), 1.Hours(),
        new DeliveryOptions { GroupId = $"booking/{bookingId}" });

    var result = await bus.CancelScheduledGroupAsync($"booking/{bookingId}");

    result.Cancelled.ShouldBe(1);
    result.NotCancellable.ShouldBe(0);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/Scheduled/cancelling_and_rescheduling_scheduled_messages.cs#L184-L219' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_natively_scheduled_messages_are_not_cancellable' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Azure Service Bus

Azure Service Bus hands back a sequence number for every message it schedules, and it can cancel a scheduled message
by that number. Opt in on the broker, and Wolverine keeps those sequence numbers so the same calls from above cancel
and reschedule messages Azure Service Bus is holding:

```cs
opts.UseAzureServiceBus(connectionString).EnableNativeScheduledCancellation();

opts.PublishMessage<PaymentReminder>().ToAzureServiceBusQueue("reminders");

// Somewhere else
var scheduled = await bus.ScheduleWithCancellationAsync(new PaymentReminder(bookingId), 3.Days());

// Later
var result = await scheduled.CancelAsync();
// or bus.CancelScheduledGroupAsync(...), bus.RescheduleScheduledAsync(...), the CancelScheduled side effect...
```

Here's how it works, and what it costs:

* It's off by default. With it on, every scheduled message goes to Azure Service Bus through `ScheduleMessageAsync()`,
  one round trip per message, instead of riding along in a batch with everything else. Messages that aren't scheduled
  are batched exactly as before. If a queue or topic schedules a lot of messages you'll never cancel, leave it out
  with `DisableNativeScheduledCancellation()` on its subscriber configuration.
* It applies to every queue and topic of that broker, including the namespaces of tenants you added with
  `AddTenantByConnectionString()`. A message scheduled for a tenant is cancelled in that tenant's namespace.
* With a relational message store (PostgreSQL, SQL Server, MySQL or SQLite, and Marten, Polecat and EF Core on top of
  them), Wolverine keeps each sequence number in a new `wolverine_native_scheduled` table in the main store, along with
  the destination, the tenant id, the group id and a copy of the envelope. That's what lets any node cancel or
  reschedule the message, including the node that scheduled it after a restart. The table is only created when you opt
  in, and Wolverine clears out the rows of messages that are already due as it goes.
* Without a message store, or with one that doesn't have that table (Oracle, RavenDB, CosmosDB), the sequence numbers
  only live in the memory of the process that scheduled the messages, so only that process can cancel them.
* A message that hasn't reached Azure Service Bus yet because it's still sitting in the outbox is cancelled or
  rescheduled right there in the outbox instead. See [Messages still in the outbox](#messages-still-in-the-outbox).
* A message Azure Service Bus already delivered, or one somebody else already cancelled, comes back as `TooLate`.
* Azure Service Bus can't move a scheduled message, so rescheduling one schedules a copy at the new time first and then
  cancels the original. The copy keeps the same Wolverine envelope id, so the `IScheduledMessage` handle and anything
  else that cancels by envelope id still finds it, but gets an Azure Service Bus `MessageId` of its own so duplicate
  detection on the queue doesn't throw it away. If the original turns out to be too late, Wolverine cancels the copy
  again and reports `TooLate`. The worst case, a failure while taking the copy back, is the message being delivered
  twice, never lost.

::: warning
The Azure Service Bus emulator (2.0.1 at the time of writing) has a bug: it takes a cancelled scheduled message off
the queue, but still delivers it when its time comes. Real Azure Service Bus doesn't. Don't be surprised by cancelled
messages showing up in local testing against the emulator.
:::

## Messages still in the outbox

A message scheduled for a broker that schedules natively doesn't go straight to the broker. Like any other message
you send with a message store, it's written to the durable outbox first, and the sending agent for that endpoint
hands it to the broker from there. Usually that takes milliseconds. When the broker is down though, the sending agent
breaks its circuit and the message waits in the outbox until the broker comes back, and the same goes for messages
left in the outbox by a node that stopped. Starting with Wolverine 7.0, cancelling or rescheduling finds those messages
in the outbox and cancels them (deletes the outbox row) or moves them (rewrites the scheduled time in the outbox row)
before the broker ever sees them, and they count as `Cancelled` or `Rescheduled`.

A message scheduled from inside a transaction, like a message handler using Marten or EF Core with the
transactional middleware, is a little different: Wolverine holds it in the durable inbox until it's due, and only then
sends it on. Those were always cancellable through the inbox.

Wolverine never races the sending agent for an outbox row. It uses the same ownership rule the outbox recovery uses
to claim rows:

* A row no node owns, say one left behind by a node that stopped, is changed only while it's still unowned. The outbox
  recovery sends what it actually claimed, read back after its claim, so it never sends a copy of a row that was
  cancelled or rescheduled in between.
* A row this node owns is changed only while its message is waiting in this node's sending agent for the broker to
  come back, under the same lock the sending agent takes before it sends what is waiting.
* A row this node's sending agent is sending right now, or a row another node owns, counts as `TooLate`. It may well
  reach the broker. If this process already handed it to Azure Service Bus with `EnableNativeScheduledCancellation()`,
  Wolverine cancels it in Azure Service Bus instead.
* With `DurabilityMode.ServerlessWithOutbox`, every outbox row is unowned and sent right away, so every scheduled
  message in the outbox counts as `TooLate`.

The tenant and ancillary store rules are the same as for the scheduled messages in the inbox. Outbox rows are found in
the main store, the ancillary stores, and the tenant's own database with a database per tenant.

The outbox table doesn't have columns for the scheduled time, the group id or the saga id, so Wolverine reads the
outbox rows (all of them for the message type when your query names one, or all of them period when it names neither a
message type nor envelope ids) and matches the rest in memory. The outbox is normally close to empty, but expect a
`CancelScheduledGroupAsync()` to cost more while a broker has been down for a while and the outbox has piled up.

This works with every relational message store: PostgreSQL, SQL Server, MySQL, SQLite and Oracle, and Marten, Polecat,
Fisher and EF Core on top of them, and with RavenDB and CosmosDB.

## Listing scheduled messages

`IMessageBus.QueryScheduledAsync(ScheduledMessageQuery)` lists the scheduled messages matching a query from every
place the cancel and reschedule calls above reach: the message stores (main, ancillary, and the tenant's own database
with a database per tenant), the in-memory schedulers, scheduled messages still waiting in the outbox, and the
messages this process handed to a broker to schedule natively. The same query is on `IWolverineRuntime` for agents
and tools that run outside of a message context, like CritterWatch:

<!-- snippet: sample_query_scheduled_messages_across_every_holder -->
<a id='snippet-sample_query_scheduled_messages_across_every_holder'></a>
```cs
[Fact]
public async Task list_scheduled_messages_wherever_they_are_held()
{
    var bus = theHost.MessageBus();

    // Without a message store, a message for a local queue waits in Wolverine's in-memory scheduler
    await bus.ScheduleAsync(new ListedReminder("1"), 1.Hours(), new DeliveryOptions { GroupId = "booking/1" });

    // A message for a broker that schedules natively is handed to the broker
    await bus.ScheduleAsync(new ListedPartnerNotice("1"), 2.Hours(), new DeliveryOptions { GroupId = "booking/1" });

    var results = await bus.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" });

    results.TotalCount.ShouldBe(2);

    // Ordered by execution time
    var inMemory = results.Messages[0];
    inMemory.MessageType.ShouldBe(ReminderType);
    inMemory.Source.ShouldBe(ScheduledMessageSource.InMemory);
    inMemory.IsCancellable.ShouldBeTrue();

    var native = results.Messages[1];
    native.MessageType.ShouldBe(NoticeType);
    native.Source.ShouldBe(ScheduledMessageSource.Native);
    new Uri(native.Destination!).ShouldBe(new Uri("stub://partner6222"));

    // The stub broker cannot cancel what it scheduled, so Wolverine says so
    native.IsCancellable.ShouldBeFalse();

    // And how many are held where, across every page
    results.CountsBySource[ScheduledMessageSource.InMemory].ShouldBe(1);
    results.CountsBySource[ScheduledMessageSource.Native].ShouldBe(1);
    results.CountsBySource[ScheduledMessageSource.Store].ShouldBe(0);
    results.CountsBySource[ScheduledMessageSource.Outbox].ShouldBe(0);
}

[Fact]
public async Task cancel_a_listed_message_by_its_id()
{
    var bus = theHost.MessageBus();
    await bus.ScheduleAsync(new ListedReminder("1"), 1.Hours(), new DeliveryOptions { GroupId = "booking/1" });

    var listed = await bus.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" });
    var row = listed.Messages.Single(x => x.IsCancellable);

    var result = await bus.CancelScheduledAsync(row.Id);
    result.Cancelled.ShouldBe(1);

    (await bus.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" })).TotalCount.ShouldBe(0);
}

[Fact]
public async Task list_from_outside_a_message_context()
{
    await theHost.MessageBus().ScheduleAsync(new ListedReminder("1"), 1.Hours(),
        new DeliveryOptions { GroupId = "booking/1" });

    // For agents and tools with no message context, such as a monitoring console
    IWolverineRuntime runtime = theHost.GetRuntime();
    var results = await runtime.QueryScheduledAsync(new ScheduledMessageQuery { GroupId = "booking/1" });

    results.Messages.Single().Source.ShouldBe(ScheduledMessageSource.InMemory);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/Scheduled/querying_scheduled_messages_across_holders.cs#L65-L131' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_query_scheduled_messages_across_every_holder' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Every `ScheduledMessageSummary` in the results tells you two more things:

* `Source` is where Wolverine holds the message: `Store`, `InMemory`, `Outbox` or `Native`
* `IsCancellable` is whether cancelling or rescheduling can still change it. That's false for a message that's
  already due, for an outbox row a sending agent is already sending or that another node owns, and for a natively
  scheduled message unless its transport can cancel there (Azure Service Bus with
  `EnableNativeScheduledCancellation()`) and Wolverine knows the broker's handle for it

`ScheduledMessageResults.CountsBySource` has how many matching messages are held in each place across every page, so
you don't need a second query for the counts.

Some things to know:

* In-memory and natively scheduled rows are per process and **not durable**. Each node only lists what it holds in
  memory or handed to a broker itself, and all of that is gone when the process stops. The broker still has the
  natively scheduled messages, but Wolverine doesn't. The one exception is Azure Service Bus with
  `EnableNativeScheduledCancellation()` and a relational message store, which keeps the broker's handles in the main
  store, so every node lists those.
* A message held in two places is listed once, the same way the cancel and reschedule calls answer for it once. An
  outbox row the outbox can still change is listed from the outbox, and an outbox row that's already on its way to a
  broker that has it is listed as natively scheduled.
* Only outbox rows with a scheduled time in the future are listed. A due one is just an outgoing message about to be
  sent.
* Every filter on `ScheduledMessageQuery` (message type, execution time window, envelope ids, group id, saga id and
  tenant id) applies to every source, and paging is across every source. Rows are ordered by execution time. Rows due
  at the same time keep the order of the place that holds them, stores first, so the order is the same from one page
  to the next.
* Without a `TenantId` on the query, the bus's own tenant scopes the list, like it does for cancelling. With a
  database per tenant, a query with a tenant reads the tenant's database, and a query without one reads the main
  database, just like the message store's own query. `IWolverineRuntime` has no tenant of its own, so only the
  query's `TenantId` scopes it.
* An empty query lists everything. To act on a row, pass its `Id` to `CancelScheduledAsync()` or
  `RescheduleScheduledAsync()`.

## Through the message store

`IMessageStore.ScheduledMessages` (`IScheduledMessages`) is still there for admin work like CritterWatch's scheduled
messages page, and it has the same result-reporting operations as `TryCancelAsync()` and `TryRescheduleAsync()`.
Use the message bus in application code though. The bus covers the in-memory scheduler, ancillary stores and natively
scheduled messages, and the message store API only covers that one store.

Some things to know:

* A message scheduled for an endpoint without native scheduling is held in Wolverine's own store, wrapped in an
  envelope of its own, until it is due. You can still cancel it by the envelope id of the message you scheduled.
* Wolverine's in-memory scheduler is not durable. Anything scheduled there, and every cancellation of it, is lost
  when the process stops.
