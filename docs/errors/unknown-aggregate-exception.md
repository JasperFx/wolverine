# UnknownAggregateException

`Wolverine.Marten.UnknownAggregateException` in the `WolverineFx.Marten` package, with identical copies `Wolverine.Polecat.UnknownAggregateException` in `WolverineFx.Polecat` and `Wolverine.Fisher.UnknownAggregateException` in `WolverineFx.Fisher`.

The aggregate handler workflow could not find the aggregate a message handler needed: its event stream does not exist or has no events. The message names the aggregate type and the id it looked for.

Where the handler method lives decides whether you see this. On an ordinary handler class, a missing required aggregate stops the handler before it runs: a message handler logs it and discards the message, and an HTTP endpoint answers 404. When the handler method is on the aggregate type itself, there is no object to call the method on, so Wolverine throws this exception instead. From there it is an ordinary handler failure: your error policies apply, and with no matching policy the message goes to the dead letter queue. With `IMessageBus.InvokeAsync()` it comes straight back to the caller.

The usual causes:

- **The id on the command is wrong**, or names a stream that was never started.
- **The command arrived before the event that starts the stream** was committed.
- **The stream was deleted**, or the aggregate's projection produced nothing from its events.

## What to do

- If a missing stream is a bug, keep the exception and fix the id or the ordering. Add an error policy if a retry can help, for example when the starting event is still in flight.
- If a missing stream is a legitimate outcome, decide what it means in your own code. Move the handler off the aggregate onto a separate handler class, then make the aggregate parameter nullable or set `Required = false`:

```cs
public static class ShipOrderHandler
{
    public static IEnumerable<object> Handle(ShipOrder command,
        [WriteAggregate(Required = false)] Order? order)
    {
        if (order == null) yield break;

        // ... decide and return events ...
    }
}
```

The same `Required`, `OnMissing` and `MissingMessage` properties exist on `[ReadAggregate]` and `[Aggregate]`.

## Related

- [Aggregate handlers and event sourcing with Marten](/guide/durability/marten/event-sourcing)
- [Aggregate handlers with Polecat](/guide/durability/polecat/event-sourcing)
- [Fisher](/guide/durability/fisher/)
- [RequiredDataMissingException](./required-data-missing-exception)

<AiSkillCallout covers="Wolverine.Marten.UnknownAggregateException,Wolverine.Polecat.UnknownAggregateException,Wolverine.Fisher.UnknownAggregateException" />
