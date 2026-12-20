# InvalidSagaException

`Wolverine.Persistence.Sagas.InvalidSagaException` in the `WolverineFx` package.

Wolverine found a saga type or saga handler it cannot run, and refused it while building the handlers at startup. The message says which saga and which rule. The most common causes:

- **No saga persistence is configured.** The message starts with "No known Saga persistence provider 'knows' how to insert an entity of type ...". A handler returns a new saga, and nothing registered in the application can store that saga type.
- **A static method on an existing saga.** `Handle` and the other methods for an existing saga must be instance methods. Only `Start`, `NotFound` and `IdNotProvided` may be static, and `IdNotProvided` must be.
- **The saga declares its own `Version`**, which hides `Saga.Version`, the revision Wolverine uses for optimistic concurrency.
- **A saga both handles a message and declares `Compensate` methods for it.**
- **`[RetainWhenCompleted]` on a saga whose storage cannot retain completed sagas.**
- **An event-sourced saga on storage that is not an event store**, or one whose methods return the saga itself.
- **An EF Core saga in [parent/child links](/guide/durability/saga-children) without `MapSagaLinks()`** <Badge type="tip" text="7.3" />. The saga starts child sagas, is started as one, or both, and its entity mapping leaves `Saga.SagaLinks` unmapped, so the links would be lost every time it is saved.

## What to do

For missing persistence, register a store that supports sagas, for example:

```cs
// Lightweight saga tables in the message store
opts.PersistMessagesWithPostgresql(connectionString);

// Or Marten, Polecat or Fisher documents
builder.Services.AddMarten(connectionString).IntegrateWithWolverine();
```

An EF Core `DbContext` with a `DbSet<TSaga>` and `UseEntityFrameworkCoreTransactions()`, or RavenDB, CosmosDB or Redis persistence, works too.

For an EF Core saga in parent/child links, call `MapSagaLinks()` on its entity in `OnModelCreating()` and add a migration:

```cs
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.Entity<OrderFulfillment>(map =>
    {
        map.HasKey(x => x.Id);
        map.MapSagaLinks();
    });
}
```

For the other rules, follow the message: make the method an instance method, remove the saga's own `Version` property, choose `Handle` or `Compensate`, or move the saga to storage that supports what you asked for.

## Related

- [Sagas](/guide/durability/sagas)
- [Event-sourced sagas](/guide/durability/event-sourced-sagas)

<AiSkillCallout covers="Wolverine.Persistence.Sagas.InvalidSagaException" />
