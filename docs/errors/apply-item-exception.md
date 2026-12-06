# ApplyItemException

`Wolverine.ApplyItemException` in the `WolverineFx` package.

This is not a configuration error. A batch message handler throws `ApplyItemException` on purpose to tell Wolverine which items in the batch are poison. Wolverine dead-letters only those items and handles the rest the way you chose, instead of dead-lettering the whole batch. Throwing it is the opt-in; there is nothing to configure.

If you see it in a log, a batch handler isolated one or more bad items. The message says how many and what happened to the survivors, for example `Isolating 1 poison item(s) from the batch (surviving items: Replay).`

## What to do

Construct it with one of the static factories, and pass the actual objects your handler was given. Items are matched back to their messages by reference:

```cs
public static void Handle(Order[] orders)
{
    foreach (var order in orders)
    {
        if (!IsValid(order))
        {
            // Dead-letter this order, re-run the batch handler over the rest
            throw ApplyItemException.DeadLetterAndReplayOthers(order);
        }

        // ... process the order ...
    }
}
```

- `DeadLetterAndReplayOthers(...)` dead-letters the poison items and re-runs the handler over the remaining items. Use it when nothing was committed yet.
- `DeadLetterAndAckOthers(...)` dead-letters the poison items and acknowledges every other item as is. Use it when the handler already committed the good items.
- `DeadLetter(poison, ackItems)` dead-letters the poison items, acknowledges the items you committed, and replays the rest.

Passing no poison items, or a null item, throws an `ArgumentException`. If your handler cannot tell which item failed, use the `IsolateBatchMembers()` error policy instead.

## Related

- [Batching messages](/guide/handlers/batching)

<AiSkillCallout covers="Wolverine.ApplyItemException" />
