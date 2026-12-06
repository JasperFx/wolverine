# DatabaseBatchCommandException

`Wolverine.RDBMS.Polling.DatabaseBatchCommandException` in the `WolverineFx.RDBMS` package.

A batch of Wolverine's own background database operations failed. With a relational message store (PostgreSQL, SQL Server, MySQL, Oracle or SQLite), the durability agent runs its housekeeping in batches: recovering incoming and outgoing envelopes, releasing stale ownership, deleting expired envelopes and dead letters, persisting node records, polling the control queue. The message lists the operations in the batch, then the SQL that failed and its parameter values. The inner exception is the database's own error, and it is the real cause.

The usual causes:

- **The database is unreachable**, or the connection pool is exhausted.
- **Wolverine's tables are missing or out of date**, for example with `AutoBuildMessageStorageOnStartup = AutoCreate.None` and no explicit migration.
- **The deployment identity lacks permissions** on Wolverine's tables or schema.
- **A deadlock or timeout** under heavy load.

Shutdown cancellation is not reported this way. A batch cancelled because the host is stopping is logged at debug level only.

## What to do

- Read the inner exception first.
- If tables or columns are missing, apply the schema: `dotnet run -- resources setup`, `dotnet run -- db-apply`, or leave `AutoBuildMessageStorageOnStartup` at its default.
- If it is a transient deadlock or timeout, the agent runs the operations again on its next pass. Look at the database's load and the connection pool size if it keeps happening.

## Related

- [Managing message storage](/guide/durability/managing)
- [Troubleshooting and leadership election](/guide/durability/leadership-and-troubleshooting)
- [WolverineSchemaException](./wolverine-schema-exception)

<AiSkillCallout covers="Wolverine.RDBMS.Polling.DatabaseBatchCommandException" />
