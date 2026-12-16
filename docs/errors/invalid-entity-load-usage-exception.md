# InvalidEntityLoadUsageException

`Wolverine.Persistence.InvalidEntityLoadUsageException` in the `WolverineFx` package.

A parameter marked with one of Wolverine's loading attributes, such as `[Entity]`, `[Document]`, `[ReadAggregate]`, `[ReadModel]`, `[StreamState]` or `[StreamEvents]`, needs an identity value to load by, and Wolverine could not find one. It is thrown while the handler or endpoint code is generated, which is at startup in most applications, not at the first message.

The message says what Wolverine looked for:

- **When the attribute names no value**, Wolverine looks for a value named `{EntityType}Id` or `Id`, for example `OrderId` or `Id` for an `Order` parameter, of the entity's identity type. Depending on the attribute's `ValueSource`, it looks in the route values, the query string, and the members of the message or request body. The message lists the names, the type and the places.
- **When the attribute names a value**, no value of that name exists in the named source. A typo or a renamed property is the usual cause.
- **When the aggregate has natural keys**, the message also says which keys Wolverine tried.
- **When the message or request body has a member of that name with another type** <Badge type="tip" text="7.2" />, the message names the member, its type and the identity type. A strong-typed id that wraps the identity type, such as a `BookingId` wrapping the `Guid` a `Folio` is keyed by, is unwrapped for you and never gets here. One that wraps another type, a nullable one, or a primitive against a strong-typed identity does. Make the types agree, or load the entity in a `Load` or `Before` method. See [a strong-typed id on the message](/guide/handlers/persistence#a-strong-typed-id-on-the-message).

## What to do

Name the value in the attribute:

```cs
public static void Handle(ShipOrder command, [Entity("OrderNumber")] Order order)
{
    // ...
}
```

Or say where the value comes from with `FromRoute`, `FromHeader` or `FromClaim`:

```cs
[WolverineGet("/orders/{number}")]
public static Order Get([Entity(FromRoute = "number")] Order order) => order;
```

Or rename the member, route value or query string parameter to one of the names Wolverine looked for.

With `[StreamState]` and `[StreamEvents]` the parameter type is the store's own type, not your aggregate, so the convention cannot infer a name like `OrderId`. Name the member, as in `[StreamState("OrderId")]`, unless it is literally `Id`.

## Related

- [Persistence helpers](/guide/handlers/persistence)
- [RequiredDataMissingException](./required-data-missing-exception)

<AiSkillCallout covers="Wolverine.Persistence.InvalidEntityLoadUsageException" />
