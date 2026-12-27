# Integration with Marten

New in Wolverine 1.10.0 is the `Wolverine.Http.Marten` library that adds the ability to more deeply integrate Marten
into Wolverine.HTTP by utilizing information from route arguments.

To install that library, use:

```bash
dotnet add package WolverineFx.Http.Marten
```

For read endpoints, see also [The Fastest Possible HTTP Queries with Marten](https://jasperfx.net/news/fastest-possible-http-queries-with-marten).

This recording builds HTTP endpoints with Wolverine and Marten, and continues in [part 2](https://www.youtube.com/watch?v=a2Kx9omU1JU):

@[youtube](by4mfobgZe8)

## Passing Marten Documents to Endpoint Parameters

::: tip
The `[Document]` attribute is still valid, but it's the exact same behavior as the generalized
`[Entity]` attribute that is supported by message handlers as well.
:::

::: info
Strong typed identifiers are supported for this usage as of Wolverine 5.0
:::

Consider this very common use case, you have an HTTP endpoint that needs to work on a Marten document that will
be loaded using the value of one of the route arguments as that document's identity. In a long hand way, that could
look like this:

<!-- snippet: sample_get_invoice_longhand -->
<a id='snippet-sample_get_invoice_longhand'></a>
```cs
{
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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Marten/Documents.cs#L15-L31' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_get_invoice_longhand' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Pretty straightforward, but it's a little annoying to have to scatter in all the attributes for OpenAPI and there's definitely
some repetitive code. So let's introduce the new `[Document]` parameter and look at an exact equivalent for both the
actual functionality and for the OpenAPI metadata:

<!-- snippet: sample_using_document_attribute -->
<a id='snippet-sample_using_document_attribute'></a>
```cs
[WolverineGet("/invoices/{id}")]
public static Invoice Get([Document] Invoice invoice)
{
    return invoice;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Marten/Documents.cs#L33-L40' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_document_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Notice that the `[Document]` attribute was able to use the "id" route parameter. By default, Wolverine is looking first
for a route variable named "invoiceId" (the document type name + "Id"), then falling back to looking for "id". You can
of course explicitly override the matching of route argument like so:

<!-- snippet: sample_overriding_route_argument_with_document_attribute -->
<a id='snippet-sample_overriding_route_argument_with_document_attribute'></a>
```cs
[WolverinePost("/invoices/{number}/approve")]
public static IMartenOp Approve([Document("number")] Invoice invoice)
{
    invoice.Approved = true;
    return MartenOps.Store(invoice);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Marten/Documents.cs#L52-L60' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_overriding_route_argument_with_document_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In the code above, if the `Invoice` document does not exist, the route will stop and return a status code 404 for Not Found.  

If you, for whatever reason, want your handler executed even if the document does not exist, then you can set the `DocumentAttribute.Required` property to `false`.

Use the `OnMissing` property for any other answer -- a `ProblemDetails` body, a thrown exception, or an
empty `204` with `OnMissing.EmptyContentWith204` <Badge type="tip" text="6.28" />. See
[the full `OnMissing` table](/guide/handlers/persistence#automatically-loading-entities-to-method-parameters).

:::info
Starting with Wolverine 3 `DocumentAttribute.Required = true` is the default behavior.
In previous versions the default value was `false`.
:::

However, if the document is soft-deleted your endpoint will still be executed.

If you want soft-deleted documents to be treated as `NULL` for a endpoint, you can set `MaybeSoftDeleted` to `false`.  
In combination with `Required = true` that means the endpoint will return 404 for missing and soft-deleted documents.

<!-- snippet: sample_using_document_with_maybesoftdeleted -->
<a id='snippet-sample_using_document_with_maybesoftdeleted'></a>
```cs
[WolverineGet("/invoices/soft-delete/{id}")]
public static Invoice GetSoftDeleted([Document(Required = true, MaybeSoftDeleted = false)] Invoice invoice)
{
    return invoice;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Marten/Documents.cs#L62-L68' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_document_with_maybesoftdeleted' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


## Marten Aggregate Workflow

The http endpoints can play inside the full "critter stack" combination with [Marten](https://martendb.io) with Wolverine's [specific
support for Event Sourcing and CQRS](/guide/durability/marten/event-sourcing). Originally this has been done
by just mimicking the command handler mechanism and having all the inputs come in through the request body (aggregate id, version).
Wolverine 1.10 added a more HTTP-centric approach using route arguments. 

Because folks always want to insert strong typed identifiers in every possible nook and cranny of their application code,
Wolverine 5.0 introduced support for using these custom value types as the stream and/or aggregate identity
in all usages of the aggregate handler workflow with Wolverine.HTTP.

### Using Route Arguments

::: tip
The `[Aggregate]` attribute was originally meant for the "aggregate handler workflow" where Wolverine is interacting with
Marten with the assumption that it will be appending events to Marten streams and getting you ready for versioning assertions.

If all you need is a read only copy of Marten aggregate data, the `[ReadAggregate]` is a lighter weight option. 

Also, the `[WriteAggregate]` attribute has the exact same behavior as the older `[Aggregate]`, but is available in both
message handlers and HTTP endpoints. You may want to prefer `[WriteAggregate]` just to be more clear in the code about
what's happening.
:::

To opt into the Wolverine + Marten "aggregate workflow", but use data from route arguments for the aggregate id,
use the new `[Aggregate]` attribute from Wolverine.Http.Marten on endpoint method parameters like shown below:

<!-- snippet: sample_using_aggregate_attribute_1 -->
<a id='snippet-sample_using_aggregate_attribute_1'></a>
```cs
[WolverinePost("/orders/{orderId}/ship2"), EmptyResponse]
// The OrderShipped return value is treated as an event being posted
// to a Marten even stream
// instead of as the HTTP response body because of the presence of
// the [EmptyResponse] attribute
public static OrderShipped Ship(ShipOrder2 command, [Aggregate] Order order)
{
    if (order.HasShipped)
        throw new InvalidOperationException("This has already shipped!");

    return new OrderShipped();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Marten/Orders.cs#L149-L163' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_aggregate_attribute_1' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Using this version of the "aggregate workflow", you no longer have to supply a command in the request body, so you could
have an endpoint signature like this:

<!-- snippet: sample_using_aggregate_attribute_2 -->
<a id='snippet-sample_using_aggregate_attribute_2'></a>
```cs
[WolverinePost("/orders/{orderId}/ship3"), EmptyResponse]
// The OrderShipped return value is treated as an event being posted
// to a Marten even stream
// instead of as the HTTP response body because of the presence of
// the [EmptyResponse] attribute
public static OrderShipped Ship3([Aggregate] Order order)
{
    return new OrderShipped();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Marten/Orders.cs#L165-L176' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_aggregate_attribute_2' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A couple other notes: 

* The return value handling for events follows the same rules as shown in the next section
* The endpoints will return a 404 response code if the aggregate in question does not exist
* The aggregate id can be set explicitly like `[Aggregate("number")]` to match against a route argument named "number", or by default
  the behavior will try to match first on "{camel case name of aggregate type}Id", then a route argument named "id"
* This usage will automatically apply the transactional middleware for Marten

### Using Request Body

::: tip
This usage only requires Wolverine.Marten and does not require the Wolverine.Http.Marten library because
there's nothing happening here in regards to Marten that is using AspNetCore 
:::

For some context, let's say that we have the following events and [Marten aggregate](https://martendb.io/events/projections/aggregate-projections.html#aggregate-by-stream) to model the workflow of an `Order`:

<!-- snippet: sample_order_aggregate_for_http -->
<a id='snippet-sample_order_aggregate_for_http'></a>
```cs
// OrderId refers to the identity of the Order aggregate
public record MarkItemReady(Guid OrderId, string ItemName, int Version);

public record OrderShipped;
public record OrderCreated(Item[] Items);
public record OrderReady;
public record OrderConfirmed;
public interface IShipOrder
{
    Guid OrderId { init; }
}
public record ShipOrder(Guid OrderId) : IShipOrder;
public record ShipOrder2(string Description);
public record ItemReady(string Name);

public class Item
{
    public string Name { get; set; } = null!;
    public bool Ready { get; set; }
}

public class Order
{
    // For JSON serialization
    public Order(){}
    
    public Order(OrderCreated created)
    {
        foreach (var item in created.Items) Items[item.Name] = item;
    }

    // This would be the stream id
    public Guid Id { get; set; }

    // This is important, by Marten convention this would
    // be the
    public int Version { get; set; }

    public DateTimeOffset? Shipped { get; private set; }

    public Dictionary<string, Item> Items { get; set; } = new();
    public bool HasShipped { get; set; }

    // These methods are used by Marten to update the aggregate
    // from the raw events
    public void Apply(IEvent<OrderShipped> shipped)
    {
        Shipped = shipped.Timestamp;
    }

    public void Apply(ItemReady ready)
    {
        Items[ready.Name].Ready = true;
    }

    public void Apply(OrderConfirmed confirmed)
    {
        IsConfirmed = true;
    }

    public bool IsConfirmed { get; set; }

    public bool IsReadyToShip()
    {
        return Shipped == null && Items.Values.All(x => x.Ready);
    }

    public bool IsShipped() => Shipped.HasValue;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Marten/Orders.cs#L21-L92' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_order_aggregate_for_http' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To append a single event to an event stream from an HTTP endpoint, you can use a return value like so:

<!-- snippet: sample_using_emptyresponse -->
<a id='snippet-sample_using_emptyresponse'></a>
```cs
[AggregateHandler]
[WolverinePost("/orders/ship"), EmptyResponse]
// The OrderShipped return value is treated as an event being posted
// to a Marten even stream
// instead of as the HTTP response body because of the presence of
// the [EmptyResponse] attribute
public static OrderShipped Ship(ShipOrder command, Order order)
{
    return new OrderShipped();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Marten/Orders.cs#L125-L137' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_emptyresponse' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or potentially append multiple events using the `Events` type as a return value like this sample:

<!-- snippet: sample_returning_multiple_events_from_http_endpoint -->
<a id='snippet-sample_returning_multiple_events_from_http_endpoint'></a>
```cs
[AggregateHandler]
[WolverinePost("/orders/itemready")]
public static (OrderStatus, Events) Post(MarkItemReady command, Order order)
{
    var events = new Events();

    if (order.Items.TryGetValue(command.ItemName, out var item))
    {
        item.Ready = true;

        // Mark that the this item is ready
        events += new ItemReady(command.ItemName);
    }
    else
    {
        // Some crude validation
        throw new InvalidOperationException($"Item {command.ItemName} does not exist in this order");
    }

    // If the order is ready to ship, also emit an OrderReady event
    if (order.IsReadyToShip())
    {
        events += new OrderReady();
    }

    return (new OrderStatus(order.Id, order.IsReadyToShip()), events);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Marten/Orders.cs#L239-L268' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_returning_multiple_events_from_http_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

When `Events` (or `EventsToAppend`, or a `MartenOps` side effect) is the *first* or only return value instead, there is
no response body to send, and the endpoint answers `204 No Content` without needing `[EmptyResponse]`. See
[inferred empty responses](/guide/http/endpoints#inferred-empty-responses). <Badge type="tip" text="7.2" />

### Responding with the Updated Aggregate

See the documentation from the message handlers on using [UpdatedAggregate](/guide/durability/marten/event-sourcing.html#returning-the-updated-aggregate) for more background on this topic. 

To return the updated state of a projected aggregate from Marten as the HTTP response from an endpoint using
the aggregate handler workflow, return the `UpdatedAggregate` marker type as the first "response value" of 
your HTTP endpoint like so:

<!-- snippet: sample_returning_updated_aggregate_as_response_from_http_endpoint -->
<a id='snippet-sample_returning_updated_aggregate_as_response_from_http_endpoint'></a>
```cs
[AggregateHandler]
[WolverinePost("/orders/{id}/confirm2")]
// The updated version of the Order aggregate will be returned as the response body
// from requesting this endpoint at runtime
public static (UpdatedAggregate, Events) ConfirmDifferent(ConfirmOrder command, Order order)
{
    return (
        new UpdatedAggregate(),
        [new OrderConfirmed()]
    );
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Marten/Orders.cs#L300-L313' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_returning_updated_aggregate_as_response_from_http_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If you should happen to have a message handler or HTTP endpoint signature that uses multiple event streams,
but you want the `UpdatedAggregate` to **only** apply to one of the streams, you can use the `UpdatedAggregate<T>`
to tip off Wolverine about that like in this sample:

<!-- snippet: sample_makepurchasehandler -->
<a id='snippet-sample_makepurchasehandler'></a>
```cs
public static class MakePurchaseHandler
{
    // See how we used the generic version
    // of UpdatedAggregate to tell Wolverine we 
    // want *only* the XAccount as the response
    // from this handler
    public static UpdatedAggregate<XAccount> Handle(
        MakePurchase command,

        [WriteAggregate] IEventStream<XAccount> account,

        [WriteAggregate] IEventStream<Inventory> inventory)
    {
        if (command.Number > inventory.Aggregate!.Quantity ||
            (command.Number * inventory.Aggregate.UnitPrice) > account.Aggregate!.Balance)
        {
            // Do Nothing!
            return new UpdatedAggregate<XAccount>();
        }
        
        account.AppendOne(new ItemPurchased(command.InventoryId, command.Number, inventory.Aggregate.UnitPrice));
        inventory.AppendOne(new Drawdown(command.Number));
        
        return new UpdatedAggregate<XAccount>();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/AggregateHandlerWorkflow/mixed_aggregate_handler_with_multiple_streams.cs#L90-L118' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_makepurchasehandler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: info
Wolverine can't (yet) handle a signature with multiple event streams of the same aggregate type and
`UpdatedAggregate`. 
:::

## Overriding Version Discovery <Badge type="tip" text="5.17" />

By default, Wolverine looks for a variable named `version` (from route arguments, query string, or request body) for
optimistic concurrency checks. In multi-stream scenarios, you can use the `VersionSource` property on `[Aggregate]` or
`[WriteAggregate]` to specify a different source:

```cs
// Version from route argument
[WolverinePost("/orders/{orderId}/ship/{expectedVersion}")]
[EmptyResponse]
public static OrderShipped Ship(
    ShipOrder command,
    [Aggregate(VersionSource = "expectedVersion")] Order order)
{
    return new OrderShipped();
}

// Version from request body member
public record ShipOrderWithVersion(Guid OrderId, long ExpectedVersion);

[WolverinePost("/orders/ship-versioned")]
[EmptyResponse]
public static OrderShipped Ship(
    ShipOrderWithVersion command,
    [Aggregate(VersionSource = nameof(ShipOrderWithVersion.ExpectedVersion))] Order order)
{
    return new OrderShipped();
}
```

A stream that does not exist is a missing aggregate before it is a version mismatch: whatever the expected version,
a required aggregate answers 404 (or what its `OnMissing` asks for), as RFC 9110 §13.2.1 expects of a request that would
fail without its precondition. Only an existing stream at another version, or an aggregate that isn't required, fails
with a `ConcurrencyException`. Message handlers keep the check in the load, so a missing stream is a concurrency failure there.

See [Overriding Version Discovery](/guide/durability/marten/event-sourcing.html#overriding-version-discovery) in the
aggregate handler workflow documentation for more details and multi-stream examples.

## Custom Identity Resolution <Badge type="tip" text="5.25" />

By default, the `[Aggregate]` attribute resolves the stream identity from route arguments, query string parameters,
or request body properties. Starting in 5.25, you can use additional value sources to resolve the aggregate identity from
headers, claims, or computed methods. These same properties are available on all `WolverineParameterAttribute` subclasses
(`[Aggregate]`, `[WriteAggregate]`, `[ReadAggregate]`, etc.).

### From a Request Header

Use `FromHeader` to resolve the identity from an HTTP request header:

```cs
[WolverinePost("/orders/ship")]
[EmptyResponse]
public static OrderShipped Ship(
    ShipOrder command,
    [Aggregate(FromHeader = "X-Order-Id")] Order order)
{
    return new OrderShipped();
}
```

In message handlers, `FromHeader` reads from `Envelope.Headers` instead.

### From a Claim

Use `FromClaim` to resolve the identity from the authenticated user's claims. This is only
supported in HTTP endpoints:

```cs
[WolverinePost("/profile/update")]
[EmptyResponse]
public static ProfileUpdated UpdateProfile(
    UpdateProfile command,
    [Aggregate(FromClaim = "profile-id")] UserProfile profile)
{
    return new ProfileUpdated();
}
```

### From a Static Method

Use `FromMethod` to resolve the identity from a static method on the endpoint class. The method's
parameters are resolved via method injection (services, `ClaimsPrincipal`, etc.):

```cs
public static class UpdateAccountConfigEndpoint
{
    // Wolverine discovers this method and calls it to resolve the aggregate ID
    public static Guid ResolveId(ClaimsPrincipal user)
    {
        return AccountConfig.CompositeId(user.FindFirst("tenant")?.Value);
    }

    [WolverinePost("/account/config/update")]
    [EmptyResponse]
    public static AccountConfigUpdated Handle(
        UpdateAccountConfig command,
        [Aggregate(FromMethod = "ResolveId")] AccountConfig config)
    {
        return new AccountConfigUpdated();
    }
}
```

### From a Route Argument

Use `FromRoute` as a more explicit alternative to the constructor parameter:

```cs
[WolverinePost("/orders/{orderId}/ship")]
[EmptyResponse]
public static OrderShipped Ship(
    ShipOrder command,
    [Aggregate(FromRoute = "orderId")] Order order)
{
    return new OrderShipped();
}
```

## Reading the Latest Version of an Aggregate

::: info
This is using Marten's [FetchLatest API](https://martendb.io/events/projections/read-aggregates.html#fetchlatest) and is limited to single stream
projections. 
:::

If you want to inject the current state of an event sourced aggregate as a parameter into
an HTTP endpoint method, use the `[ReadAggregate]` attribute like this:

<!-- snippet: sample_using_readaggregate_in_http -->
<a id='snippet-sample_using_readaggregate_in_http'></a>
```cs
[WolverineGet("/orders/latest/{id}")]
public static Order GetLatest(Guid id, [ReadAggregate] Order order) => order;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Marten/Orders.cs#L350-L354' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_readaggregate_in_http' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If the aggregate doesn't exist, the HTTP request will stop with a 404 status code. 
The aggregate/stream identity is found with the same rules as the `[Entity]` or `[Aggregate]` attributes:

1. You can specify a particular request body property name or route argument
2. Look for a request body property or route argument named "EntityTypeId"
3. Look for a request body property or route argument named "Id" or "id"

## Natural Keys <Badge type="tip" text="7.0" />

An HTTP endpoint can load an aggregate by its [natural key](/guide/durability/marten/event-sourcing#natural-keys)
instead of its stream id, from the route, the query string or the request body. Everything about finding the key works
just like it does for a message handler; this section covers what's different about HTTP.

### From the Route

Name the route value after the aggregate's key member, and Wolverine reads it as the natural key, with nothing at all on
the attribute:

<!-- snippet: sample_wolverine_http_read_aggregate_by_inferred_natural_key -->
<a id='snippet-sample_wolverine_http_read_aggregate_by_inferred_natural_key'></a>
```cs
// {code} is named like NkGadget's [NaturalKey] Code, so it's read as a GadgetCode and the gadget is loaded by its
// natural key. No key type or route value name needed on the attribute
[WolverineGet("/nkhttp/inferred/{code}")]
public static NkGadget GetByInferredKey([ReadAggregate] NkGadget gadget) => gadget;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests.AncillaryStore/NaturalKeyHttpReviewEndpoints.cs#L36-L41' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_http_read_aggregate_by_inferred_natural_key' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For a route value with no key type named on the attribute, Wolverine decides between the stream id and a natural key
like this:

1. If the endpoint declares the route value as a parameter of its own, the parameter's type decides: `GadgetCode code`
   is the natural key, `Guid code` is the stream id.
2. A `guid` route constraint, as in `{code:guid}`, makes it the stream id when the stream id is a `Guid`.
3. A name matching one of the aggregate's natural keys, either the key member's name (`{code}` for `Code`) or the key
   type's name (`{gadgetCode}` for `GadgetCode`), makes it that natural key.
4. Anything else, `{id}` and `{orderId}` included, is the stream id, as it always was.

You can always name the key type on the attribute instead, and that's the way to go when the route value's name
doesn't match the key:

<!-- snippet: sample_wolverine_http_write_aggregate_by_natural_key_route -->
<a id='snippet-sample_wolverine_http_write_aggregate_by_natural_key_route'></a>
```cs
// The route value is parsed into a GadgetCode and the gadget is loaded by its natural key
[WolverinePost("/nkgadgets/{code}/rename")]
[EmptyResponse]
public static NkGadgetRenamed Rename(RenameNkGadget command, [WriteAggregate<GadgetCode>("code")] NkGadget gadget)
    => new(command.Name);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests.AncillaryStore/NaturalKeyGadgetEndpoints.cs#L45-L51' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_http_write_aggregate_by_natural_key_route' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_wolverine_http_read_aggregate_by_natural_key_route -->
<a id='snippet-sample_wolverine_http_read_aggregate_by_natural_key_route'></a>
```cs
[WolverineGet("/nkgadgets/{code}")]
public static NkGadget Get([ReadAggregate<GadgetCode>("code")] NkGadget gadget) => gadget;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests.AncillaryStore/NaturalKeyGadgetEndpoints.cs#L61-L64' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_http_read_aggregate_by_natural_key_route' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`[Aggregate<TKey>]` is the generic form of the HTTP `[Aggregate]` attribute, and `NaturalKey = typeof(TKey)` works on
`[Aggregate]` too if you're writing F#:

<!-- snippet: sample_wolverine_http_aggregate_by_natural_key_type_argument -->
<a id='snippet-sample_wolverine_http_aggregate_by_natural_key_type_argument'></a>
```cs
// [Aggregate<TKey>] is [Aggregate(NaturalKey = typeof(TKey))]
[WolverinePost("/nkhttp/aggregate-generic/{code}")]
[EmptyResponse]
public static NkGadgetRenamed RenameByGenericAggregate(RenameNkGadget command,
    [Aggregate<GadgetCode>("code")] NkGadget gadget) => new(command.Name);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests.AncillaryStore/NaturalKeyHttpReviewEndpoints.cs#L15-L21' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_http_aggregate_by_natural_key_type_argument' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_wolverine_http_aggregate_with_natural_key_property -->
<a id='snippet-sample_wolverine_http_aggregate_with_natural_key_property'></a>
```cs
// NaturalKey = typeof(TKey) is the spelling to use from F#
[WolverinePost("/nkhttp/aggregate/{code}")]
[EmptyResponse]
public static NkGadgetRenamed AggregateByRoute(RenameNkGadget command,
    [Aggregate("code", NaturalKey = typeof(GadgetCode))] NkGadget gadget) => new(command.Name);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests.AncillaryStore/NaturalKeyHttpAttributeEndpoints.cs#L75-L81' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_http_aggregate_with_natural_key_property' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
A route value whose name matches none of the aggregate's keys, like `{number}` for a gadget whose key member is `Code`,
is read as the stream id, and Wolverine will happily parse it as whatever type the stream id is. A request carrying the
natural key then finds nothing, and your endpoint answers 404 for an aggregate that exists. That's legal, so Wolverine
doesn't refuse it, but it does log a warning when it generates the endpoint for an aggregate that has natural keys.
Rename the route value after the key, or name the key type on the attribute. The warning stays quiet for a route value
named like a stream id, such as `{id}` or `{orderId}`, one with a route constraint, or one the endpoint declares as a
parameter of its own.
:::

Wolverine.Http parses a route or query string value into a value type, or into a class with a static
`TryParse(string?, IFormatProvider?, out T)` method. A natural key from the route has to be one of those, like
`readonly record struct OrderNumber(string Value)`.

### From the Query String

A query string value named like the aggregate's key member is read as the natural key, even when the endpoint doesn't
declare it as a parameter. For an aggregate with a single natural key, that works with nothing on the attribute at all:

<!-- snippet: sample_wolverine_http_read_aggregate_by_inferred_natural_key_query -->
<a id='snippet-sample_wolverine_http_read_aggregate_by_inferred_natural_key_query'></a>
```cs
// No route value and no endpoint parameter: ?code= is read as NkGadget's Code natural key
[WolverineGet("/nkhttp/inferred-query")]
public static NkGadget GetByInferredQueryKey([ReadAggregate] NkGadget gadget) => gadget;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests.AncillaryStore/NaturalKeyHttpReviewEndpoints.cs#L49-L53' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_http_read_aggregate_by_inferred_natural_key_query' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With a name on the attribute, as in `[WriteAggregate("code")]`, the query value of that name is the key when it isn't a
route value or a parameter of the endpoint and it's named like the key member or the key type. When the endpoint does
declare the value as a parameter typed as the key, that works too, and naming the key type on the attribute is still
optional:

<!-- snippet: sample_wolverine_http_read_aggregate_by_natural_key_query -->
<a id='snippet-sample_wolverine_http_read_aggregate_by_natural_key_query'></a>
```cs
// A query string value is only seen through a parameter of the endpoint
[WolverineGet("/nkhttp/read-aggregate-by-query")]
public static NkGadget ReadAggregateByQuery(GadgetCode code, [ReadAggregate<GadgetCode>("code")] NkGadget gadget)
    => gadget;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests.AncillaryStore/NaturalKeyHttpAttributeEndpoints.cs#L61-L66' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_http_read_aggregate_by_natural_key_query' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### From the Request Body

A natural key in the request body is found just like a member of a message, and that works for the decider workflow,
too:

<!-- snippet: sample_wolverine_http_aggregate_handler_by_natural_key -->
<a id='snippet-sample_wolverine_http_aggregate_handler_by_natural_key'></a>
```cs
// The request body has no stream id, so the gadget is loaded by the GadgetCode in it
[WolverinePost("/nkhttp/decider")]
[EmptyResponse]
[AggregateHandler]
public static NkGadgetRenamed RenameByDecider(RenameNkGadgetByCode command, NkGadget gadget)
    => new(command.Name);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests.AncillaryStore/NaturalKeyHttpReviewEndpoints.cs#L85-L92' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_http_aggregate_handler_by_natural_key' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Status Codes

| | Status |
|---|---|
| A write whose stream id or natural key is missing from the request | 400, with a `ProblemDetails` |
| A read whose natural key is missing from the request | 404 |
| A key that no stream has, on a required load | 404 |
| A stale version, or a stream locked by an exclusive load | 409, with `MapConcurrencyFailuresToConflict()` |
| A second stream claiming a natural key another stream already has (`DuplicateNaturalKeyException`) | 409, with `MapConcurrencyFailuresToConflict()` |

"Missing" means a null value, an empty string, an empty `Guid`, or a strong typed identifier or natural key wrapping one
of those, which is what a missing query string value binds to. The 400 is new in 7.0, and it applies to stream ids as
well as natural keys: a write with no identity used to fail inside the load and answer 500.

## Reading a Stream Without Folding It <Badge type="tip" text="6.30" />

`[ReadAggregate]` gives you the *folded* aggregate. When an endpoint's whole job is to serve the history -- 
a timeline view, an audit trail -- folding has already thrown away what it needs. `[StreamState]` and
`[StreamEvents]` are the raw reads for those endpoints:

<!-- snippet: sample_using_streamstate_and_streamevents_in_http -->
<a id='snippet-sample_using_streamstate_and_streamevents_in_http'></a>
```cs
// GH-3627. Timeline/audit shaped reads: the handler serves the event history itself, which
// [ReadAggregate] cannot express because folding has already collapsed what it needs. Both fetches
// batch into one round trip alongside any other batchable load on the same handler.
[WolverineGet("/orders/{id}/timeline")]
public static OrderTimeline GetTimeline(
    Guid id,
    [MartenStreamState] StreamState state,
    [MartenStreamEvents] IReadOnlyList<IEvent> events)
{
    return new OrderTimeline(state.Version, events.Select(x => x.EventTypeName).ToArray());
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Marten/Orders.cs#L327-L341' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_streamstate_and_streamevents_in_http' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`[StreamState]` follows the same not-found rules as `[ReadAggregate]`: a non-nullable `StreamState`
parameter stops the request with a 404, and `StreamState?` leaves absence to the endpoint.

The identity rules are **not** quite the same, though, and it is worth reading the
[full treatment in the persistence helpers guide](/guide/handlers/persistence.html#raw-stream-reads)
before you use them. `[ReadAggregate] Order order` can find a route argument named `OrderId` because the
parameter type names your aggregate; the parameter type here is `StreamState`, so only a route argument or
body property named `Id` resolves without help. Name it explicitly for anything else -- 
`[StreamState("orderId")]`.

The `[MartenStreamState]` and `[MartenStreamEvents]` spellings used above name Marten directly, in the
same way `[ReadAggregate]` does. The store-agnostic `[StreamState]` and `[StreamEvents]` work identically
in any host that registered an event store integration with `IntegrateWithWolverine()`, and are the better
default in new code.

### Compiled Query Resource Writer Policy

Marten integration comes with an `IResourceWriterPolicy` policy that handles compiled queries as return types. 
Register it in `WolverineHttpOptions` like this:

<!-- snippet: sample_user_marten_compiled_query_policy -->
<a id='snippet-sample_user_marten_compiled_query_policy'></a>
```cs
opts.UseMartenCompiledQueryResultPolicy();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Program.cs#L353-L356' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_user_marten_compiled_query_policy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If you now return a compiled query from an Endpoint the result will get directly streamed to the client as JSON. Short circuiting JSON deserialization.
<!-- snippet: sample_compiled_query_return_endpoint -->
<a id='snippet-sample_compiled_query_return_endpoint'></a>
```cs
[WolverineGet("/invoices/approved")]
public static ApprovedInvoicedCompiledQuery GetApproved()
{
    return new ApprovedInvoicedCompiledQuery();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Marten/Documents.cs#L70-L76' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_compiled_query_return_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_compiled_query_return_query -->
<a id='snippet-sample_compiled_query_return_query'></a>
```cs
public class ApprovedInvoicedCompiledQuery : ICompiledListQuery<Invoice>
{
    public Expression<Func<IMartenQueryable<Invoice>, IEnumerable<Invoice>>> QueryIs()
    {
        return q => q.Where(x => x.Approved);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Marten/Documents.cs#L117-L126' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_compiled_query_return_query' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Streaming JSON Responses <Badge type="tip" text="5.32" />

[`Marten.AspNetCore`](https://martendb.io/documents/aspnetcore.html) ships three
typed return values -- `StreamOne<T>`, `StreamMany<T>`, and `StreamAggregate<T>` -- 
that write Marten's raw JSON directly to the HTTP response. The JSON never
round-trips through a .NET object and the framework's serializer, so there's no
deserialize/serialize overhead.

Each type also supplies correct OpenAPI metadata (`Produces<T>`, `Produces(404)`
where appropriate) via `IEndpointMetadataProvider`, so Swashbuckle, NSwag, and
Minimal-API's built-in OpenAPI generator all see the right response shape.

The types implement `IResult`, so Wolverine.Http dispatches them through its
existing `ResultWriterPolicy` -- **no extra Wolverine-specific configuration is
needed**. Just `using Marten.AspNetCore;` in your endpoint file and return one.

### When to use which

| Type                   | Source                                           | Shape returned | 404? |
| ---------------------- | ------------------------------------------------ | -------------- | ---- |
| `StreamOne<T>`         | `IQueryable<T>` -- regular Marten document query  | Single `T`     | yes  |
| `StreamMany<T>`        | `IQueryable<T>` -- regular Marten document query  | JSON array `T[]` | no (empty array = 200) |
| `StreamAggregate<T>`   | `IDocumentSession` + stream id -- event-sourced   | Single `T`     | yes  |
| `StreamPaged<T>`       | `IQueryable<T>` + page number/size                | Paged envelope | no   |
| `StreamPagedByCursor<T>` | `IQueryable<T>` + cursor/page size              | Cursor envelope | no   |

**Key difference -- `StreamOne<T>` vs `StreamAggregate<T>`**:

- **`StreamOne<T>`** is for regular Marten documents -- plain objects persisted via
  `session.Store()` and queried with `session.Query<T>()`. The query hits the
  document table directly.
- **`StreamAggregate<T>`** is for event-sourced aggregates. Marten rebuilds the
  latest aggregate state by folding events from the event store (or reads a
  projected snapshot if you have one configured). Use this when `T` is an
  event-sourced aggregate, not a stored document.

### `StreamOne<T>` -- single document with 404 on miss

```csharp
using Marten.AspNetCore;

[WolverineGet("/invoices/{id}")]
public static StreamOne<Invoice> Get(Guid id, IQuerySession session)
    => new(session.Query<Invoice>().Where(x => x.Id == id));
```

Returns `200 application/json` with the JSON body on a hit, `404` on a miss.
`Content-Length` and `Content-Type` are set automatically.

### `StreamMany<T>` -- JSON array

```csharp
[WolverineGet("/invoices/approved")]
public static StreamMany<Invoice> Approved(IQuerySession session)
    => new(session.Query<Invoice>().Where(x => x.Approved));
```

Returns `200 application/json` with a JSON array body. An empty result set
returns `[]`, not `404`.

### `StreamAggregate<T>` -- event-sourced aggregate (latest)

```csharp
[WolverineGet("/orders/{id}")]
public static StreamAggregate<Order> Get(Guid id, IDocumentSession session)
    => new(session, id);
```

Returns `200 application/json` with the JSON of the latest projected aggregate
state, or `404` if no stream exists for the supplied id. The constructor also
accepts `string` ids for stores configured with string-keyed streams.

### Customizing status code and content type

All three types expose init-only properties for overriding defaults:

```csharp
[WolverinePost("/invoices")]
public static StreamOne<Invoice> Create(CreateInvoice cmd, IQuerySession session)
    => new(session.Query<Invoice>().Where(x => x.Id == cmd.InvoiceId))
    {
        OnFoundStatus = StatusCodes.Status201Created,
        ContentType = "application/vnd.myapi.invoice+json"
    };
```

### JSON casing of streamed responses <Badge type="tip" text="7.2" />

The `Stream*` results write the JSON the **store** serializes, not the JSON Wolverine serializes. Marten's serializer
keeps .NET property names by default, so a streamed document or aggregate is PascalCase, while every response
Wolverine.HTTP serializes itself (a returned `T`, `CreationResponse`, `ProblemDetails`, ...) uses ASP.NET Core's JSON
options, which are camelCase by default. A client of an application that mixes the two sees both:

```json
// GET /api/rooms/265, a StreamAggregate<Room> on Marten's default serializer
{ "Id": "0b0c...", "RoomNumber": 265, "Capacity": 2 }

// POST /api/rooms, a CreationResponse Wolverine serializes
{ "url": "/api/rooms/265" }
```

Pick one casing for the whole API up front, and make the two serializers agree. Either make Marten write camelCase:

```csharp
using Weasel.Core;

builder.Services.AddMarten(opts =>
{
    opts.Connection(connectionString);

    // Store (and therefore stream) documents and aggregates in camelCase, as Wolverine writes its responses
    opts.UseSystemTextJsonForSerialization(casing: Casing.CamelCase);
});
```

or make Wolverine write what Marten stores, through the JSON options Wolverine.HTTP reads (see
[Configuring System.Text.Json](/guide/http/json#configuring-system-text-json)):

```csharp
builder.Services.ConfigureSystemTextJsonForWolverineOrMinimalApi(o =>
{
    // null keeps .NET property names, the casing Marten's default serializer stores
    o.SerializerOptions.PropertyNamingPolicy = null;
});
```

Changing Marten's casing changes the JSON it **stores**, not only what it streams, and its LINQ queries find members by
their stored names. Decide it before the database holds documents; on an existing store, rewrite the documents and
rebuild the projections after the change. Changing Wolverine's options only changes responses, and request bodies keep
binding either way, since ASP.NET Core reads property names case-insensitively by default.

Polecat and Fisher stream with their store's serializer too, and both are camelCase by default, so their streamed
responses already match Wolverine's. Configure the store with another casing and the streamed responses follow it.
Before polecat#1238 and fisher#778 (the releases after Polecat 6.2.0 and Fisher 2.1.0), Polecat's `StreamMany<T>` and
`StreamAggregate<T>` wrote PascalCase whatever the store was configured with, and Fisher's `StreamAggregate<T>` used
ASP.NET Core's options rather than the store's.

`wolverine scaffold` writes a query of an aggregate or single-stream view as a `StreamAggregate<T>` GET, and says so in a
`stream-response-casing` notice that points here. It changes no configuration.

### When to prefer streaming over returning `T`

Reach for these types when:

- The response is large (big documents, long arrays) -- avoids allocating the
  deserialized graph and re-serializing it
- You need fine-grained control over status code and content type without
  wrapping in `IResult`
- You want a concise, typed endpoint signature that still produces accurate
  OpenAPI metadata

For small responses where the query result is already going to be materialized
(to make a decision, for example), a plain `T` return is fine.

## Paged Streaming Responses <Badge type="tip" text="9.18" />

`Marten.AspNetCore` 9.18 adds two more `IResult` types built on the same
streaming infrastructure, for paginated queries: `StreamPaged<T>` and
`StreamPagedByCursor<T>`. Like `StreamOne<T>`, `StreamMany<T>`, and
`StreamAggregate<T>`, both types just work with Wolverine.HTTP -- they
implement `IResult` and `IEndpointMetadataProvider`, so no Wolverine-specific
code is required.

### `StreamPaged<T>` -- offset paging

```csharp
[WolverineGet("/invoices/paged")]
public static StreamPaged<Invoice> GetPaged(int pageNumber, int pageSize, IQuerySession session)
    => new(session.Query<Invoice>().OrderBy(x => x.Id), pageNumber, pageSize);
```

Returns `200 application/json` with a paged envelope shaped like:

```json
{
    "pageNumber": 1,
    "pageSize": 20,
    "totalItemCount": 42,
    "items": [ /* Invoice[] */ ]
}
```

Use this for classic "page 1 of N" UIs where you need a total count and
random access to any page number.

### `StreamPagedByCursor<T>` -- keyset (cursor) paging

```csharp
[WolverineGet("/invoices/by-cursor")]
public static StreamPagedByCursor<Invoice> GetByCursor(string? cursor, int pageSize, IQuerySession session)
    => new(session.Query<Invoice>().OrderBy(x => x.Id), cursor, pageSize);
```

Returns `200 application/json` with the requested page of items plus a
`nextCursor` value the client passes back on the next request to continue
from where it left off:

```json
{
    "items": [ /* Invoice[] */ ],
    "nextCursor": "..."
}
```

Keyset pagination scales better than offset paging for large or
frequently-changing result sets, because it doesn't need to compute a total
count or skip over previously-seen rows on every request.

## ETag Support for `StreamOne<T>` and `StreamAggregate<T>` <Badge type="tip" text="9.18" />

`StreamOne<T>` and `StreamAggregate<T>` compute and emit an `ETag` response
header by default. If the client sends a matching `If-None-Match` request
header, Marten short-circuits the response with `304 Not Modified` instead of
re-serializing and sending the body -- useful for caching individual
documents or aggregates behind a CDN or browser cache.

Set `EmitETag = false` to opt out if you don't want this behavior for a
particular endpoint:

```csharp
[WolverineGet("/invoices/{id}")]
public static StreamOne<Invoice> Get(Guid id, IQuerySession session)
    => new(session.Query<Invoice>().Where(x => x.Id == id)) { EmitETag = false };
```

## Polecat and Fisher Streaming Responses <Badge type="tip" text="7.2" />

`Polecat.AspNetCore` and `Fisher.AspNetCore` ship the same result types under the same names, so the endpoints above
look the same against all three stores. Only the `using`, the session type and the package change:

| Store   | Package              | Namespace            |
|---------|----------------------|----------------------|
| Marten  | `Marten.AspNetCore`  | `Marten.AspNetCore`  |
| Polecat | `Polecat.AspNetCore` | `Polecat.AspNetCore` |
| Fisher  | `Fisher.AspNetCore`  | `Fisher.AspNetCore`  |

```csharp
using Polecat;              // or Fisher
using Polecat.AspNetCore;   // or Fisher.AspNetCore

public static class InvoiceEndpoints
{
    // One document, 404 on a miss, with an ETag and a 304 for a matching If-None-Match
    [WolverineGet("/invoices/{id}")]
    public static StreamOne<Invoice> Get(Guid id, IQuerySession session)
        => new(session.Query<Invoice>().Where(x => x.Id == id));

    // A JSON array, never a 404
    [WolverineGet("/invoices/approved")]
    public static StreamMany<Invoice> Approved(IQuerySession session)
        => new(session.Query<Invoice>().Where(x => x.Approved));

    // The latest state of an event sourced aggregate, 404 for an unknown stream,
    // with the stream version as its ETag
    [WolverineGet("/orders/{id}")]
    public static StreamAggregate<Order> GetOrder(Guid id, IQuerySession session)
        => new(session, id);
}
```

Wolverine.HTTP needs nothing extra for any of them: they are `IResult` values that describe their own `200`, `304` and
`404` responses through `IEndpointMetadataProvider`, and `[ConditionalRequest]` leaves their ETags to them (see
[Conditional Requests](/guide/http/conditional-requests#streaming-results-answer-for-themselves)). `StreamOne<T>`,
`StreamMany<T>` and `StreamAggregate<T>` behave the same on all three stores, with these differences:

* **`StreamAggregate<T>` takes the store's session.** Marten's takes an `IDocumentSession`, Polecat's and Fisher's an
  `IQuerySession`, which an `IDocumentSession` converts to, so Marten's call shape compiles on all three. Since
  Polecat 6.2 none of them requires a parameterless constructor (`where T : class`).
* **Fisher's `StreamOne<T>` reads its ETag from the document's version.** A document type has one with
  `UseOptimisticConcurrency()` (or `[UseOptimisticConcurrency]`, or `IVersioned`) or numeric revisions. Since Fisher 2.1
  any other type is served without an ETag, as with `EmitETag = false`; Fisher 2.0 failed the request.
* **Paging writes the same envelope everywhere.** Since Fisher 2.1 its `StreamPaged<T>` writes Marten's
  `PagedResult<T>` envelope rather than a plain array, and still sends the total in an `x-total-count` header; its
  `StreamPagedByCursor<T>` also sends the next cursor in `x-next-cursor`. Since Polecat 6.2 and Fisher 2.1 every
  `StreamPaged<T>` and `StreamPagedByCursor<T>` describes its `200` as `PagedResult<T>` or `CursorPagedResult<T>`, so an
  OpenAPI client sees the page's shape.
