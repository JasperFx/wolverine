# TenantedInboxWriteException

`Wolverine.Persistence.Durability.TenantedInboxWriteException` in the `WolverineFx` package.

With a separate message store per tenant, Wolverine could not write incoming envelopes to one or more of those stores:

```
Failed to store 1 incoming envelope(s) across 1 message store(s)
```

The inner exception is the store's own failure (an `AggregateException` when several stores failed). The usual cause is a tenant database that is down, unreachable or out of connections while the rest of the system is healthy.

Three properties tell you what happened:

- `TenantIds` names the tenants whose stores refused the write. Start here.
- `IncludesMainStore` says whether the main message store was among the failures. When it is `false`, the failure is scoped to tenant databases and the listener keeps running for every other tenant. When it is `true`, nothing can be persisted, and the listener pauses for inbox recovery.
- `Unpersisted` holds the envelopes that did not land.

## What to do

- Read the inner exception and fix the database it names: connectivity, credentials, capacity or a missing schema.
- You do not need to replay anything. The unpersisted envelopes are deferred back to the broker, so they are redelivered and retried. Nothing is lost.
- If the inner exception is a [TenantDatabaseBrakedException](./tenant-database-braked-exception), this write was held back during a cool-down. Look for the earlier `TenantedInboxWriteException` with a real database error.

A duplicate message is not wrapped in this exception. It still surfaces as `DuplicateIncomingEnvelopeException`.

## Related

- [When a tenant's database refuses writes](/guide/durability/leadership-and-troubleshooting)
- [Durable messaging](/guide/durability/)

<AiSkillCallout covers="Wolverine.Persistence.Durability.TenantedInboxWriteException" />
