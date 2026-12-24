# Putting Wolverine's Tables in Your EF Core Migrations

> **DRAFT** -- Jeremy to review. Verified against Wolverine 6.63.0 / Weasel 9.49 on PostgreSQL. `TODO` marks spots to fill in.

I got a question from a client last week that I think a lot of shops are going to run into, so let's talk
about it in public. Their setup looks like this:

* Every service has its own PostgreSQL role, and they lean hard on table level privileges.
* An EF Core [migration bundle](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/applying#bundles)
  runs before each deployment under a "migrator" role that can alter the schema.
* The running services get a role that can read and write rows (`SELECT, INSERT, UPDATE, DELETE`), but cannot
  run any DDL.
* In between the two, the pipeline runs each service's `resources setup` command under the migrator role to
  let Wolverine build out its own tables.

Their actual question was whether the table for Wolverine's [recurring messages](/guide/messaging/recurring)
would get built in that `resources setup` step, given that no message would ever have been sent at that point.
An earlier AI review had suggested they set `opts.Durability.EnableRecurringMessages = true` to force the issue,
and their fallback plan was to schedule a dummy message just to get the table created.

You don't need either one, and the flag is actually a little bit harmful. Let me explain why, and then show
how you'd go a step further and fold *all* of Wolverine's tables into your EF Core migrations if that's
how your shop wants to work.

## Wolverine's Tables Come From Configuration, Not Traffic

Wolverine figures out what tables it needs from your configuration at bootstrapping time. Nothing about the
schema depends on what messages have or haven't flowed through the system. When you register a recurring
schedule like this:

```csharp
builder.UseWolverine(opts =>
{
    opts.PersistMessagesWithPostgresql(connectionString, "wolverine");

    opts.Schedules.ScheduleRecurring<NightlyCleanup>(
        "nightly-cleanup", "0 2 * * *", _ => new NightlyCleanup());
});
```

that registration does two things to your message storage:

1. It turns on `DurabilitySettings.EnableRecurringMessages`, which adds the `wolverine_recurring_messages` table
2. It switches message deduplication to the hashed mode (if you hadn't picked a mode yourself), which adds the
   `wolverine_deduplication_hashed` table. Wolverine uses that to keep a recurring message from firing twice
   during a leadership failover

Both tables are part of the schema the moment the configuration is built. That's the same model that
`dotnet run -- resources setup`, `AddResourceSetupOnStartup()`, `db-apply`, `db-dump` and `db-patch` all read
from. I checked this against an empty PostgreSQL schema with automatic migrations turned off and nothing but
a single schedule registered. `resources setup` built the recurring and deduplication tables right alongside
the normal inbox, outbox, and node tables, with nothing having been published.

::: warning
Don't set `EnableRecurringMessages` by hand. The XML comment on that property says the same thing. Setting the
flag by itself gets you the recurring table, but *not* the hashed deduplication table that a real schedule
registration brings with it. Your migrated schema would then be missing a table that your running service
expects, and a service without DDL permissions can't fix that for itself.
:::

The one rule you do have to follow is that whatever process builds the schema has to see the *same Wolverine
configuration* as the service that runs against it. If you run `resources setup` from the service's own
binary like this client does, you get that for free.

## The Running Service Should Not Try to Migrate

For the restricted role half of this, turn off Wolverine's automatic migration in the running service. The
easiest way to do that for Wolverine and Marten together is through the JasperFx defaults:

```csharp
builder.Services.CritterStackDefaults(x =>
{
    x.Production.ResourceAutoCreate = AutoCreate.None;
});
```

or just for Wolverine's message storage:

```csharp
opts.AutoBuildMessageStorageOnStartup = AutoCreate.None;
```

::: warning
Be careful with `AddResourceSetupOnStartup()` in the restricted service. An explicit setup is treated as
"go build my storage", so Wolverine's message store migrates with `CreateOrUpdate` even when `AutoCreate`
is `None`. If the schema already matches, that's harmless, and I verified that a DML-only role starts up just
fine with it registered. If the schema has drifted though, say after a Wolverine upgrade or after somebody adds a
new recurring schedule, the service fails at startup with an `InsufficientDatabasePrivilegeException`
(`42501: permission denied for schema ...`). Honestly, failing fast there might be exactly what you want.
Just know that's what it'll do, or leave the setup hosted service out of the restricted services and use
`db-assert` in the pipeline instead (see below).
:::

As for grants, the service role needs these on Wolverine's schema:

```sql
grant usage on schema wolverine to my_service;
grant select, insert, update, delete on all tables in schema wolverine to my_service;
grant usage, select on all sequences in schema wolverine to my_service;
```

With exactly those grants, I started a service with a recurring schedule against a schema built by
`resources setup`. It took over leadership, started the recurring message agent, and wrote its first
`nightly-cleanup` row, with no permission errors.

::: tip
`grant ... on all tables` only covers tables that exist *right now*. If Wolverine adds a table in a later
release, or you register your first recurring schedule later, you'll need to grant on the new tables too.
Using `alter default privileges for role <migrator> in schema wolverine grant ...` under the migrator role
takes care of that.
:::

## Going All the Way: Wolverine's Tables in Your EF Core Migrations

The pipeline above has two separate migration steps, the EF bundle and then `resources setup`. Some shops
would rather have exactly one migration artifact, reviewed in a pull request and applied by one tool. You can
get there with EF Core migrations and the Weasel command line tools that come with Wolverine.

One thing to know first: `MapWolverineEnvelopeStorage()` on your `ModelBuilder` maps Wolverine's inbox and
outbox tables into your `DbContext` with `ExcludeFromMigrations()` on purpose. That mapping is there so
Wolverine's EF Core outbox can write envelopes in the same `SaveChangesAsync()`, and it only covers two of
the tables anyway. Leave it alone and don't try to generate Wolverine's tables from the EF model. Instead, let
Wolverine write the SQL and have EF Core carry it.

### Step 1: Dump Wolverine's DDL

From the service project, using the production configuration:

```bash
dotnet run -- db-dump Migrations/Sql/wolverine_initial.sql
```

That writes the complete DDL for every table Wolverine's configuration calls for. For a service with one
recurring schedule, that's the schema creation, the inbox, outbox, dead letter tables, the node and agent
tables, plus `wolverine_deduplication_hashed` and `wolverine_recurring_messages`. If you use the PostgreSQL or
SQL Server transport, its queue tables come along as well.

### Step 2: Carry the SQL in an EF Core Migration

Add an empty migration with `dotnet ef migrations add AddWolverineStorage`, embed the SQL file in the
assembly, and execute it from `Up()`:

```xml
<ItemGroup>
  <EmbeddedResource Include="Migrations/Sql/*.sql" />
</ItemGroup>
```

```csharp
public partial class AddWolverineStorage : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(WolverineSql.Read("wolverine_initial.sql"));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // TODO: decide whether you ever want to drop Wolverine's storage in a rollback.
        // Usually you don't, since it holds in-flight messages.
    }
}

internal static class WolverineSql
{
    public static string Read(string fileName)
    {
        var assembly = typeof(WolverineSql).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .Single(x => x.EndsWith(fileName, StringComparison.Ordinal));

        using var stream = assembly.GetManifestResourceStream(resourceName)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
```

::: tip
Use an embedded resource rather than `File.ReadAllText()`. A migration bundle is a self-contained executable
that runs somewhere else entirely, and the loose `.sql` file isn't going to be sitting next to it.
:::

Now the EF bundle builds Wolverine's storage in the same run, under the same migrator role, and records it in
`__EFMigrationsHistory` like everything else. The `resources setup` step goes away.

### Step 3: Keep the Two in Sync

The catch with this approach is the same catch you'd have with any hand-carried SQL: when Wolverine's
configuration changes, *something* has to notice. That can happen when:

* You upgrade Wolverine and a release adds a table or a column
* You register your first recurring schedule
* You turn on a feature with its own storage, like `[DeduplicatedWithResponse]`
* You add a database-backed queue

Weasel's `db-assert` command compares the live database against what the configuration expects and fails if
they don't match, without changing anything. Put it in CI right after you run your EF bundle against a
scratch database:

```bash
# Build the scratch database exactly the way production will be built
./efbundle --connection "$SCRATCH_DB"

# Then fail the build if Wolverine wants anything the migrations didn't create
dotnet run -- db-assert
```

When that goes red, `db-patch` writes out just the difference as SQL, which becomes the next migration:

```bash
dotnet run -- db-patch Migrations/Sql/wolverine_add_recurring.sql
```

Same drill as before: `dotnet ef migrations add AddWolverineRecurring`, and `migrationBuilder.Sql()` the patch
file.

::: info
`db-patch` also writes out a matching rollback file next to the patch. You can call that from `Down()` if you
want a real rollback, but read it first.
:::

## Which One Should You Use?

If you're already running `resources setup` as a pipeline step with an elevated role, like this client, I'd
honestly just keep doing that. Turn off automatic migration in the services, add `db-assert` as a deployment
gate if you want belt and suspenders, and you're done. No dummy messages, no flags.

Moving Wolverine's DDL into your EF Core migrations makes sense when one reviewed migration history is a hard
requirement, or when your DBAs want to see every statement before it runs. You pay for that with the
`db-assert` / `db-patch` loop on every Wolverine upgrade, so be honest with yourself about whether you'll keep
it up.

TODO: link the existing docs pages, [Managing Message Storage](https://wolverinefx.net/guide/durability/managing)
and [EF Core Migrations](https://wolverinefx.net/guide/durability/efcore/migrations), and the Weasel CLI
reference.
