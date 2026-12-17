# Integration with Fisher

The `Wolverine.Http.Fisher` library adds the ability to more deeply integrate Fisher
into Wolverine.HTTP by utilizing information from route arguments.

To install that library, use:

```bash
dotnet add package WolverineFx.Http.Fisher
```

This is the Fisher counterpart to [Wolverine.Http.Marten](/guide/http/marten) and
[Wolverine.Http.Polecat](/guide/http/polecat) -- the three packages carry the same attributes over
their respective stores, so the usage below will look familiar if you have used either sibling.

## Passing Fisher Documents to Endpoint Parameters

::: tip
The `[Entity]` attribute is supported by both message handlers and HTTP endpoints for loading documents by identity.
:::

Consider a common case: an HTTP endpoint that works on a Fisher document loaded by the value of one
of the route arguments. Longhand, that is:

```cs
[WolverineGet("/invoices/longhand/{id}")]
[ProducesResponseType(404)]
[ProducesResponseType(200, Type = typeof(Invoice))]
public static async Task<IResult> GetInvoice(
    Guid id,
    IQuerySession session,
    CancellationToken cancellationToken)
{
    var invoice = await session.LoadAsync<Invoice>(id, cancellationToken);
    if (invoice == null) return Results.NotFound();

    return Results.Ok(invoice);
}
```

Using the `[Entity]` attribute, this becomes much simpler:

```cs
[WolverineGet("/invoices/{id}")]
public static Invoice Get([Entity] Invoice invoice)
{
    return invoice;
}
```

The `[Entity]` attribute was able to use the "id" route parameter. By default, Wolverine looks first
for a route variable named "invoiceId" (the document type name + "Id"), then falls back to "id". You
can override the matching explicitly:

```cs
[WolverinePost("/invoices/{number}/approve")]
public static IFisherOp Approve([Entity("number")] Invoice invoice)
{
    invoice.Approved = true;
    return FisherOps.Store(invoice);
}
```

If the `Invoice` document does not exist, the route stops and returns a 404. Set `Required` to
`false` to have your handler execute anyway, or use the `OnMissing` property for any other answer -- 
a `ProblemDetails` body, a thrown exception, or an empty `204` with `OnMissing.EmptyContentWith204`.
See [the full `OnMissing` table](/guide/handlers/persistence#automatically-loading-entities-to-method-parameters).

## Fisher Aggregate Workflow

HTTP endpoints can play inside the full Wolverine + Fisher combination described in
[the Fisher integration guide](/guide/durability/fisher/).

To opt into the aggregate workflow using a route argument for the aggregate id, use the
`[Aggregate]` attribute on an endpoint method parameter:

```cs
[WolverinePost("/orders/{orderId}/ship"), EmptyResponse]
public static OrderShipped Ship(ShipOrder command, [Aggregate] Order order)
{
    if (order.HasShipped)
        throw new InvalidOperationException("This has already shipped!");

    return new OrderShipped();
}
```

You do not have to supply a command in the request body at all:

```cs
[WolverinePost("/orders/{orderId}/ship2"), EmptyResponse]
public static OrderShipped Ship2([Aggregate] Order order)
{
    return new OrderShipped();
}
```

A couple of notes:

* Return value handling for events follows the same rules as the message handler workflow
* The endpoint returns a 404 response code if the aggregate does not exist
* The aggregate id can be set explicitly, like `[Aggregate("number")]`
* This usage automatically applies the transactional middleware

### Always Enforcing Consistency

`[ConsistentAggregate]` behaves exactly as `[Aggregate]` except that it sets
`AlwaysEnforceConsistency`, so Fisher enforces an optimistic concurrency check on the referenced
stream even when the endpoint appends no events:

```cs
[WolverinePost("/orders/{orderId}/confirm"), EmptyResponse]
public static OrderConfirmed Confirm([ConsistentAggregate] Order order)
{
    return new OrderConfirmed();
}
```

### Overriding Version Discovery

By default, Wolverine looks for a variable named `version` for optimistic concurrency checks. Use
`VersionSource` to point at a different one:

```cs
[WolverinePost("/orders/{orderId}/ship/{expectedVersion}")]
[EmptyResponse]
public static OrderShipped Ship(
    ShipOrder command,
    [Aggregate(VersionSource = "expectedVersion")] Order order)
{
    return new OrderShipped();
}
```

A stream that does not exist is a missing aggregate before it is a version mismatch: whatever the expected version,
a required aggregate answers 404 (or what its `OnMissing` asks for), as RFC 9110 §13.2.1 expects of a request that would
fail without its precondition. Only an existing stream at another version, or an aggregate that isn't required, fails
with a `ConcurrencyException`. Message handlers keep the check in the load, so a missing stream is a concurrency failure there.

## Reading the Latest Version of an Aggregate

To inject the current state of an event sourced aggregate as a parameter without opting into the
write workflow, use the `[ReadAggregate]` attribute:

```cs
[WolverineGet("/orders/latest/{id}")]
public static Order GetLatest(Guid id, [ReadAggregate] Order order) => order;
```

## Natural Keys <Badge type="tip" text="7.0" />

An endpoint can load an aggregate by its natural key instead of its stream id, from the route with
`[Aggregate<TKey>("name")]`, `[WriteAggregate<TKey>("name")]` or `[ReadAggregate<TKey>("name")]`, from the query
string, or from the request body, and a write with no stream id or natural key in the request answers 400. It all works
the same way as on Marten, so see [Natural Keys](/guide/http/marten#natural-keys) on the Marten page, and
[What Each Store Supports](/guide/durability/marten/event-sourcing#what-each-store-supports) for what Fisher doesn't
do yet.

## Streaming JSON Responses <Badge type="tip" text="7.2" />

`Fisher.AspNetCore`'s `StreamOne<T>`, `StreamMany<T>` and `StreamAggregate<T>` work as Wolverine.HTTP return values
exactly as Marten's do: the stored JSON is written straight to the response, a miss is a 404, `StreamOne<T>` and
`StreamAggregate<T>` write an `ETag` and answer a matching `If-None-Match` with a 304, and each describes its own
responses in OpenAPI. Reference the `Fisher.AspNetCore` package and see
[Polecat and Fisher Streaming Responses](/guide/http/marten#polecat-and-fisher-streaming-responses) for an example and
the few differences between the three stores.

Every `Stream*` result writes its JSON with the Fisher store's serializer, which is camelCase by default, the same as
the responses Wolverine serializes. Configure the store with another casing and the streamed responses follow it, so
keep Wolverine's JSON options in step with it. Before fisher#778 (the releases after Fisher 2.1.0),
`StreamAggregate<T>` wrote with ASP.NET Core's JSON options rather than the store's. See
[JSON casing of streamed responses](/guide/http/marten#json-casing-of-streamed-responses).
