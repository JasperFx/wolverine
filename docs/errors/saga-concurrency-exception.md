# SagaConcurrencyException

`Wolverine.SagaConcurrencyException` in the `WolverineFx` package.

An optimistic concurrency check on a saga failed. Wolverine loaded the saga, your handler changed it, and by the time Wolverine saved it another message had already saved a newer version, so the save was refused. Without the check, one of the two updates would be silently lost. It is most common when several messages for the same saga arrive at once, as in scatter-gather.

It is thrown by the lightweight saga tables (PostgreSQL, SQL Server, MySQL, Oracle and SQLite), EF Core (when the saga's `Version` is mapped as a concurrency token), CosmosDB, Redis, Azure Blob Storage and Amazon S3 saga storage, by event-sourced sagas, and when a saga is completed from outside its handlers while a handler changes it. When the store reported its own concurrency failure, that failure is the inner exception. It derives from `JasperFx.ConcurrencyException`, which is what Marten, Polecat and Fisher throw for the same conflict, so one error policy covers every store. On a transactional Wolverine.HTTP endpoint it answers 409 with `ProblemDetails` by default in 7.0.

## What to do

A conflict is usually worth retrying. Each retry reloads the saga and runs the handler again against the newer state:

```cs
public static void Configure(HandlerChain chain)
{
    chain.OnException<ConcurrencyException>()
        .RetryWithCooldown(100.Milliseconds(), 250.Milliseconds());
}
```

Or for the whole application:

```cs
opts.OnException<ConcurrencyException>()
    .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds());
```

If conflicts are frequent, retries get expensive. Process messages for the same saga one at a time instead, with partitioned sequential messaging:

```cs
opts.MessagePartitioning.UseInferredMessageGrouping();
```

With that on, Wolverine uses the saga identity of each message as its group id.

## Related

- [Saga concurrency](/guide/durability/sagas)
- [Partitioned sequential messaging](/guide/messaging/partitioning)
- [ConcurrencyException](https://shared-libs.jasperfx.net/errors/concurrency-exception)

<AiSkillCallout covers="Wolverine.SagaConcurrencyException" />
