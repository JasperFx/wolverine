# LightweightSagaStorageException

`Wolverine.Persistence.Sagas.LightweightSagaStorageException` in the `WolverineFx` package.

The lightweight saga storage was asked to save a saga that has no id: "You must define the saga id when using the lightweight saga storage". The lightweight storage keeps each saga as a JSON row keyed by its id, in a table per saga type in the PostgreSQL, SQL Server, MySQL, Oracle or SQLite message store, so a saga without one can't be stored. It is an `ArgumentOutOfRangeException`, as this error always was, so code that caught that type still catches it.

The usual causes:

- **A `Start()` or `StartAsync()` method returned a new saga without setting its id.** Wolverine doesn't invent an id for a new saga: the code that creates it sets it, usually from the starting message.
- **The id was the default value of its type**, such as `Guid.Empty`, `0` or an empty string, because the message that started the saga carried no id.

## What to do

Set the id on the new saga before you return it, from the message that starts it:

```cs
public static Order Start(StartOrder command) => new() { Id = command.OrderId };
```

If the starting message has no natural id, generate one in the start method, such as `Guid.NewGuid()`, and put it on any messages you send in the same step that the saga has to recognise later.

## Related

- [Starting a Saga](/guide/durability/sagas#starting-a-saga)
- [Lightweight Saga Storage](/guide/durability/sagas#lightweight-saga-storage)
- [IndeterminateSagaStateIdException](./indeterminate-saga-state-id-exception)

<AiSkillCallout covers="Wolverine.Persistence.Sagas.LightweightSagaStorageException" />
