# Changing Sagas That Are Still Running <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->
Sooner or later you'll deploy a change to a saga while thousands of instances of it are in the middle of their work:
subscriptions halfway through their billing periods, orders waiting on a manager, timeouts sitting in the scheduled
message store for next month. This page is about what you can change safely, and what needs some care.

The good news first. A Wolverine saga is data plus methods. Nothing replays your code to rebuild a running saga, so
there's nothing like a workflow engine's determinism rules or Temporal's `Patched()` to worry about. Changing a running
saga is a question about *data*: will the saga state and the messages already in flight still read correctly with the
new code? Most of the time the answer is obviously yes.

## Safe to change

<!-- Jeremy to review -->
* **Handler logic.** Change what `Handle`, `Start`, `NotFound` or `Compensate` methods do as much as you like. The next
  message for a running saga runs the new code against the saga's saved state.
* **Adding properties to the saga.** A running saga that was saved without the new property gets the property's
  default when it's loaded. Give the property a sensible default (an initializer, or a `?` type you check) and you're
  done. Removing a property is just as safe: the stored value is ignored.
* **Adding handlers.** A new `Handle` method for a new message type only affects messages that didn't exist before.
* **Adding properties to messages.** A message already in flight, or already scheduled, deserializes with the new
  property at its default.
* **New timeouts and new steps.** Running sagas pick them up from the next message they handle.

Think about what an *old* saga looks like to the new code, though. If version 2 adds a `ReminderCount` and a rule that
gives up after three reminders, every saga that started under version 1 starts counting from zero. That's a business
question, not a technical one, but it's the one to ask.

## Needs care

<!-- Jeremy to review -->
**Renaming or removing a message type** that may be in flight, sitting in the durable inbox, scheduled for later (a
`TimeoutMessage` is a scheduled message), or in the dead letter queue. Those messages are stored with their message
type name, which by default is the .NET type's full name. Rename the type, or move it to another namespace, and the
stored ones no longer match anything. See [message type aliases](#keeping-a-renamed-message-type-readable) below.
Removing a message type outright means the ones already stored have no handler when they come due, so keep the old
type and its handler until the stored messages have drained.

**Undo messages on a compensating saga's stack.** <Badge type="tip" text="7.0" /> <!-- Jeremy to review --> The
[undo stack](/guide/durability/sagas#the-undo-stack) stores each undo message (and its `confirmedBy` reply type) with
its Wolverine message type name, and reads it back through the same message type names, aliases included, so a renamed
or moved undo message type is handled [the same way](#keeping-a-renamed-message-type-readable) as any other stored
message: register its old name as an alias. Each entry keeps the .NET type name too, and Wolverine falls back to it for a
name it doesn't know, which covers entries written before Wolverine 7.0 as long as their .NET type hasn't moved.

**Renaming a message property.** A message in flight with the old property name deserializes with the new property at
its default. If that property is the saga id, the message can no longer find its saga. Use the serializer's own
renaming support (like `[JsonPropertyName]` with System.Text.Json) to keep reading the old name.

**Changing the saga id type**, say from `string` to `Guid`, or to a strong-typed id. Every running saga, and every
message in flight for one, has an id of the old type. Treat that as a data migration: start new sagas with the new
type, and let the old ones finish under the old saga type, or move them over yourself.

**Renaming the saga class.** Where the running sagas are stored depends on the class name. See
[renaming a saga class](#renaming-a-saga-class) below.

**Changing what a saga is waiting for.** If version 2 stops sending a step that version 1 sent, a version 1 saga still
waiting for that step's reply needs a handler for the reply until those sagas are done.

## Keeping a renamed message type readable

<!-- Jeremy to review -->
Here's the scenario for the rest of this page. Version 1 had an `InvoiceChase` saga, with an `InvoiceReminderDue`
timeout. Version 2 renames them `InvoiceFollowUp` and `PaymentReminderDue`, while thousands of reminders are scheduled
in the store:

<!-- snippet: sample_renamed_saga_and_timeout -->
<a id='snippet-sample_renamed_saga_and_timeout'></a>
```cs
// Was RunningSagaChanges.InvoiceReminderDue. The saga id member keeps its old name, and [SagaIdentity] says it's the
// id, because the {SagaTypeName}Id convention would now look for InvoiceFollowUpId
public record PaymentReminderDue([property: SagaIdentity] Guid InvoiceChaseId, int Reminder)
    : TimeoutMessage(3.Days());

public record StartInvoiceFollowUp([property: SagaIdentity] Guid InvoiceChaseId, string Customer);

public record InvoicePaid([property: SagaIdentity] Guid InvoiceChaseId);

// Was InvoiceChase
public class InvoiceFollowUp : Saga
{
    public Guid Id { get; set; }
    public string Customer { get; set; } = "";
    public int RemindersSent { get; set; }

    public static (InvoiceFollowUp, PaymentReminderDue) Start(StartInvoiceFollowUp command)
        => (new InvoiceFollowUp { Id = command.InvoiceChaseId, Customer = command.Customer },
            new PaymentReminderDue(command.InvoiceChaseId, 1));

    public PaymentReminderDue? Handle(PaymentReminderDue due)
    {
        RemindersSent++;
        return due.Reminder < 3 ? new PaymentReminderDue(Id, due.Reminder + 1) : null;
    }

    public void Handle(InvoicePaid _) => MarkCompleted();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/ChangingRunningSagas.cs#L15-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_renamed_saga_and_timeout' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The scheduled reminders are stored as `RunningSagaChanges.InvoiceReminderDue`. Register that old name as an alias for
the new type, and Wolverine reads them as `PaymentReminderDue` when they come due:

<!-- snippet: sample_alias_for_a_renamed_message_type -->
<a id='snippet-sample_alias_for_a_renamed_message_type'></a>
```cs
// Reminders scheduled before the rename are stored as "RunningSagaChanges.InvoiceReminderDue".
// Keep reading them, as the new type
opts.RegisterMessageType(typeof(PaymentReminderDue), "RunningSagaChanges.InvoiceReminderDue");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/ChangingRunningSagas.cs#L60-L66' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_alias_for_a_renamed_message_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

New messages go out under the new type's own name, and the old name still resolves for as long as you keep the
registration. Keep it until nothing stored under the old name can still be around: the longest timeout's delay, plus
whatever you keep in the dead letter queue.

Notice the saga id on `PaymentReminderDue`. By convention, Wolverine looks for a member named after the saga type plus
`Id`. Renaming `InvoiceChase` to `InvoiceFollowUp` changes that to `InvoiceFollowUpId`, which the stored messages don't
have. Marking the old `InvoiceChaseId` member with `[SagaIdentity]` keeps every message, old and new, pointing at its
saga. (A timeout the saga scheduled also carries the saga id in an envelope header, but don't count on that for every
message.)

If you're starting fresh, give message types that will sit in a store for a long time a name of your own with
`[MessageIdentity]`, and a later rename of the .NET type changes nothing on the wire:

<!-- snippet: sample_stable_message_identity -->
<a id='snippet-sample_stable_message_identity'></a>
```cs
// A message type name of your own, chosen up front, outlives any later rename of the .NET type
[MessageIdentity("invoice-escalated")]
public record InvoiceEscalated([property: SagaIdentity] Guid InvoiceChaseId) : TimeoutMessage(30.Days());
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/ChangingRunningSagas.cs#L48-L54' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stable_message_identity' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [Message Type Name or Alias](/guide/messages#message-type-name-or-alias) for more on message type names, and
[versioned message forwarding](/guide/messages#versioned-message-forwarding) for reading an old *shape* of a message
into a new type.

## Renaming a saga class

<!-- Jeremy to review -->
Messages find their saga by message type and saga id, so they don't care what the saga class is called. The saga
*storage* does, because each saga store names where it keeps a saga type after the class by default. Rename the class
and the new code looks in a new, empty place, and every running saga is "not found". Each store has its own way to keep
the old name. There's no Wolverine attribute for this; use the store's.

**Marten.** A document saga lives in `mt_doc_{alias}`, where the alias is the class name in lower case. Keep the old
alias for the renamed class, with `opts.Schema.For<T>().DocumentAlias(...)` or Marten's `[DocumentAlias]` attribute:

<!-- snippet: sample_keep_a_renamed_saga_document_in_marten -->
<a id='snippet-sample_keep_a_renamed_saga_document_in_marten'></a>
```cs
// The running sagas are in the mt_doc_invoicechase table. Keep the document alias,
// and with it the table, for the renamed class
opts.Schema.For<InvoiceFollowUp>().DocumentAlias("invoicechase");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/ChangingRunningSagas.cs#L71-L77' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_keep_a_renamed_saga_document_in_marten' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

**Fisher** has the same thing: `DocumentAlias(...)` on its document mapping, or its own `[DocumentAlias]` attribute.

**Polecat** names a document table `pc_doc_{class name}` and has no alias setting today, so a renamed saga class needs
its table renamed in the same deployment.

**The lightweight saga tables** (PostgreSQL, SQL Server, MySQL, Oracle and SQLite) name a saga's table
`{class name}_saga` in lower case. Register the renamed saga with the old table name:

<!-- snippet: sample_keep_a_renamed_lightweight_saga_table -->
<a id='snippet-sample_keep_a_renamed_lightweight_saga_table'></a>
```cs
opts.PersistMessagesWithPostgresql(connectionString);

// The running sagas are in the invoicechase_saga table, named after the old class
opts.AddSagaType<InvoiceFollowUp>("invoicechase_saga");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/ChangingRunningSagas.cs#L82-L89' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_keep_a_renamed_lightweight_saga_table' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

**EF Core** saga storage uses whatever table your `DbContext` maps the saga to, so keep the mapping's table name.

**CosmosDB** stores saga documents by id, with no type marker, so a renamed class still loads them. **RavenDB** files
each saga type in a collection named by RavenDB's own conventions, so check what those make of the renamed class before
you deploy it.

### Event-sourced sagas

<!-- Jeremy to review -->
An [event-sourced saga](/guide/durability/event-sourced-sagas) has two names to think about:

* **Its snapshot.** Wolverine registers each event-sourced saga as an Inline snapshot, a document named after the saga
  class, and that's what loads the saga for each message. Keep the old document alias exactly as for a document saga
  (Marten's or Fisher's `DocumentAlias`).
* **Its stream's aggregate type.** Each stream records the aggregate type it was started for, by class name, and none
  of the stores lets you configure that name. Streams started before the rename keep the old name and new ones get the
  new one. Wolverine finds the saga's stream by its id, so that doesn't stop running sagas from working, but anything
  you filter by aggregate type (stream queries, or a projection limited to one aggregate type) sees two names.

The saga's *events* are stored by their own event type names, so renaming an event type is the store's event
versioning question, not a saga one: see [Marten's event versioning](https://martendb.io/events/versioning.html).

## A checklist for a deployment

<!-- Jeremy to review -->
* Could a message of every type you renamed or removed still be in flight, scheduled, or dead lettered? Alias it, or
  keep the old type until it can't be
* Did a saga id member's name change, by a rename of the message member or of the saga class? Use `[SagaIdentity]` or
  the serializer's property renaming
* Does every new saga property have a default that makes sense for a saga that started before it existed?
* Is any running saga still waiting for a reply to a step you stopped sending?
* Did a saga class name change? Keep its store's alias or table name
* Did an undo message type change? Alias its old message type name, like any other renamed message type
