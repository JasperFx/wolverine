# RequiredDataMissingException

`Wolverine.Persistence.RequiredDataMissingException` in the `WolverineFx` package.

Data a handler or HTTP endpoint declared it needs was missing, and the declaration asked Wolverine to throw rather than stop quietly. The message is the attribute's `MissingMessage`, or a stock message that names the type and the identity. It is thrown in two situations:

- **A loading attribute set to `OnMissing.ThrowException`.** `[Entity]`, `[Document]`, the aggregate attributes and the other attributes that load data stop the handler without an exception by default. They throw only when `OnMissing` is `ThrowException`, on the attribute or through `opts.EntityDefaults.OnMissing`.
- **A `[DocumentExists<T>]` or `[DocumentDoesNotExist<T>]` check failed.** The first throws when the document is not there, the second when it already is.

The usual cause is a wrong or stale id on the message or request, or a message that arrived before the data it refers to was committed.

## What to do

- If the data really should exist, fix the id or the ordering, and let your error policies handle the exception like any other failure.
- If missing data is a normal outcome, choose a quieter answer than an exception:

| `OnMissing` | Message handler | HTTP endpoint |
|---|---|---|
| `Simple404` (default) | Log it and stop | Empty 404 |
| `ProblemDetailsWith400` | Log it and stop | 400 with `ProblemDetails` |
| `ProblemDetailsWith404` | Log it and stop | 404 with `ProblemDetails` |
| `EmptyContentWith204` | Log it and stop | Empty 204 |

```cs
public static void Handle(RenameTodo command,
    [Entity(OnMissing = OnMissing.ProblemDetailsWith404, MissingMessage = "Unknown todo {Id}")] Todo todo)
{
    // ...
}
```

- If a global `opts.EntityDefaults.OnMissing = OnMissing.ThrowException` is more than you meant, set `OnMissing` on the individual attributes instead.

Over gRPC, this exception maps to `StatusCode.NotFound`.

## Related

- [Persistence helpers](/guide/handlers/persistence)
- [Data requirements with Marten](/guide/durability/marten/operations)
- [InvalidEntityLoadUsageException](./invalid-entity-load-usage-exception)

<AiSkillCallout covers="Wolverine.Persistence.RequiredDataMissingException" />
