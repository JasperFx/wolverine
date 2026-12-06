# TenantDatabaseBrakedException

`Wolverine.Persistence.Durability.TenantDatabaseBrakedException` in the `WolverineFx` package.

This one does not mean what it looks like. With a separate message store per tenant, a write to a tenant's store that failed recently puts that store into a short cool-down. While it lasts, Wolverine holds back further writes to that tenant instead of hammering a database that just refused it. Each write it holds back is reported with this exception, usually as the inner exception of a [TenantedInboxWriteException](./tenanted-inbox-write-exception). The write was never attempted, and the database was not contacted.

The message names the tenant:

```
The message store for tenant 'red' refused a recent write (or could not be resolved) and is in its retry cool-down, so this write was not attempted. See DurabilitySettings.TenantWriteBrakeCycle.
```

## What to do

- Do not diagnose from this exception. The real failure belongs to an earlier write to the same tenant. Look a cycle or so earlier in the log for a `TenantedInboxWriteException` whose inner exception is a real database error, such as a timeout or a refused connection, and fix that.
- Expect a lot of these while a tenant database is down. The affected envelopes go back to the broker and come back again, so they retry continuously, and each retry is now cheap. Nothing is lost.
- Tune the cool-down if you need to. One probe per cycle is let through, and a success releases the brake at once:

```cs
opts.Durability.TenantWriteBrakeCycle = 2.Seconds();
```

A longer cycle probes a struggling database less often, and notices its recovery later. The main message store is never braked.

## Related

- [When a tenant's database refuses writes](/guide/durability/leadership-and-troubleshooting)
- [TenantedInboxWriteException](./tenanted-inbox-write-exception)

<AiSkillCallout covers="Wolverine.Persistence.Durability.TenantDatabaseBrakedException" />
