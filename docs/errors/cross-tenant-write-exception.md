# CrossTenantWriteException

`Wolverine.EntityFrameworkCore.CrossTenantWriteException` in the `WolverineFx.EntityFrameworkCore` package.

A `DbContext` registered with Wolverine-managed conjoined multi-tenancy tried to write another tenant's data. Each such `DbContext` is pinned to the tenant of the message or HTTP request it was built for, and it only ever writes that tenant's rows. Wolverine refuses the write at `SaveChanges` time, before anything reaches the database. The message names the entity type, both tenant ids and the kind of change. The usual causes:

- **An entity loaded with `IgnoreQueryFilters()`** belonging to a different tenant was then modified or deleted.
- **An entity whose `TenantId` was set by hand** to another tenant was attached, updated or deleted.
- **A set-based write through `EfCoreOps`** was refused before it ran: an `ExecuteUpdate` that sets `TenantId`, which would move rows into another tenant, or an operation that asks for `IgnoreQueryFilters()` on an `ITenanted` entity. That form of the message gives the reason instead of a second tenant id.

## What to do

- Do the write in the right tenant's context. Handle a message for that tenant (set `TenantId` on the message, or use `InvokeForTenantAsync()`), so Wolverine builds the `DbContext` for it.
- Use `IgnoreQueryFilters()` for cross-tenant reads only, such as administrative reports. The write-side guard still applies.
- Do not set `TenantId` on an `ITenanted` entity yourself. Wolverine stamps inserted entities with the current tenant.
- For a set-based write, scope the operation with its own predicate instead of `IgnoreQueryFilters()`, and never set `TenantId` in it.

A detached entity with no tenant id of its own is not caught by this check. A write like that aimed at another tenant's row matches nothing, because `tenant_id` is mapped as a concurrency token, and EF Core reports it with `DbUpdateConcurrencyException`.

## Related

- [Conjoined multi-tenancy with EF Core](/guide/durability/efcore/multi-tenancy)
- [Set-based operations and EfCoreOps](/guide/durability/efcore/transactional-middleware)
- [TenantPartitionException](./tenant-partition-exception)

<AiSkillCallout covers="Wolverine.EntityFrameworkCore.CrossTenantWriteException" />
