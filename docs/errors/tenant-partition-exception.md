# TenantPartitionException

`Wolverine.RDBMS.MultiTenancy.TenantPartitionException` in the `WolverineFx.RDBMS` package.

With EF Core conjoined multi-tenancy and `PartitionPerTenant()`, registering a tenant creates a partition for it in every partitioned table. That partition DDL failed for at least one table, and the code path had no way to hand you a per-table result, so Wolverine threw rather than register a tenant whose first write would fail. The message lists each table and its status, and the `Failures` property holds the same list.

It is thrown when:

- **A tenant is added through `IDynamicTenantSource<string>`**, for example `AddTenantAsync(tenantId)`, and the partition DDL fails.
- **`RebuildUnpartitionedTablesAsync()` or `WriteRebuildScriptAsync()`** could not register the tenants found in the rows of a plain table.

A table's status is `Failed` when its DDL failed, or `RequiresTableRebuild` when it cannot be reconciled additively, typically an existing plain table or one whose partitions have drifted from the tenant registry.

## What to do

- Find the DDL error itself in the application log, written while the partitions were applied. Common causes are missing permissions, lock timeouts, or the 15,000 partition limit on SQL Server.
- Retry once the cause is fixed. Partition DDL is applied per table, so the tables that succeeded stay done, and `MigrateTenantPartitionsAsync()` reconciles every partitioned table against the registered tenants:

```cs
var partitions = host.Services
    .GetRequiredService<IConjoinedTenantPartitions<InvoicingDbContext>>();

var result = await partitions.MigrateTenantPartitionsAsync();
foreach (var table in result.Failures)
{
    Console.WriteLine($"{table.TableName} => {table.Status}");
}
```

- For a table reported as `RequiresTableRebuild` because it exists unpartitioned, see [UnpartitionedTenantTableException](./unpartitioned-tenant-table-exception).

When you call `IConjoinedTenantPartitions<T>.AddTenantsAsync()` directly, you get a `TenantPartitionResult` back instead of this exception. Check its `Succeeded` and `Failures`.

## Related

- [Tenant partitioning with EF Core](/guide/durability/efcore/multi-tenancy)

<AiSkillCallout covers="Wolverine.RDBMS.MultiTenancy.TenantPartitionException" />
