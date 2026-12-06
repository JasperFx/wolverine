# WolverineSchemaException

`Wolverine.RDBMS.WolverineSchemaException` in the `WolverineFx.RDBMS` package.

A DDL statement in Wolverine's own database migration failed, so the host did not start. The message carries the exact SQL that could not be applied, followed by the database's error, and the `Sql` property holds the statement. The inner exception is the database's own error. Before Wolverine 6.30 these failures were only logged, and the host started against storage that did not exist.

The usual causes:

- **The deployment identity may not run DDL**: no permission to create the schema, tables or indexes.
- **The schema name is invalid**, for example a multi-part or bracket-delimited name.
- **Another node is migrating at the same moment**, for example during a rolling deploy.
- **The existing tables are in a shape the migration cannot change**, often after hand edits or a partially applied earlier migration.

## What to do

- Read the SQL and the database error in the message, and fix what the database refused.
- If the application identity must not run DDL in production, apply the schema as a deployment step with an identity that can, and turn off the startup migration:

```cs
builder.UseWolverine(opts =>
{
    opts.AutoBuildMessageStorageOnStartup = AutoCreate.None;
});
```

Then run `dotnet run -- resources setup` or `dotnet run -- db-apply` during deployment.

- If some hosts should start anyway, for example a replica while another node migrates, keep the older tolerant behavior:

```cs
opts.ResourceMigrationFailureMode = ResourceMigrationFailureMode.ContinueOnFailures;
```

## Related

- [When a migration fails](/guide/durability/managing)
- [DatabaseBatchCommandException](./database-batch-command-exception)

<AiSkillCallout covers="Wolverine.RDBMS.WolverineSchemaException" />
