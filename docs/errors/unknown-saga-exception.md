# UnknownSagaException

`Wolverine.Persistence.Sagas.UnknownSagaException` in the `WolverineFx` package.

A message arrived for an existing saga, and no saga with that id is in storage. The message names the saga type and the id. A message that starts the saga never throws this, and a `TimeoutMessage` for a missing saga is dropped quietly instead.

The usual causes:

- **The saga already completed** and was deleted, and a late message arrived for it. A completed saga that is kept around counts as missing too.
- **The message arrived before the saga existed.** A new saga is not in storage until the message that starts it succeeds.
- **The id on the message is wrong**, or belongs to another tenant.

## What to do

If a missing saga is a real bug, keep the exception and fix the id or the message ordering. Otherwise, choose what happens:

- Add a `NotFound` method for that message type to the saga. It can be empty, and it always wins:

```cs
public static void NotFound(CompleteOrder complete, ILogger<Order> logger)
{
    logger.LogInformation("Tried to complete order {Id}, but it cannot be found", complete.Id);
}
```

- Or drop late messages, logged at `Information`. In order of precedence:
  - `[DiscardIfSagaMissing]` on the message type, or on the saga's handler method for that message
  - `[SagaMissing(SagaMissingBehavior.Discard)]` on the saga type, for every message it handles
  - `opts.Policies.WhenSagaIsMissing(SagaMissingBehavior.Discard)` for the whole application

## Related

- [When sagas are not found](/guide/durability/sagas)
- [IndeterminateSagaStateIdException](./indeterminate-saga-state-id-exception)

<AiSkillCallout covers="Wolverine.Persistence.Sagas.UnknownSagaException" />
