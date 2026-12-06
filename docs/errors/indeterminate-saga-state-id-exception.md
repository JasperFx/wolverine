# IndeterminateSagaStateIdException

`Wolverine.Persistence.Sagas.IndeterminateSagaStateIdException` in the `WolverineFx` package.

A message reached a saga with no saga id, so Wolverine could not tell which saga it belongs to. It looks in two places: a member of the message, and the envelope's `SagaId` header. Both were missing, empty or the default value. The message names the message type, the saga type and the member Wolverine read.

The usual causes:

- **The id on the message was never set.** For example, a command built with `Guid.Empty` or a null string id.
- **The message has no saga identity member.** Wolverine looks for a member marked `[SagaIdentity]`, then one named `SagaId`, `{SagaType}Id` or `Id`. With none of those, only the header can supply the id.
- **The message was sent from outside the saga**, so the `SagaId` header that Wolverine adds to messages cascaded from a saga was never there.

## What to do

- Set the saga id on the message. If the member has another name, mark it:

```cs
public record ShipOrder([property: SagaIdentity] Guid OrderNumber);
```

- Or name the member on the handler parameter with `[SagaIdentityFrom(nameof(ShipOrder.OrderNumber))]`.
- When sending from outside a saga, make sure the id travels with the message, on the message itself or in the `SagaId` header (`DeliveryOptions.SagaId`).
- If some messages legitimately arrive with no saga id, handle them with a static `IdNotProvided` method on the saga for that message type:

```cs
public static UnmatchedNudge IdNotProvided(SagaNudge nudge) => new(nudge.Note);
```

## Related

- [Saga message identity](/guide/durability/sagas)
- [UnknownSagaException](./unknown-saga-exception)

<AiSkillCallout covers="Wolverine.Persistence.Sagas.IndeterminateSagaStateIdException" />
