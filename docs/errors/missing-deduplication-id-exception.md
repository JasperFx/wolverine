# MissingDeduplicationIdException

`Wolverine.Persistence.MissingDeduplicationIdException` in the `WolverineFx` package.

A handler marked `[Deduplicated]` requires a logical deduplication id, and the incoming message did not carry one. (A deduplicated HTTP endpoint answers an unkeyed request with a 400 instead.) `Required` defaults to `true`, so the message is not handled. It goes through your error handling like any other failure, which usually means the dead letter queue. Unlike a duplicate, which is discarded quietly because the work is already done, a missing id means the work was never done, so Wolverine fails loudly.

The usual causes:

- **The publisher did not set `DeliveryOptions.DeduplicationId`**, and the message type declares no deduplication identity of its own.
- **The message came from a producer that is not Wolverine** and does not write the `deduplication-id` header.
- **The id is read from the wrong place.** By default a message handler reads `Envelope.DeduplicationId`, not a member of the message.

## What to do

- Have the caller supply the id when it publishes:

```cs
await bus.PublishAsync(new RebuildProjection(name, occurrence), new DeliveryOptions
{
    DeduplicationId = $"{name}|{occurrence:O}"
});
```

- Or read the id from the message itself, so publishers need no `DeliveryOptions`:

```cs
[Deduplicated(ValueSource.InputMember, nameof(CreateOrder.Sku))]
public static void Handle(CreateOrder command) { }
```

- Or, if a mixed stream of keyed and unkeyed messages is expected, let unkeyed messages through unchecked:

```cs
[Deduplicated(Required = false)]
public static void Handle(CreateOrder command) { }
```

## Related

- [Logical message deduplication](/guide/durability/idempotency)
- [HTTP deduplication](/guide/http/deduplication)

<AiSkillCallout covers="Wolverine.Persistence.MissingDeduplicationIdException" />
