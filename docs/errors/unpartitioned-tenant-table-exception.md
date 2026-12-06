# UnpartitionedTenantTableException

`Wolverine.RDBMS.MultiTenancy.UnpartitionedTenantTableException` in the `WolverineFx.RDBMS` package.

`PartitionPerTenant()` is on for an EF Core `DbContext` with conjoined multi-tenancy, but one or more of its tables already exist as plain, unpartitioned tables that hold rows. Neither PostgreSQL nor SQL Server can turn a plain table into a partitioned one in place, and Wolverine will not rebuild a table full of data as a side effect of starting up or registering a tenant. The message lists each table, its row count and the tenants its rows belong to.

It is thrown by the startup migration, `AddTenantAsync()` and `MigrateTenantPartitionsAsync()`. The usual cause is switching `PartitionPerTenant()` on for a `DbContext` whose tables were created before. An empty plain table is not a problem: the startup migration drops it and recreates it partitioned.

## What to do

Rebuild the tables once, while nothing is writing to them. Start the application without the startup migration, or run this from a console or a one-off command:

```cs
var partitions = host.Services
    .GetRequiredService<IConjoinedTenantPartitions<InvoicingDbContext>>();

// The plain tables, with their row counts and tenant ids
var plain = await partitions.FindUnpartitionedTablesAsync();

// Register the tenants found in the rows, then rebuild each table as
// partitioned in one transaction, keeping every row
var rebuilt = await partitions.RebuildUnpartitionedTablesAsync();
```

Or get the DDL to review and apply yourself:

```cs
var script = await partitions.WriteRebuildScriptAsync();
```

Foreign keys from other tables to a rebuilt table are not carried across. Drop and recreate those yourself around the rebuild.

## Related

- [Enabling partitioning on an existing table](/guide/durability/efcore/multi-tenancy)
- [TenantPartitionException](./tenant-partition-exception)

<AiSkillCallout covers="Wolverine.RDBMS.MultiTenancy.UnpartitionedTenantTableException" />
