# Fisher Integration <Badge type="tip" text="6.27" />

[Fisher](https://github.com/JasperFx/fisher) is the SQLite-backed document database and event store in
the [Critter Stack](https://github.com/JasperFx), and the third sibling alongside Marten and Polecat.
Adding the `WolverineFx.Fisher` NuGet to your application lets you combine the two to:

* Simplify persistent handler code with transactional middleware
* Use Fisher and SQLite as a persistent inbox and outbox for Wolverine messaging
* Support persistent sagas in Wolverine applications
* Use the [Decider](https://thinkbeforecoding.com/post/2021/12/17/functional-event-sourcing-decider)
  function workflow with event sourcing -- the same
  [`[WriteModel]` / `[ReadModel]` / `[DeciderFunction]`](/guide/handlers/persistence.html#event-sourced-models)
  vocabulary that works against Marten and Polecat
* Selectively publish events captured by Fisher through Wolverine messaging

## Why you would choose it

Fisher's database is a **file**, embedded in your process. There is no server to run, no container to
start, and no connection to a network. A Fisher-backed Wolverine service is a zero-infrastructure
deployable -- which makes it a good fit for embedded and edge applications, desktop tools, single-node
services, and integration test suites that would otherwise need PostgreSQL or SQL Server running.

The tradeoff is the one SQLite always makes, and it shapes what this integration supports.

::: warning One writer per file
SQLite allows a single writer per database file. Wolverine's durability tables therefore commit on
**Fisher's own connection**, inside Fisher's transaction, through Fisher's
[transaction participants](https://fisher.jasperfx.net/documents/transaction-participants) -- not
through a second connection to the same file. Two connections to one file are two writers, and the
second blocks on the first from inside the first one's transaction, which presents as a **hang**
rather than an error.

The integration is built this way for you. It is worth knowing about if you plan to write your own
tables alongside Fisher's in the same file: use a transaction participant there too.
:::

::: warning Solo durability mode only
Leader election and agent distribution require several nodes sharing one database, and a Fisher store
is a file. Configure `opts.Durability.Mode = DurabilityMode.Solo`. If you need several nodes over one
event store, use [Marten](/guide/durability/marten/) or [Polecat](/guide/durability/polecat/).

Because of that, `runtime.LocallyOwnedDatabases()` always answers `IsEvery` on a Fisher node. The `Contains()`
overload that takes the Fisher database is in the `Wolverine.Fisher` namespace, the same as the
[Marten one](/guide/durability/marten/distribution#which-databases-does-this-node-own).
:::

## Getting Started

Install the `WolverineFx.Fisher` NuGet, then add the Wolverine integration behind your `AddFisher()`
call:

```cs
var builder = WebApplication.CreateBuilder(args);
builder.Host.ApplyJasperFxExtensions();

builder.Services.AddFisher(opts =>
    {
        opts.Connection("Data Source=app.db");
    })
    .ApplyAllDatabaseChangesOnStartup()
    .IntegrateWithWolverine();

builder.Host.UseWolverine(opts =>
{
    // A Fisher store is one SQLite file, so one node owns it
    opts.Durability.Mode = DurabilityMode.Solo;

    opts.Policies.AutoApplyTransactions();
});
```

`IntegrateWithWolverine()` will:

* Register Wolverine's [inbox and outbox](/guide/durability/) tables in the same SQLite file Fisher owns
* Add Wolverine's durability agent for the inbox and outbox
* Make Fisher the active [saga storage](/guide/durability/sagas) for Wolverine
* Add transactional middleware using Fisher to your Wolverine application

<!-- Jeremy to review -->

See [Fisher as Transactional Outbox](/guide/durability/fisher/outbox) for publishing messages through `IFisherOutbox`
from handlers, MVC controllers, Minimal API endpoints, and sessions you open yourself.

## Prefixing native SQLite queue tables <Badge type="tip" text="6.50" />

SQLite doesn't have schemas, so when you want separate sets of Wolverine tables living in the same Fisher
database file, Wolverine uses a prefix on the table names instead. `MessageStorageSchemaName` has always
prefixed Wolverine's inbox, outbox and node tables. To prefix the tables behind the native SQLite queues
too, opt in with `PrefixName`:

<!-- snippet: sample_fisher_prefix_name_for_sqlite_queue_tables -->
<a id='snippet-sample_fisher_prefix_name_for_sqlite_queue_tables'></a>
```cs
var builder = Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.PublishAllMessages().ToSqliteQueue("orders");

        opts.Services.AddFisher(m => m.Connection(connectionString))
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine(w =>
            {
                // Prefixes the SQLite queue tables, so the "orders" queue lives in
                // reporting_wolverine_queue_orders and reporting_wolverine_queue_orders_scheduled
                w.PrefixName = "reporting";

                // Prefixes Wolverine's own inbox, outbox and node tables
                w.MessageStorageSchemaName = "reporting";
            });
    });
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/FisherTests/Bug_3947_prefix_name_for_sqlite_queue_tables.cs#L102-L121' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_prefix_name_for_sqlite_queue_tables' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This is completely opt in. If you never set `PrefixName`, or you set it to SQLite's built-in `"main"`, the
queue tables keep the exact names they've always had. Every application sending to or listening on a queue
has to use the same prefix, and changing the prefix later points the queues at new, empty tables without
copying any messages over. See [Prefixing the Queue Tables](/guide/durability/sqlite#prefixing-the-queue-tables)
in the SQLite guide for the rest of the details.

::: warning
`FisherIntegration.TransportSchemaName` was removed in Wolverine 7.0. It never named anything on Fisher, because
there's no schema for it to name, and in 6.x setting it set `PrefixName`. If you set it, set `PrefixName` to the same
value to keep your queue table names, or delete the line if you never meant to prefix them.
:::

## Event Sourcing

The aggregate handler workflow is the store-agnostic one in Wolverine core, so a handler written
against Fisher is the same handler you would write against Marten or Polecat:

```cs
public static class ShipOrderHandler
{
    // Wolverine loads the Order's event stream with concurrency protection, hands you the current
    // state, and appends whatever events you return back to that same stream.
    public static OrderShipped Handle(ShipOrder command, [WriteModel] Order order)
    {
        return new OrderShipped(DateTimeOffset.UtcNow);
    }
}
```

See [Event Sourced Models](/guide/handlers/persistence.html#event-sourced-models) for the full
vocabulary -- `[WriteModel]`, `[ReadModel]`, `[DeciderFunction]` and `[DcbModel]`.

::: info Batched loads <Badge type="tip" text="7.0" />
If a message handler or HTTP endpoint makes more than one batchable read, Wolverine loads them in one batched query on <!-- Jeremy to review -->
Fisher, as it does on Marten and Polecat. Aggregate loads (by stream id or natural key, with a version or exclusively),
`[ReadModel]`, and `[StreamState]` / `[StreamEvents]` join the batch alongside `[Entity]` and `[All]` reads, and a lone
aggregate load stays a plain fetch. An embedded SQLite file has no network round trip to save, so this is parity with
the other stores rather than a speed-up. See [Batched Reads](/guide/handlers/persistence#batched-reads).
:::

That handler is also unit testable without a database -- see
[Unit Testing Aggregate Handlers](/guide/durability/unit-testing-aggregate-handlers).

Because the workflow is shared, so is its behavior when the event stream does not exist: a required parameter on
a handler class logs and discards in a message handler and returns a 404 in an HTTP endpoint, while a handler
method on the aggregate type itself throws `Wolverine.Fisher.UnknownAggregateException`. See
[What Happens When the Stream Is Missing](/guide/durability/marten/event-sourcing.html#what-happens-when-the-stream-is-missing)
for the details and the ways to handle a missing stream yourself.

### Appending Events Without Loading the Aggregate <Badge type="tip" text="7.2" />

When a handler only records events and needs nothing from the aggregate to decide, it can skip the load entirely
and return the store-agnostic `Storage.AppendEvents<T>()` -- `Guid` or string stream identity:

<!-- snippet: sample_stream_append_without_loading_fisher -->
<a id='snippet-sample_stream_append_without_loading_fisher'></a>
```cs
// No aggregate parameter: the FiSaProduct is never fetched from the SQLite file
public static AppendEvents<FiSaProduct> Handle(FiSaRecordInventory command)
    => Storage.AppendEvents<FiSaProduct>(command.ProductId, new FiSaInventoryChanged(command.Delta));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/FisherTests/stream_append_without_loading_6648.cs#L336-L342' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stream_append_without_loading_fisher' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It is an unversioned append to the aggregate's stream, in the session's tenant (conjoined tenancy included), that
starts the stream as `T`'s stream if it does not exist yet. Fisher has no mandatory stream type option, so that holds
on its default settings; Marten gives the same guarantee, including under `UseMandatoryStreamTypeDeclaration` from
Marten 10.3.1.

::: warning
`Storage.AppendEvents<T>()` makes **no optimistic concurrency check**. Keep `[WriteModel]` for decisions that need
the aggregate's state or a version check. When no write model is necessary, Fisher's ordinary commit-time errors
and Wolverine's normal error handling and retries are enough.
:::

See
[Appending to an Aggregate's Stream Without Loading It](/guide/handlers/side-effects#appending-to-an-aggregate-s-stream-without-loading-it).

### Reading a DCB Model <Badge type="tip" text="7.2" />

`[ReadDcbModel]` works against Fisher as it does against Marten and Polecat: a GET endpoint or query handler reads the
model through Fisher's `AggregateByTagsAsync<T>()` (and the matching events through `QueryByTagsAsync()`) with the same
`Load()` method returning an `EventTagQuery`, with no transaction and a 404 when nothing matches. See
[Reading a boundary without writing](/guide/handlers/persistence#read-dcb-model).

For a complete application built on a Dynamic Consistency Boundary, see the jasperfx.net tutorial
[Event Sourcing with Dynamic Consistency Boundaries](https://jasperfx.net/news/event-sourcing-with-dynamic-consistency-boundaries). It uses Marten, and the Wolverine side of it is the same with Fisher.

### Implied DCB Tags <Badge type="tip" text="7.0" />

A `[DcbModel]` handler works against Fisher as it does against Marten and Polecat, and so do implied tags. With Fisher 2,
an event can carry its own Dynamic Consistency Boundary tags, so no `WithTag()` is needed where it is appended:
`[DcbTag]` members, tag rules (`opts.Events.TagWith<TEvent>(...)` or `TagEventsBy(...)`), and tag types discovered
from the strong-typed identity of an aggregate projection (on by default). See
[Implied Tags](/guide/durability/marten/event-sourcing#implied-tags) on the Marten page for the full walk-through.

<!-- snippet: sample_fisher_implied_dcb_tags_events -->
<a id='snippet-sample_fisher_implied_dcb_tags_events'></a>
```cs
public record WorkshopId(Guid Value);

public record AttendeeId(Guid Value);

// Tagged through [DcbTag] members only
public record WorkshopScheduled([property: DcbTag] WorkshopId Workshop, int Capacity);

public record WorkshopExtended([property: DcbTag] WorkshopId Workshop, int ExtraSeats);

// Tagged through a tag rule only: the attendee is a plain Guid, which no [DcbTag] member could tag
public record AttendeeRegistered(Guid Attendee, string Name);

public record AttendeeCheckedIn(Guid Attendee);

// Both: [DcbTag] tags the workshop, a tag rule tags the attendee
public record SeatReserved([property: DcbTag] WorkshopId Workshop, Guid Attendee);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/FisherTests/Dcb/ImpliedTags/WorkshopDomain.cs#L12-L31' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_implied_dcb_tags_events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_fisher_implied_dcb_tags_configuration -->
<a id='snippet-sample_fisher_implied_dcb_tags_configuration'></a>
```cs
opts.Services.AddFisher(m =>
    {
        m.Connection(theDatabase.ConnectionString);
        m.AutoCreateSchemaObjects = AutoCreate.All;

        // A [DcbTag] member or a tag rule never registers its tag type
        m.Events.RegisterTagType<WorkshopId>("workshop").ForAggregate<SeatAllocation>();
        m.Events.RegisterTagType<AttendeeId>("attendee").ForAggregate<SeatAllocation>();

        // Tag rules for the events that carry the attendee as a plain Guid
        m.Events.TagWith<AttendeeRegistered>(e => new AttendeeId(e.Attendee));
        m.Events.TagWith<AttendeeCheckedIn>(e => new AttendeeId(e.Attendee));
        m.Events.TagWith<SeatReserved>(e => new AttendeeId(e.Attendee));

        // No RegisterTagType<RoomId>(): tag type discovery (on by default) registers the
        // projection's identity as a tag type
        m.Projections.Add<RoomScheduleProjection>(ProjectionLifecycle.Live);
    })
    .ApplyAllDatabaseChangesOnStartup()
    // Forward committed events, with their implied tags, to Wolverine handlers
    .IntegrateWithWolverine(i => i.UseFastEventForwarding = true);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/FisherTests/Dcb/ImpliedTags/implied_dcb_tags_6207.cs#L48-L72' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_implied_dcb_tags_configuration' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_fisher_implied_dcb_tags_handler -->
<a id='snippet-sample_fisher_implied_dcb_tags_handler'></a>
```cs
// A decision over both: the workshop's events are tagged by [DcbTag], the attendee's by a tag rule, and the
// SeatReserved it appends gets both tags the same way, with no WithTag anywhere
public record ReserveSeat(WorkshopId Workshop, AttendeeId Attendee);

public static class ReserveSeatHandler
{
    public static EventTagQuery Load(ReserveSeat command)
        => EventTagQuery.For(command.Workshop).AndEventsOfType<WorkshopScheduled, WorkshopExtended, SeatReserved>()
            .Or(command.Attendee).AndEventsOfType<AttendeeRegistered>();

    public static SeatReserved Handle(ReserveSeat command, [DcbModel] SeatAllocation? allocation)
    {
        if (allocation is not { Scheduled: true }) throw new InvalidOperationException("The workshop was never scheduled");
        if (!allocation.Registered) throw new InvalidOperationException("The attendee never registered");
        if (allocation.Reserved >= allocation.Capacity) throw new InvalidOperationException("The workshop is full");

        return new SeatReserved(command.Workshop, command.Attendee.Value);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/FisherTests/Dcb/ImpliedTags/WorkshopDomain.cs#L85-L107' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fisher_implied_dcb_tags_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A concurrent decision over the same boundary fails with a `DcbConcurrencyException`, which a retry policy
(`opts.OnException<DcbConcurrencyException>().RetryTimes(3)`) decides again, and which Wolverine.Http maps to a
`409 Conflict`.

## Natural Keys <Badge type="tip" text="7.0" />

Fisher supports natural keys on aggregates, and so does Wolverine's aggregate handler workflow on Fisher. You define
the aggregate with `[NaturalKey]` and `[NaturalKeySource]` just like you would for Marten, and then load it by its key
with an inferred key, or with the key type named on `[WriteAggregate<TKey>]`, `[ReadAggregate<TKey>]` or, over HTTP,
`[Aggregate<TKey>]`:

<!-- snippet: sample_wolverine_fisher_natural_key_type_argument -->
<a id='snippet-sample_wolverine_fisher_natural_key_type_argument'></a>
```cs
public static class FiNkSeatHandlers
{
    public static FiNkSeat? LastSeat;
    public static FiNkSeatView? LastView;
    public static FiNkSeat? LastMaybe;

    // Name the key type when the message carries more than one key, or to say so up front
    public static FiNkSeatHeld Handle(HoldFiNkSeat command, [WriteAggregate<FiNkSeatCode>] FiNkSeat seat)
        => new(command.Holder);

    // Reads by natural key
    public static void Handle(ViewFiNkSeat query, [ReadAggregate<FiNkSeatCode>] FiNkSeat seat) => LastSeat = seat;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/FisherTests/natural_keys_in_7_0.cs#L356-L370' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_fisher_natural_key_type_argument' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Reads by key, nullable keys, the version check, exclusive loads and the decider workflow (`[AggregateHandler]`) by
natural key all work like they do on Marten, so see [Natural Keys](/guide/durability/marten/event-sourcing#natural-keys)
on the Marten page for the whole story. Mapped natural keys work too, so a read model of the same streams can be loaded
through the aggregate's lookup by the aggregate's own key:

<!-- snippet: sample_wolverine_fisher_mapped_natural_key -->
<a id='snippet-sample_wolverine_fisher_mapped_natural_key'></a>
```cs
// A read model of the same streams, found through FiNkSeat's lookup by the seat's code
public class FiNkSeatView
{
    public Guid Id { get; set; }

    [MappedNaturalKey<FiNkSeat>]
    public FiNkSeatCode Code { get; set; } = null!;

    public int Holds { get; set; }

    public void Apply(FiNkSeatAdded e) => Code = e.Code;

    public void Apply(FiNkSeatHeld e) => Holds++;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/FisherTests/natural_keys_in_7_0.cs#L323-L338' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_fisher_mapped_natural_key' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
An exclusive load on Fisher locks the whole SQLite file until the handler's changes are saved, not just the one stream,
because that's the lock SQLite has. Keep exclusive handlers short.
:::

See [What Each Store Supports](/guide/durability/marten/event-sourcing#what-each-store-supports) for the full table.

## Ancillary stores

A second Fisher store registered with `AddFisherStore<T>()` integrates the same way, and the
provider-agnostic `[Storage(typeof(IMyStore))]` attribute routes a handler to it without naming
Fisher anywhere in your code:

```cs
builder.Services.AddFisherStore<IPlayerStore>(opts =>
    {
        opts.Connection("Data Source=players.db");
    })
    .ApplyAllDatabaseChangesOnStartup()
    .IntegrateWithWolverine();

// ...and in a handler
[Storage(typeof(IPlayerStore))]
public static void Handle(RecordPlayerScore command, IDocumentSession session)
{
    session.Store(new Player { Id = command.Name, Score = command.Score });
}
```

In a modular monolith, where one module's assembly maps to one store, you can declare that once instead of
marking every handler <Badge type="tip" text="6.39" />:

```cs
// Every message handler, HTTP endpoint and gRPC service in this assembly commits
// through the IPlayerStore ancillary store.
opts.Policies.UseAncillaryStorageFromAssemblyContaining<SomeModuleType>(typeof(IPlayerStore));

// ...or, when several modules share one assembly, scope by namespace (child namespaces included)
opts.Policies.UseAncillaryStorageFromNamespaceContaining<SomeModuleType>(typeof(IPlayerStore));
```

An explicit `[Storage]` or `[FisherStore]` still wins for a single handler that needs to opt out. Note that for
gRPC services this is the *only* mechanism that works -- the gRPC chains never apply chain-modifying attributes, so
`[Storage]` is silently ignored there.

Each store is **its own file**, which is what gets two concurrent writers out of SQLite rather than
having them contend on one. Wolverine's durability tables for an ancillary store live in that
store's file, alongside its documents and events.

## Operation Side Effects <Badge type="tip" text="6.35" />

`FisherOps` is the Fisher twin of [`MartenOps`](../marten/operations) and
[`PolecatOps`](../polecat/operations): a handler returns a *value* describing the write instead of
taking an `IDocumentSession` and doing it, which keeps the handler a pure function you can unit test
on its return values alone.

```csharp
public static IEnumerable<IFisherOp> Handle(PurgeAccount command)
{
    yield return FisherOps.HardDelete<Account>(command.AccountId);
    yield return FisherOps.UndoDeleteWhere<Invitation>(x => x.AccountId == command.AccountId);
    yield return FisherOps.Patch<Account>(command.AccountId, p => p.Set(x => x.Locked, true));
    yield return FisherOps.QueueSqlCommand("delete from audit where account = ?", command.AccountId);
    yield return FisherOps.Append(command.AuditStreamId, new AccountPurged(command.AccountId));
    yield return FisherOps.ArchiveStream(command.AccountStreamId);
}
```

Alongside `Store` / `StoreMany` / `StoreObjects` / `Insert` / `Update` / `Delete` / `StartStream`,
the set covers:

| Op | What it reaches |
|---|---|
| `HardDelete(doc)`, `HardDelete<T>(id)`, `HardDeleteWhere<T>(filter)` | `HardDelete` / `HardDeleteWhere` |
| `UndoDeleteWhere<T>(filter)` | `UndoDeleteWhere` |
| `UpdateRevision`, `TryUpdateRevision` | same names |
| `Patch<T>(id, ...)`, `PatchWhere<T>(filter, ...)` | `Patch<T>()` fluent API |
| `QueueSqlCommand(sql, ...)` (+ a custom placeholder overload) | `QueueSqlCommand` |
| `Append(streamId \| streamKey, ...)`, with an optional expected version | `Events.Append` |
| `ArchiveStream(streamId \| streamKey)` | `Events.ArchiveStream` |

Every op implements `ITenantedFisherOp`, so one extension scopes any of them while preserving the
concrete return type:

```csharp
FisherOps.ArchiveStream(command.OrderId).ForTenant(command.TenantId);
FisherOps.StoreMany(items).ForTenant(tenantId).With(oneMore);
```

Two invariants are enforced at construction rather than at `SaveChangesAsync()` time, where a
handler that returned a side effect looking perfectly valid would otherwise blow up much later:
`HardDelete<T>()` and `Patch<T>()` reject an id that is not a `string`, `Guid`, `int` or `long`
(Fisher has no `object`-typed overload to fall back on), and `Append` / `ArchiveStream` refuse
`Guid.Empty` and an empty stream key -- the Guid/string discrimination is on `Guid.Empty`, the same
sentinel `StartStream<T>` uses, so an empty id would otherwise silently take the string branch.

::: tip
Fisher has no `InsertObjects` / `DeleteObjects`, no `UpdateExpectedVersion`, and no
`UnArchiveStream` / `TombstoneStream` (those last two are Polecat's own), so there is no `FisherOps`
factory for any of them. Its revision API is `int`-based rather than `long`, and `FisherOps` takes
`int` to match rather than widening it to a value the store cannot hold.
:::

## What is not supported yet

Wolverine.Fisher is deliberately narrower than the Marten and Polecat integrations in its first
release. The following are tracked as follow-up work rather than shipped-but-broken:

| Not yet supported | Why |
|---|---|
| Multi-tenancy | Fisher's tenancy is a **file per tenant**, so Wolverine's durability tables cannot follow a tenant across files without a second writer per file |
| Cluster durability modes | One file, one node -- see above |
| Schema-qualified transport tables | SQLite has no schemas; use `PrefixName` to prefix the queue tables instead |

::: tip
SQLite has no schemas, so Wolverine uses table name prefixes to keep separate sets of tables apart inside a
shared file. `MessageStorageSchemaName` prefixes the inbox, outbox and node tables, and `PrefixName` prefixes
the native SQLite queue tables. See [Prefixing native SQLite queue tables](#prefixing-native-sqlite-queue-tables).
:::
