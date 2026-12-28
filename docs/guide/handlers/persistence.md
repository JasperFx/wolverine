# Persistence Helpers

Philosophically, Wolverine is trying to enable you to write the message handlers or HTTP endpoint
methods with low ceremony code that's easy to test and easy to reason about. To that end, Wolverine
has quite a few tricks to utilize your persistence tooling from your handler or HTTP endpoint code
without having to directly couple your behavioral code to persistence infrastructure:

* The [storage action side effect model](/guide/handlers/side-effects.html#storage-side-effects) for pure function handlers that involve database "writes"
* The [aggregate handler workflow](/guide/durability/marten/event-sourcing) with Marten for highly testable CQRS + Event Sourcing systems
* Specific [integration with Marten and Wolverine.HTTP](/guide/http/marten)

These all speak one vocabulary, and none of it names your database:

| You want | Use |
|---|---|
| A document or entity loaded for you | `[Entity]` |
| The same, but from a store you name | [`[FromMarten]` / `[FromEfCore]`](#naming-the-store-explicitly) |
| An event sourced model loaded for **writing**, with concurrency protection | `[WriteModel]` |
| An event sourced model's current state, read only | `[ReadModel]` |
| The whole method to be an event sourced command handler | `[DeciderFunction]` |
| An event sourced model spanning several streams, matched by tag | `[DcbModel]` |
| A stream's metadata -- version, type, timestamps -- **unfolded** | [`[StreamState]`](#raw-stream-reads) |
| A stream's raw events, **unfolded** | [`[StreamEvents]`](#raw-stream-reads) |
| To write a document back | `Storage.Store` / `Insert` / `Update` / `Delete` / `Nothing<T>` |
| To append events to a stream | [`Storage.AppendEvents` / `Storage.StartStream`](/guide/handlers/side-effects#event-side-effects) |
| To append to an aggregate's stream **without loading** the aggregate | [`Storage.AppendEvents<T>`](/guide/handlers/side-effects#appending-to-an-aggregate-s-stream-without-loading-it) |
| Every document of a type | [`[All]`](#reading-every-document-of-a-type) |
| The store's raw `IQueryable<T>` | [`[Queryable]`](#the-raw-iqueryable-escape-hatch) |
| The event store's write API | [`IEventStoreOperations`](#injecting-the-event-store-operations) |

## Automatically Loading Entities to Method Parameters <Badge type="tip" text="3.6" />

A common need when building Wolverine message handlers or HTTP endpoints is to need to load
an entity object based on an identity value in either the message itself, the HTTP request body, or
an HTTP route argument. In these cases, you'll generally pluck the correct value out of the 
message or route arguments, then call into an EF Core `DbContext` or a Marten/RavenDb `IDocumentSession`
to load the entity for you before proceeding on with your work. Since this usage is so common,
Wolverine has the `[Wolverine.Persistence.Entity]` attribute to just do that for you and have the right entity "pushed" into
your message handler. 

Here's a simple example of a message handler that's also a valid Wolverine.HTTP endpoint using this attribute. First though,
the message type and/or HTTP request body:

<!-- snippet: sample_rename_todo -->
<a id='snippet-sample_rename_todo'></a>
```cs
public record RenameTodo(string Id, string Name);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Todos/Todo2.cs#L23-L26' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rename_todo' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

and the handler & endpoint code handling that message type:

<!-- snippet: sample_using_entity_attribute -->
<a id='snippet-sample_using_entity_attribute'></a>
```cs
// Use "Id" as the default member
[WolverinePost("/api/todo/update")]
public static Update<Todo2> Handle(
    // The first argument is always the incoming message
    RenameTodo command, 
    
    // By using this attribute, we're telling Wolverine
    // to load the Todo entity from the configured
    // persistence of the app using a member on the
    // incoming message type
    [Entity] Todo2 todo)
{
    // Do your actual business logic
    todo.Name = command.Name;
    
    // Tell Wolverine that you want this entity
    // updated in persistence
    return Storage.Update(todo);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Todos/Todo2.cs#L54-L75' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_entity_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In the code above, the `Todo2` argument would be filled by trying to load that `Todo2` entity
from persistence using the value of `RenameTodo.Id`. If you were using Marten as your persistence
mechanism, this would be using `IDocumentSession.LoadAsync<Todo2>(id)` to load the entity with the RavenDb usage being similar. If
you were using EF Core and had an `Todo2DbContext` service registered in your system, it would
be using `Todo2DbContext.FindAsync<Todo2>(id)`. 

### Finding the identity value

With no name given, as in `[Entity] Todo2 todo`, Wolverine looks for the identity value in the route values, the query
string and the members of the message or request body, trying these names in order and using the first one it finds:

1. `{EntityType}Id`, such as `Todo2Id`
2. `Id`
3. The member the store maps as the entity's identity <Badge type="tip" text="7.2" />. That's an `[Identity]` member on a
   Marten, Polecat or Fisher document, or the identity configured in Marten or RavenDB
   (RavenDB <Badge type="tip" text="7.3" />), or the single primary key property of an EF Core entity, such as
   `HasKey(x => x.BookingId)`.

Each name counts only for a value of the entity's identity type, so a `string BookingId` on the message is passed over
for a document keyed by a `Guid`. Name the value in the attribute, as in `[Entity("bookingId")]`, when none of these fit.

#### A strong-typed id on the message <Badge type="tip" text="7.2" />

When the document's identity is a primitive (`Guid`, `string`, `int` or `long`) and the message or request body carries
that value as a strong-typed id, Wolverine loads by the value the strong-typed id wraps. Nothing to configure:

```cs
public readonly record struct BookingId(Guid Value);

public record CheckedOut(BookingId BookingId);

public class Folio
{
    public Guid Id { get; set; }
    public decimal Balance { get; set; }
}

// Loaded by command.BookingId.Value, since Folio is keyed by a Guid
public static void Handle(CheckedOut command, [Entity(nameof(CheckedOut.BookingId))] Folio? folio) { }
```

This is only a fallback, tried after every name above has failed for a value of the identity type, and only for a
strong-typed id whose wrapped value is exactly that type. A strong-typed id is the usual shape: one public value property,
built by a constructor or a static factory that takes the value. Some cases are not unwrapped:

* A nullable strong-typed id, such as `BookingId?`.
* A strong-typed id that wraps another type, such as a `string` id against a `Guid`-keyed document.
* A primitive on the message against a document keyed by a strong-typed id.

These fail at startup with an [`InvalidEntityLoadUsageException`](/errors/invalid-entity-load-usage-exception) that names
the member, its type and the identity type, rather than only saying the value could not be found. Make the types agree, or
load the entity in a `Load` or `Before` method.

```cs
public class BookingLookup
{
    // Marten, Polecat and Fisher all map this as the identity
    [Identity] public Guid BookingId { get; set; }
    public int RoomNumber { get; set; }
}

// Found by the route value named for the mapped identity, with no name spelled out
[WolverineGet("/api/bookings/{bookingId}/room")]
public static BookingLookup Get([Entity] BookingLookup lookup) => lookup;
```

The same attribute works against a document stored as an Amazon S3 object, once its type is
registered with `UseAmazonS3Persistence()` -- see the [Amazon S3 integration](/guide/durability/amazon-s3) --
or as an Azure blob, once its type is registered with `UseAzureBlobStoragePersistence()` -- see the
[Azure Blob Storage integration](/guide/durability/azure-blob-storage). In both cases the identity is
mapped to an object key or blob name by the function you registered, rather than by the store.

By default, an `[Entity]` parameter that is not annotated nullable is required, so if the `Todo2` entity was not found in the database, then:

* As a message handler, it will just log that the entity could not be found and otherwise exit cleanly without doing any further processing
* As an HTTP endpoint, the handler would write out a status code of 404 (not found) and exit otherwise

A parameter annotated nullable, `[Entity] Todo2? todo`, is not required: a missing entity is handed to your method as
`null`, so your own null branch decides what a miss means, and the endpoint's OpenAPI description lists no 404 for
it. <Badge type="tip" text="7.2" /> This is the same rule `[WriteModel]` and `[ReadModel]` follow; see
[required-ness from the nullable annotation](#required-ness-from-the-nullable-annotation) below.

You can choose a different answer with the `OnMissing` property:

| `OnMissing` | Message handler | HTTP endpoint |
|---|---|---|
| `Simple404` (default) | Log it and stop | Empty **404** |
| `ProblemDetailsWith400` | Log it and stop | **400** with a `ProblemDetails` body |
| `ProblemDetailsWith404` | Log it and stop | **404** with a `ProblemDetails` body |
| `EmptyContentWith204` <Badge type="tip" text="6.28" /> | Log it and stop | Empty **204** |
| `ThrowException` | Throws `RequiredDataMissingException` | Throws `RequiredDataMissingException` |

`MissingMessage` sets the text of that answer -- the `ProblemDetails` detail, or the
[`RequiredDataMissingException`](/errors/required-data-missing-exception) message. Two placeholders are substituted into it:

| Placeholder | Replaced with |
|---|---|
| `{0}` | the identity value, through `string.Format` |
| `{Id}` | the identity value |

The message is escaped on its way into generated code, so a quote, a backslash or a newline in it is
safe. Where an entity was not addressed by a single identity value there is nothing to substitute, so
the message is used exactly as written and the stock message names the entity type rather than an id
it does not have.

If you need or want any other kind of failure handling on the entity not being found, you'll need to
use explicit code instead, maybe with a `LoadAsync()` "before" method to still keep your main
handler or endpoint method a *pure function*.

### Answering 204 instead of 404 <Badge type="tip" text="6.28" />

A bare 404 is indistinguishable from "you called a Url that does not exist." If you would rather say
"the Url is correct, but there is no body," use `OnMissing.EmptyContentWith204`:

```cs
[WolverineGet("/api/alerts/config/services/{serviceName}")]
public static ServiceAlertOverrides Get(
    [Entity(OnMissing = OnMissing.EmptyContentWith204)] ServiceAlertOverrides overrides)
    => overrides;
```

A request for a `serviceName` that has no overrides answers `204` with an empty body, and the generated
OpenAPI advertises `200` and `204` rather than `200` and `404`.

::: warning
Think about your clients before you reach for this. A 404 puts a miss on the failure branch of every
HTTP client; a 204 puts it on the success branch. Code that does `response.EnsureSuccessStatusCode()`
will start passing, and generated typed clients (NSwag, Kiota, Refit) will map the 204 onto their
success path -- so a miss can surface later as a null dereference instead of at the call site. If what
you actually want is a *distinguishable* 404, `OnMissing.ProblemDetailsWith404` names the type and the
identity in a `application/problem+json` body and keeps the failure on the failure branch.
:::

On a `GET` or `QUERY` endpoint, `EmptyContentWith204` also forces the entity to be treated as required
even if you wrote `Required = false`. Running the endpoint body with a null entity so it can return an
empty body anyway buys nothing, and it is the one combination where "not required" and "answer 204"
contradict each other. This does not apply to message handlers or to other HTTP methods.

If you genuinely don't need the `[Entity]` value to be required, annotate the parameter nullable, or say so explicitly
as here, which also works where nullable reference types are disabled:

<!-- snippet: sample_using_not_required_entity_attribute -->
<a id='snippet-sample_using_not_required_entity_attribute'></a>
```cs
[WolverinePost("/api/todo/maybecomplete")]
public static IStorageAction<Todo2> Handle(MaybeCompleteTodo command, [Entity(Required = false)] Todo2? todo)
{
    if (todo == null) return Storage.Nothing<Todo2>();
    todo.IsComplete = true;
    return Storage.Update(todo);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Todos/Todo2.cs#L142-L151' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_not_required_entity_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

So far, all of the examples have depended on a fall back to looking for either a case insensitive match "id"  
match on the message members for message handlers or the route arguments, then request input members
for HTTP endpoints. Wolverine will also look for "[Entity Type Name]Id", so in the case of `Todo2`, it would
look as well for a more specific `Todo2Id` member or route argument for the identity value. 

You can of course override this by just telling Wolverine what member name or route argument name
should have the identity like this:

<!-- snippet: sample_specifying_the_exact_route_argument -->
<a id='snippet-sample_specifying_the_exact_route_argument'></a>
```cs
// Okay, I still used "id", but it *could* be something different here!
[WolverineGet("/api/todo/{id}")]
public static Todo2 Get([Entity("id")] Todo2 todo) => todo;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Todos/Todo2.cs#L153-L158' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_specifying_the_exact_route_argument' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If you have any conflict between whether the identity should be found on either the route arguments
or request body, you can specify the identity value source through the `EntityAttribute.ValueSource` property
to one of these values:

<!-- snippet: sample_valuesource -->
<a id='snippet-sample_valuesource'></a>
```cs
public enum ValueSource
{
    /// <summary>
    /// This value can be sourced by any mechanism that matches the name. This is the default.
    /// </summary>
    Anything,
    
    /// <summary>
    /// The value should be sourced by a property or field on the message type or HTTP request type
    /// </summary>
    InputMember,
    
    /// <summary>
    /// The value should be sourced by a route argument of an HTTP request
    /// </summary>
    RouteValue,
    
    /// <summary>
    /// The value should be sourced by a query string parameter of an HTTP request
    /// </summary>
    FromQueryString,

    /// <summary>
    /// The value should be sourced by an HTTP request header or an Envelope header in message handlers
    /// </summary>
    Header,

    /// <summary>
    /// The value should be sourced from a claim on the ClaimsPrincipal. Only supported in HTTP endpoints.
    /// </summary>
    Claim,

    /// <summary>
    /// The value should be sourced from the return value of a named static method on the handler or endpoint class
    /// </summary>
    Method
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Wolverine/Attributes/ModifyChainAttribute.cs#L18-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_valuesource' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Naming the Store Explicitly <Badge type="tip" text="6.32" />

`[Entity]` is deliberately store-agnostic: it asks every registered persistence provider which of them
claims the entity type, and the first one that says yes builds the load. That is the right default, and it
is what lets the same handler compile against Marten, EF Core, or anything else you have configured.

Sometimes you want the store named in the code instead. For those cases there is an explicit attribute
per provider:

```cs
public static OrderSummary Handle(
    ReadOrder command,
    [FromMarten] Order order)
    => new(order.Id, order.Total);
```

There are two reasons to reach for one.

**Explicitness.** Some teams simply prefer a parameter to say where it comes from, especially in a codebase
where more than one persistence tool is in play and a reader cannot tell from the entity type alone.

**Disambiguation.** More substantially, two registered stores can both be able to claim the same type.
Marten's provider claims *every* document type, because Marten genuinely can persist any document, so
Wolverine consults selective providers first -- an entity mapped in an EF Core `DbContext` resolves to EF
Core no matter which integration was registered first. That precedence rule is correct as a default, but if
the type also lives in Marten and *that* is the copy you wanted, `[Entity]` has no way to know:

```cs
public static Report Handle(
    BuildReport command,
    // Mapped in a DbContext AND stored in Marten. A plain [Entity] would resolve to EF Core;
    // this says which one was meant.
    [FromMarten] Coupon coupon)
    => Report.For(coupon);
```

These attributes are `[Entity]` in every other respect. They inherit its implementation outright rather
than reimplementing it, so `Required`, `OnMissing`, `MissingMessage`, `MaybeSoftDeleted`, the identity
conventions, the explicit argument name constructor, the `ValueSource` options, and availability in
`Before` / `Validate` methods all behave identically. The one thing that changes is which provider builds
the load.

### When the Store Cannot Deliver

Because you named the store, Wolverine can tell you exactly what went wrong at code generation time
instead of quietly falling through to a different provider. There are two distinct failures, and they have
different remedies:

* **The store is not integrated at all.** `[FromMarten]` in an application that never called
  `IntegrateWithWolverine()` fails naming the parameter, its declaring method, and the bootstrapping call
  you are missing.
* **The store is integrated but does not know the type.** `[FromEfCore]` on a class that no registered
  `DbContext` maps fails saying exactly that, rather than reporting a generic "could not determine a
  matching persistence service".

Both are thrown while the handler or endpoint is being compiled, so a mistake surfaces at startup rather
than on the first message.

### The EF Core Extras <Badge type="tip" text="6.32" />

`[FromEfCore]` adds two loading options that only mean something to EF Core:

```cs
public static OrderSummary Handle(
    ReadOrder command,
    [FromEfCore(AsNoTracking = true, Include = "Lines.Product")] Order order)
    => OrderSummary.For(order);
```

`AsNoTracking` loads the entity detached from EF Core's change tracker. It is cheaper for a read-only
handler or endpoint -- but note that mutating a detached entity will **not** be picked up by the
transactional middleware's `SaveChangesAsync`, which is the entire point of asking for it.

`Include` eagerly loads a navigation property, and `Includes` takes several at once (they combine rather
than replace each other). A dotted path chains, so `Include = "Lines.Product"` is EF Core's
`Include(x => x.Lines).ThenInclude(x => x.Product)`. These are strings rather than lambdas because
attribute arguments have to be compile-time constants; they map onto EF Core's own string `Include`
overload, which is what makes a `ThenInclude` chain expressible at all.

::: tip What the extras change about the generated code
With neither option set, `[FromEfCore]` emits the same `DbContext.FindAsync` load that `[Entity]` does,
which can answer straight from the change tracker without touching the database. `FindAsync` supports
neither `Include` nor `AsNoTracking`, so asking for either one switches the generated load to a
`Set<T>()` query terminated by `FirstOrDefaultAsync` on the primary key. That is a real behavioral
difference, and it is why the attribute only makes the switch when you actually ask for it.
:::

Every include path is walked against the EF Core model while the chain is being compiled, so a typo is a
startup error that names the bad segment and lists the navigations that *do* exist on that type -- not a
runtime failure on the first message handled. Nothing is ever silently dropped: a request Wolverine cannot
honor (an unknown navigation, or a composite primary key, which the query form cannot express) is a
codegen error rather than a load that quietly ignores half of what you asked for.

### The Rest of the Family

`[FromMarten]` and `[FromEfCore]` ship first, and the family is being extended to the other persistence
providers on exactly the same shape -- same inherited `[Entity]` behavior, same two failure diagnostics.

<!-- Jeremy to review -->
For an [actor](/guide/durability/actors), `[ActorState]` <Badge type="tip" text="7.5" /> is the `[Entity]` that reads
the actor's last saved state without going through its mailbox. See
[Reading an Actor's State](/guide/durability/actors#over-http).

## Reading the First of a Type <Badge type="tip" text="6.28" />

`[Entity]` needs an identity to load by, which means it cannot express the *singleton document* -- a type
your system stores exactly one of, looked up by nothing at all. That is what `[FirstOrDefault]` is for. It
is the equivalent of `await session.Query<T>().FirstOrDefaultAsync()`, resolved through whichever
persistence provider owns the type:

```cs
[WolverineGet("/api/alerts/config/metrics/defaults")]
public static MetricsAlertDefaults GetMetricsDefaults([FirstOrDefault] MetricsAlertDefaults? defaults)
    => defaults ?? new MetricsAlertDefaults();
```

The point is storage agnostic code: that handler is valid whether the store behind it is Marten, Polecat,
Fisher, RavenDb, or EF Core, and it replaces the hand written version that had to name a session type:

```cs
// What [FirstOrDefault] replaces -- correct, but pinned to Marten
[WolverineGet("/api/alerts/config/metrics/defaults")]
public static async Task<MetricsAlertDefaults> GetMetricsDefaults(IDocumentSession session)
{
    var defaults = await session.Query<MetricsAlertDefaults>().FirstOrDefaultAsync();
    return defaults ?? new MetricsAlertDefaults();
}
```

Some things to know:

* The parameter is simply `null` when nothing matches, and your handler or endpoint **runs either way**.
  Unlike `[Entity]`, there is no `Required` and no `OnMissing` -- a miss here is not an error condition
  worth a 404, it is an ordinary answer to "is there one of these yet?". Write your own null branch,
  usually a `?? new T()` fallback.
* The query is **unfiltered**. If you need a predicate, use a `Before` method, a compiled query, or
  `[FromQuerySpecification]`; ordering semantics across five different LINQ providers is not something
  this attribute tries to promise.
* Usable in both message handlers and HTTP endpoints, and in `Before` / `Validate` methods.
* Supported by Marten, Polecat, Fisher, RavenDb, and EF Core. **CosmosDb is not supported** -- see below.

::: warning
CosmosDb cannot support `[FirstOrDefault]`. Wolverine's CosmosDb integration stores every user document
in a single shared `wolverine` container alongside Wolverine's own envelopes and node records, with no
per-type discriminator on user documents, so there is no way to ask for "the first document of type `T`"
without risking a different type entirely. A `[FirstOrDefault]` parameter on a CosmosDb-persisted type
fails at bootstrapping time with an error naming the provider, rather than returning something wrong at
runtime. Load the value explicitly in a `Before` method instead.
:::

## Reading Every Document of a Type <Badge type="tip" text="6.28" />

Where [`[FirstOrDefault]`](#reading-the-first-of-a-type) gives you one, `[All]` gives you all of them -- 
the equivalent of `await session.Query<T>().ToListAsync()`, resolved through whichever provider owns the
type:

```cs
[WolverineGet("/api/alerts/config/services")]
public static IReadOnlyList<ServiceAlertOverrides> GetAll([All] IReadOnlyList<ServiceAlertOverrides> overrides)
    => overrides;
```

* The parameter **must** be declared as `IReadOnlyList<T>`. Anything else fails with a message naming the
  parameter and what to change it to. That is the shape Marten and RavenDb return from `ToListAsync()`
  natively, and EF Core's `List<T>` converts to it implicitly, so every provider assigns straight across
  with no copying.
* An empty table yields an empty list, never `null` -- so there is no "missing" case and no `OnMissing`.
* The query is unfiltered. This is aimed at **small reference and configuration collections**; reading an
  entire table into memory is a decision, not a default.
* Supported by Marten, Polecat, Fisher, RavenDb and EF Core. **CosmosDb is not supported**, for the same
  reason `[FirstOrDefault]` is not -- see that section's warning.

### Batched Reads <Badge type="tip" text="6.28" />

On Marten, Polecat and Fisher, **two or more** batchable reads in the same handler or endpoint are resolved
in a *single database round trip* rather than one query each. Nothing to turn on -- write the parameters and
Wolverine batches them:

```cs
public static InventoryCounted Handle(
    CountInventory command,
    [All] IReadOnlyList<Part> parts,
    [All] IReadOnlyList<Supplier> suppliers)
    => new(parts.Count, suppliers.Count);
```

That generates one `CreateBatchQuery()`, enlists both reads, executes once, and then resolves each result -- 
instead of two separate round trips. `[All]` batches alongside the other batchable operations too, so an
`[All]` next to an `[Entity]` load or a query specification joins the same batch.

<Badge type="tip" text="7.2" /> Every declarative read below joins the same batch, in any combination, on the stores
listed:

| Read | Marten | Polecat | Fisher |
|---|---|---|---|
| `[FirstOrDefault]` | Yes | Yes | Yes |
| `[All]` | Yes | Yes | Yes |
| `[Entity]`, and `[Document]` on HTTP endpoints | Yes | Yes, for a `Guid`, `string`, `int` or `long` id, or a strong-typed id wrapping one | Yes, as Polecat |
| `[WriteAggregate]`, `[ReadAggregate]`, `[WriteModel]`, `[ReadModel]` | Yes | Yes | Yes |
| `[StreamState]`, `[StreamEvents]` | Yes | Yes | Yes |
| `[DcbModel]` / `[BoundaryModel]` | Yes | Yes | Yes |
| `[ReadDcbModel]` (the model and the events) | Yes | Yes | Yes |
| `[DocumentExists<T>]` / `[DocumentDoesNotExist<T>]` | Yes | Yes | Yes |
| Query specifications (`[FromQuerySpecification]`, a `Load` method returning one) | Yes, when the plan can batch | Not supported | Not supported |

So the handler below, with a singleton document and one other document, makes one round trip on all three stores:

```cs
public static IEnumerable<RollAvailability> Handle(RoomAdded added,
    [FirstOrDefault] BookingWindow? window,
    [Entity(nameof(RoomAdded.RoomNumber))] AvailabilityHorizon? horizon)
    => window is null || horizon is null ? [] : RollsBehind(window, [horizon]);
```

What does **not** join a batch:

* `[Queryable]`, which runs no query of its own.
* An actor's load, whose copy in memory comes first.
* On Polecat and Fisher, an `[Entity]` keyed by anything their batched `Load<T>()` does not take, such as a nullable id.
* A read keyed by what another read in the batch returns. When an `[Entity]` id comes from a method that takes a
  `[FirstOrDefault]` document, or a DCB tag query is built from a loaded document, that read waits for the batch and runs
  on its own after it. The other reads still share the batch.
* EF Core, RavenDb and CosmosDb reads. EF Core batches query specifications against the same `DbContext`, and nothing else.

<!-- Jeremy to review -->
The event-sourced reads join it as well: the aggregate loads behind `[WriteAggregate]`, `[ReadAggregate]`,
`[WriteModel]` and `[ReadModel]`, by stream id or by natural key, and `[StreamState]` / `[StreamEvents]`. Marten
already batched these, and Polecat and Fisher do from 7.0 <Badge type="tip" text="7.0" />.

A **single** read is deliberately left alone: the batch machinery buys nothing for one query, so a lone
`[All]` still emits the plain `Query<T>().ToListAsync()`.

<!-- Jeremy to review -->
<Badge type="tip" text="7.0" /> That holds for a lone aggregate load too, on all three stores: the aggregate handler
workflow on its own emits a plain `FetchForWriting()` call. Before 7.0, Marten wrapped a lone aggregate load in a
batched query of one.

::: tip
This is why `[All]` is worth preferring over [`[Queryable]`](#the-raw-iqueryable-escape-hatch) when you
genuinely want the whole collection -- a queryable you compose yourself cannot participate in the batch.
:::

## The Raw `IQueryable` Escape Hatch <Badge type="tip" text="6.28" />

`[Queryable]` injects the persistence mechanism's own `IQueryable<T>` -- Marten's `session.Query<T>()`,
EF Core's `dbContext.Set<T>()`, and so on -- into a message handler, HTTP endpoint, or middleware method:

```cs
[WolverineGet("/api/alerts/recent")]
public static async Task<IReadOnlyList<Alert>> GetRecent(
    [Queryable] IQueryable<Alert> alerts, CancellationToken token)
{
    return await alerts
        .Where(x => x.Level == "high")
        .OrderByDescending(x => x.RaisedAt)
        .Take(20)
        .ToListAsync(token);
}
```

::: danger Read this before using `[Queryable]`
This is the escape hatch, and it is a sharp one. Every other attribute on this page describes *what* you
want and leaves the store to satisfy it. This one hands you a provider-specific LINQ implementation.

**It is not portable in practice, even though the type is.** Marten, EF Core, RavenDb and CosmosDb LINQ
providers support very different subsets of LINQ. A query that compiles and runs correctly on one can
throw at *runtime* on another. The concrete example that will catch you: **Marten (since 9.0) refuses synchronous
LINQ execution outright**, so

```cs
var names = alerts.Where(x => x.Level == "high").ToArray();   // compiles everywhere
```

works on EF Core and throws `NotSupportedException: As of Marten 9.0, only asynchronous data access is
supported` on Marten. **Always use the async LINQ operators** — `ToListAsync()`, `FirstOrDefaultAsync()`,
`CountAsync()` -- and pass the `CancellationToken`.

**It reintroduces the coupling everything else here exists to remove**, and makes the method meaningfully
harder to unit test -- you can no longer hand it a list.

**An unbounded query is easy to write by accident.** There is no paging, no limit, and no guard.

**On CosmosDb especially:** Wolverine stores every user document in one shared container with no per-type
discriminator, so an unfiltered queryable can surface documents of entirely other types deserialized as
`T`. Filter on a discriminator of your own.
:::

Prefer `[All]` for a whole small collection, `[Entity]` for a single entity by identity, or a compiled
query / `[FromQuerySpecification]` for anything filtered that you want to stay testable and portable.

## Injecting the Event Store Operations <Badge type="tip" text="6.28" />

A handler, HTTP endpoint, or middleware method can take `JasperFx.Events.IEventStoreOperations` (or the
narrower write-only `IEventOperations`) directly as a parameter, and it resolves to the current session's
`Events` on Marten, Polecat and Fisher alike:

```cs
public static void Handle(RecordLedgerEntry command, IEventStoreOperations events)
{
    events.StartStream(command.Id, new LedgerEntryRecorded(command.Note));
}
```

Because it is the *current session's* operations, the appended events commit with the rest of the
handler's work through the outbox -- no `[Transactional]` needed. A handler marked
`[Storage(typeof(IMyStore))]` gets that ancillary store's session instead.

See [Event Store Abstractions](https://shared-libs.jasperfx.net/events/) in the JasperFx documentation for the whole
operations surface, what's portable across the stores and what isn't, and `AddInMemoryStoreForPrototyping()` for
trying out a model before you've picked a store.

::: tip
Returning [`Storage.AppendEvents()` / `Storage.StartStream()`](/guide/handlers/side-effects#event-side-effects)
is the lower ceremony option and keeps the handler a pure function. Reach for the injected operations when
you need something those two do not express.
:::

## Event Sourced Models <Badge type="tip" text="6.26" />

`[Entity]` resolves a *document* from whatever persistence your application configured. Its
counterparts for an *event sourced* model are `[WriteModel]` and `[ReadModel]`, and they work the
same way: you say what the parameter is for, and Wolverine works out which store owns it from the
persistence you already registered. The same handler code is valid whether that store is Marten or
Polecat.
The [Event Store Abstractions](https://shared-libs.jasperfx.net/events/) page in the JasperFx documentation explains
why that works on any store, and where that portability stops.

Use `[WriteModel]` when the handler is going to emit events. Wolverine loads the model's event
stream with concurrency protection, hands the current state to your method, and appends whatever
events you return back to that stream:

<!-- snippet: sample_using_write_model_attribute -->
<a id='snippet-sample_using_write_model_attribute'></a>
```cs
public static class ShipOrderHandler
{
    // [WriteModel] loads the Order's event stream with concurrency protection, hands you
    // the current state, and appends whatever events you return back to that same stream.
    // Nothing here names an event store -- the same handler is valid on Marten, Polecat or Fisher.
    public static OrderShipped Handle(ShipOrder command, [WriteModel] Order order)
    {
        return new OrderShipped(DateTimeOffset.UtcNow);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/EventSourcedModelSamples.cs#L30-L43' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_write_model_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Use `[DeciderFunction]` for the same workflow at the method or class level, where the model's
identity is read off the incoming command rather than off a marked parameter. The name is the
functional event sourcing one -- a decider is `decide(command, state) -> events`, which is exactly
what this workflow gives you: Wolverine supplies the `state` and persists the `events`, and your
method is a pure function in between.

<!-- snippet: sample_using_decider_function_attribute -->
<a id='snippet-sample_using_decider_function_attribute'></a>
```cs
// [DeciderFunction] is the method (or class) level form: it reads the model's identity off the
// incoming command -- MarkItemReady.OrderId here -- rather than off a marked parameter. The name
// is the functional event sourcing one: decide(command, state) -> events.
[DeciderFunction]
public static class MarkItemReadyHandler
{
    public static OrderItemReady Handle(MarkItemReady command, Order order)
    {
        return new OrderItemReady(command.Item);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/EventSourcedModelSamples.cs#L45-L59' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_decider_function_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Use `[ReadModel]` when the handler only needs to *look at* the model. It resolves the current state
through the store's `FetchLatest()` API, takes no stream lock, and expects no events back:

<!-- snippet: sample_using_read_model_attribute -->
<a id='snippet-sample_using_read_model_attribute'></a>
```cs
public static class ReadOrderStatusHandler
{
    // [ReadModel] resolves the model's current state through the store's FetchLatest() API.
    // No stream lock is taken, and Wolverine does not expect any events back.
    public static OrderStatusReport Handle(ReadOrderStatus query, [ReadModel] Order order)
    {
        return new OrderStatusReport(order.Shipped);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/EventSourcedModelSamples.cs#L61-L73' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_read_model_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

By default `[WriteModel]` and `[DeciderFunction]` use an optimistic concurrency check at the point
of commit. Opt into an exclusive lock on the stream instead with `ModelConcurrencyStyle.Exclusive`:

<!-- snippet: sample_write_model_with_exclusive_locking -->
<a id='snippet-sample_write_model_with_exclusive_locking'></a>
```cs
public static class ShipOrderExclusivelyHandler
{
    public static OrderShipped Handle(ShipOrder command,
        [WriteModel(LoadStyle = ModelConcurrencyStyle.Exclusive)] Order order)
    {
        return new OrderShipped(DateTimeOffset.UtcNow);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/EventSourcedModelSamples.cs#L75-L86' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_write_model_with_exclusive_locking' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Raw Stream Reads <Badge type="tip" text="6.30" />

`[ReadModel]` gives you a model *folded* from a stream's events. Sometimes folding is exactly the wrong
thing: a timeline endpoint, an audit view, or a "what happened to this order?" screen needs the history
itself, and the fold has already collapsed it. `[StreamState]` and `[StreamEvents]` are the raw reads for
those handlers.

`[StreamState]` resolves the stream's metadata -- version, aggregate type, created and updated timestamps -- 
and `[StreamEvents]` resolves its events as `IReadOnlyList<IEvent>`. Neither one folds anything. Both are
store-agnostic in the same way the rest of this vocabulary is, and the store batches them with any other
batchable load on the same handler into a single round trip:

<!-- snippet: sample_using_stream_state_and_events -->
<a id='snippet-sample_using_stream_state_and_events'></a>
```cs
public static class OrderTimelineHandler
{
    // [StreamState] gives you the stream's metadata -- version, aggregate type, created/updated
    // timestamps -- and [StreamEvents] gives you the raw events, WITHOUT folding either into an
    // aggregate. This is the read [ReadModel] cannot express, because folding has already thrown
    // away the history this handler exists to serve. Both fetches batch into one round trip.
    public static OrderTimeline Handle(
        OrderTimelineQuery query,
        [StreamState] StreamState state,
        [StreamEvents] IReadOnlyList<IEvent> events)
    {
        return new OrderTimeline(state.Version, events.Select(x => x.EventTypeName).ToArray());
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/EventSourcedModelSamples.cs#L134-L151' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_stream_state_and_events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Like `[ReadModel]`, `[StreamState]` takes its required-ness from the parameter's nullable annotation:
`StreamState state` stops the handler when the stream does not exist, and `StreamState? state` leaves
absence to you.

<!-- snippet: sample_stream_state_optional -->
<a id='snippet-sample_stream_state_optional'></a>
```cs
public static class OptionalOrderTimelineHandler
{
    // Nullable annotation decides the default, exactly as it does for [ReadModel]:
    // "StreamState state" is required and stops the handler when the stream does not exist,
    // "StreamState? state" leaves absence to you
    public static OrderTimeline Handle(OrderTimelineQuery query, [StreamState] StreamState? state)
    {
        return new OrderTimeline(state?.Version ?? 0, []);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/EventSourcedModelSamples.cs#L172-L185' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stream_state_optional' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning The identity convention is not the one `[Entity]` uses
This is the easiest thing here to get wrong. `[Entity] Order order` can infer an identity member named
`OrderId`, because the parameter's own type names your entity. The parameter type here is `StreamState` -- 
the *store's* vocabulary, not your aggregate -- so there is no aggregate name to infer from, and the
convention degrades to a member literally named `Id`.

For anything else, name the member explicitly:

<!-- snippet: sample_stream_state_with_named_identity -->
<a id='snippet-sample_stream_state_with_named_identity'></a>
```cs
public static class OrderAuditHandler
{
    // The identity convention here is NOT the one [Entity] and [ReadModel] use. Those infer
    // "OrderId" from the parameter's own type; the parameter type here is StreamState, which
    // names the store's vocabulary rather than your aggregate. So a bare [StreamState] resolves
    // only a member literally named "Id" -- name the member explicitly for anything else.
    public static OrderTimeline Handle(
        OrderAuditQuery query,
        [StreamState("OrderId")] StreamState state,
        [StreamEvents("OrderId")] IReadOnlyList<IEvent> events)
    {
        return new OrderTimeline(state.Version, events.Select(x => x.EventTypeName).ToArray());
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/EventSourcedModelSamples.cs#L153-L170' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stream_state_with_named_identity' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A miss is not silent. Wolverine throws [`InvalidEntityLoadUsageException`](/errors/invalid-entity-load-usage-exception) when the chain is compiled -- at
startup, not at the first request.
:::

#### There is deliberately no `Required` on `[StreamEvents]`

`[StreamState]` has a `Required` property; `[StreamEvents]` does not, and that asymmetry is intentional
rather than an oversight. A missing stream yields an **empty list**, not null, so the null-guard model the
rest of the `[Entity]` family is built on has nothing to test -- a guard would either never fire, or would
have to invent a count threshold. And "zero events" is a genuinely different question from "no such
stream."

When a handler needs an existence guard, pair the two. `[StreamState]` reads the same stream in the same
batch and answers the question precisely:

```csharp
public static OrderTimeline Handle(
    OrderTimelineQuery query,
    [StreamState] StreamState state,           // non-nullable, so this is the not-found guard
    [StreamEvents] IReadOnlyList<IEvent> events)
```

#### Choosing a store

Because these parameter types are store vocabulary rather than your own types, Wolverine cannot ask "who
owns this?" the way it can for `[ReadModel] Order`. Resolution goes, in order:

1. An explicit `AggregateType` -- `[StreamState(AggregateType = typeof(Order))]` -- which identifies the
   owning store and nothing else. It does not change what is read.
2. The ancillary store the chain was routed to by `[Storage(typeof(IMyStore))]`.
3. The single registered event store integration, when there is only one.

With more than one integration registered and no other signal, Wolverine throws at compile time with a
message naming both escape hatches rather than guessing.

There are also Marten-specific spellings, `[MartenStreamState]` and `[MartenStreamEvents]`, which exist
for the same reason [`[ReadAggregate]`](/guide/durability/marten/event-sourcing) does: they **name** their
store instead of resolving one, so they still work in a host that called `AddMarten(...)` without
`IntegrateWithWolverine()`, where nothing ever registers a persistence strategy. Prefer the store-agnostic
`[StreamState]` and `[StreamEvents]` in new code.

### Dynamic Consistency Boundaries <Badge type="tip" text="6.27" />

`[WriteModel]` and `[DeciderFunction]` are both about *one* stream. When the decision spans several -- 
"is this seat still free for this screening, and is this customer under their booking limit?" -- 
`[DcbModel]` is the same workflow over a **Dynamic Consistency Boundary**: a model projected from
every stream whose events match a tag query, with the store asserting at commit that no matching
event has landed in the meantime.

::: info Tutorial
For a complete application built this way, see the jasperfx.net tutorial
[Event Sourcing with Dynamic Consistency Boundaries](https://jasperfx.net/news/event-sourcing-with-dynamic-consistency-boundaries). It walks through the HotelManagement sample with
Wolverine, Marten and Bobcat.
:::

Because the boundary is a query rather than a stream id, the handler declares it in a `Load()` (or
`LoadAsync()` / `Before()` / `BeforeAsync()`) method returning an `EventTagQuery`:

<!-- snippet: sample_using_dcb_model_attribute -->
<a id='snippet-sample_using_dcb_model_attribute'></a>
```cs
public static class ReserveSeatHandler
{
    // A Dynamic Consistency Boundary is not one stream, so you say which events it spans with a
    // Load() (or Before()) method returning an EventTagQuery. Wolverine passes it to the store's
    // FetchForWritingByTags<T>().
    public static EventTagQuery Load(ReserveSeat command)
        => EventTagQuery.For(command.ScreeningId).Or(command.CustomerId);

    // [DcbModel] hands you the model projected from every event the query matched, and appends
    // what you return through the boundary -- with the store checking at commit that no matching
    // event has been written since. Nothing here names an event store.
    public static SeatReserved Handle(ReserveSeat command, [DcbModel] SeatAvailability availability)
    {
        if (availability.SeatsLeft <= 0)
        {
            throw new InvalidOperationException("The screening is sold out");
        }

        return new SeatReserved(command.ScreeningId, command.CustomerId);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/EventSourcedModelSamples.cs#L102-L126' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_dcb_model_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Mark the parameter as `IEventBoundary<T>` instead of `T` if you want the boundary handle itself -- 
its `Events`, its `LastSeenSequence`, and `AppendOne()` / `AppendMany()` for appending imperatively
rather than by returning events.

::: warning
DCB is newer than the single-stream workflow and not every event store integration implements it.
`[DcbModel]` against a store that does not will tell you so at codegen time.
:::

#### Reading a boundary without writing: `[ReadDcbModel]` <Badge type="tip" text="7.2" /> {#read-dcb-model}

`[DcbModel]` opens the boundary for writing: it calls `FetchForWritingByTags<T>()`, makes the handler transactional,
and appends what the handler returns. A GET endpoint or a query handler that only wants to *look* at the same model
uses `[ReadDcbModel]` instead. It keeps the same `Load()` / `Before()` convention returning an `EventTagQuery`, and
folds the matching events with the store's `AggregateByTagsAsync<T>()`: no boundary, no concurrency check, no
transaction, so the endpoint or handler itself can be a synchronous pure function of the model.

<!-- snippet: sample_read_dcb_model_get_endpoint -->
<a id='snippet-sample_read_dcb_model_get_endpoint'></a>
```cs
public static class MartenRoomAvailabilityEndpoint
{
    public static EventTagQuery Load(Guid roomId)
        => EventTagQuery.For(new RoomId(roomId)).AndEventsOfType<RoomOpened, RoomBooked>();

    // No session, no async: the read happens before this runs, and no match is a 404
    [WolverineGet("/marten/rooms/{roomId}/availability")]
    public static RoomAvailabilityView Get(Guid roomId, [ReadDcbModel] RoomAvailability room)
        => new(room.Sessions, room.Booked, room.Sessions - room.Booked);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Dcb/ImpliedTags/read_dcb_model_6574.cs#L283-L296' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_read_dcb_model_get_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The same on a query handler:

<!-- snippet: sample_read_dcb_model_query_handler -->
<a id='snippet-sample_read_dcb_model_query_handler'></a>
```cs
public static class RoomAvailabilityQueryHandler
{
    public static int Handled;

    public static EventTagQuery Load(GetRoomAvailability query)
        => EventTagQuery.For(query.Room).AndEventsOfType<RoomOpened, RoomBooked>();

    // A synchronous pure function of the model. No match stops the handler, as a required [ReadModel] does
    public static RoomAvailabilityView Handle(GetRoomAvailability query, [ReadDcbModel] RoomAvailability room)
    {
        Handled++;
        return new RoomAvailabilityView(room.Sessions, room.Booked, room.Sessions - room.Booked);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Dcb/ImpliedTags/read_dcb_model_6574.cs#L241-L258' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_read_dcb_model_query_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* **Missing model.** No event matching the query means no model. As with `[ReadModel]`, a parameter that is not
  annotated nullable is required by default: an HTTP endpoint answers 404 (or what `OnMissing` says) and a message
  handler stops. That 404 is part of the endpoint's OpenAPI description. `RoomAvailability? room` leaves absence to
  you. `Required`, `MissingMessage` and `OnMissing` work as they do on `[Entity]`.
* **The events themselves.** A parameter of type `IReadOnlyList<IEvent>` marked `[ReadDcbModel]` gets the events the
  query matched, from the store's `QueryByTagsAsync()`, in global sequence order, and is never missing, only empty.
  A handler can take both the model and the events; they are two reads, not one snapshot. Set `AggregateType` on an
  events-only parameter when more than one event store integration is registered.
* **Batched** <Badge type="tip" text="7.2" />. A handler that takes both the model and the events, or either one beside
  another batchable read, reads them in one batched query on Marten, Polecat and Fisher. See
  [batched reads](#batched-reads).
* Marten, Polecat and Fisher all support it, on HTTP endpoints and message handlers alike.

#### What the Event Model reads off a DCB handler <Badge type="tip" text="7.0" />

The derived [Event Model](/guide/command-line#what-the-derived-model-says-about-a-slice) describes a `[DcbModel]`
slice's consistency boundary from the same facts the workflow runs on, and nothing more: the model type on the
parameter, the presence of a `Load()` / `Before()` method returning an `EventTagQuery`, the command's members whose
types the store registered with `RegisterTagType<T>()`, and the tags bound to the model with `ForAggregate<T>()`.
The body of `Load()` is never read, so the query the model shows is the one implied by those facts. Mark a value the
system generates with `[JasperFx.Generated]` and personal data with `[JasperFx.Pii]` on the member (or a record's
positional parameter); the model's field shapes carry both flags, beside `[JasperFx.Identity]` for the identity.
<!-- Jeremy to review -->
`[JasperFx.EventModelLabel("…")]` in the same places gives a field the text the canvas shows in the domain's language.

Identity resolution follows the same conventions as `[Entity]`, in this order: an explicit
`[WriteModel("orderId")]`, then a member marked with `[JasperFx.Identity]` on the message, then a
`[Model Type Name]Id` member, then `id`, then a single member of the model's strong typed id type.
The `[Identity]` step is the one to reach for when the identity lives on a member whose name says
something else -- it is declared on the message, where it is true regardless of which handler form
reads it.

Missing-model behavior matches `[Entity]` as well: `Required`, `MissingMessage` and `OnMissing` mean
what they mean there, and both attributes honor the
[global entity defaults](#global-entity-defaults) below.

#### Required-ness from the nullable annotation

On `[WriteModel]` <Badge type="tip" text="6.27" />, `[ReadModel]` <Badge type="tip" text="6.27.1" /> and `[Entity]`
<Badge type="tip" text="7.2" />, `Required` **defaults to the opposite of the parameter's nullable annotation** --
`Order order` is required and gets a not-found guard, `Order? order` is not and is handed to your method as `null` so
your own null branch runs. Setting `Required` explicitly overrides the annotation either way. On an HTTP endpoint the
OpenAPI description follows: a 404 (or whatever `OnMissing` answers) is listed only for a required parameter.

On `[Entity]`, and the attributes built on it such as `[Document]`, `[FromMarten]` and `[FromEfCore]`, an attribute that
says what a miss should do -- `OnMissing` or `MissingMessage` -- reads as required too, so
`[Entity(OnMissing = OnMissing.ProblemDetailsWith400)] Order? order` still refuses a missing order with a 400.

::: warning Behaviour change in 7.2 for `[Entity]`
Before 7.2, `[Entity]` was required whatever the annotation, so `[Entity] Order? order` still answered 404 (or stopped
the message handler) and the method's null branch never ran. From 7.2 that method runs with a `null`. Code that wrote
`T?` and still relies on the 404 needs `Required = true`.
:::

::: warning The store-specific aggregate spellings keep the old default
`[WriteAggregate]` and `[ReadAggregate]` **do not** infer from the annotation. They predate it, and quietly dropping a
not-found guard from existing code is a change that only shows up at runtime -- so they keep their unconditional
`Required = true`. Say `Required = false` explicitly on those, or move to `[WriteModel]` / `[ReadModel]`.

In a project compiled with `<Nullable>disable</Nullable>` the annotation cannot be read, so
`[WriteModel]`, `[ReadModel]` and `[Entity]` also fall back to `Required = true`.
:::

::: warning Every return value is an event
Under `[WriteModel]` and `[DeciderFunction]` alike, anything the method returns that is not
recognized as something else is **appended to the model's event stream**. That includes a value you
may have meant to publish as a cascading message -- it will land in the stream instead, quietly.

To do both, return a tuple: the events collection is appended and the other member is published.

```cs
public static (IReadOnlyList<object>, OrderShipmentNotice) Handle(
    ShipOrder command, [WriteModel] Order order)
{
    return ([new OrderShipped(DateTimeOffset.UtcNow)], new OrderShipmentNotice(command.OrderId));
}
```
:::

::: tip
Every store integration also ships its own name for these -- `[WriteAggregate]`, `[ReadAggregate]`,
`[AggregateHandler]` and `[BoundaryModel]` in `Wolverine.Marten`, `Wolverine.Polecat` and `Wolverine.Fisher`, plus
`[Aggregate]` in the matching `Wolverine.Http.*` package. As of Wolverine 6.26 (6.27 for
`[BoundaryModel]`) those all inherit from the attributes above and behave identically, so existing
code needs no change. Prefer the store-agnostic names in new code.

One thing to know if you mix them: `Wolverine.Marten`, `Wolverine.Polecat` and `Wolverine.Fisher` each have their own
public `ConcurrencyStyle` enum, which is why the core one is `ModelConcurrencyStyle`. A file that
imports both `Wolverine.Marten` and `Wolverine.Persistence.EventSourcing` sees both names, and they
do not collide.
:::

## Global Entity Defaults <Badge type="tip" text="5.16" />

If you want consistent entity-missing behavior across your entire application without having to set `OnMissing` or
`MaybeSoftDeleted` on every single `[Entity]`, `[Document]`, `[Aggregate]`, `[ReadAggregate]`, or `[WriteAggregate]`
attribute, you can configure global defaults through `WolverineOptions.EntityDefaults`:

```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Set global defaults for all entity-loading attributes
        opts.EntityDefaults.OnMissing = OnMissing.ProblemDetailsWith404;
        opts.EntityDefaults.MaybeSoftDeleted = false;
    }).StartAsync();
```

With the configuration above, every `[Entity]` parameter that does not explicitly set `OnMissing` will use
`ProblemDetailsWith404` instead of the built-in `Simple404` default. Likewise, every `[Entity]` parameter that
does not explicitly set `MaybeSoftDeleted` will treat soft-deleted entities as missing.

You can still override the global default on any individual attribute:

```cs
public static class MyHandler
{
    // This handler uses the global default for OnMissing
    public static MyResult Handle(MyCommand command, [Entity] MyEntity entity)
    {
        // ...
    }

    // This handler explicitly overrides to ThrowException regardless of the global default
    public static MyResult Handle(MyOtherCommand command,
        [Entity(OnMissing = OnMissing.ThrowException)] MyEntity entity)
    {
        // ...
    }
}
```

The resolution order is: **Explicit attribute value > Global default > Built-in default** (`Simple404` / `true`).

::: tip
`EntityDefaults.OnMissing` reaches every attribute that loads data this way -- `[Entity]`, `[Document]`,
`[Aggregate]`, `[ReadAggregate]`, `[WriteAggregate]`, `[ReadModel]`, `[WriteModel]`, and the DCB
attributes. Setting it to `OnMissing.EmptyContentWith204` changes the answer for *all* of them, including
aggregate endpoints you may not have been thinking about. Set it on the individual attributes instead if
you only meant a subset.
:::

Some other facts to know about `[Entity]` usage:

* Supported by the Marten, Polecat, Fisher, EF Core, RavenDb, CosmosDb, Redis, Amazon S3 and Azure Blob Storage integrations, and by the in-memory store
* For EF Core usage, Wolverine has to be able to figure out which `DbContext` type persists the entity type of the parameter
* In all cases, Wolverine is trying to "know" what the identity type for the entity type is (`Guid`? `int`? Something else?) from the underlying persistence tooling and use that to help parse route arguments as needed
* `[Entity]` cannot support any kind of composite key or identity
* `[Entity]` can be used for both HTTP endpoints and message handler methods
* `[Entity]` can be used for `Before` / `Validate` methods in compound handlers
* If an `[Entity]` attribute is used in the main handler or endpoint method, you can still resolve the same entity type as a parameter to a `Before` method without needing to use the attribute again

::: tip
As with other kinds of Wolverine "magic", lean on the [pre-generated code](/guide/codegen) to let Wolverine explain
what it's doing with your method signatures.
:::
