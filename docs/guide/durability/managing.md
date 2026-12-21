# Managing Message Storage

::: info
Wolverine will automatically check for the existence of necessary database tables and functions to support the
configured message storage, and will also apply any necessary database changes to comply with the configuration automatically.
:::

Wolverine uses the [JasperFx "Stateful Resource"](https://shared-libs.jasperfx.net/cli/resources.html) model for managing
infrastructure configuration at development or even deployment time for configured items like the database-backed message storage or
message broker queues. The database half of that -- the envelope tables, the node and agent tables, the queue tables of a
database-backed transport, and any EF Core `DbContext` Wolverine manages -- is defined and migrated through
[Weasel](https://weasel.jasperfx.net/core/schema-migrations.html), the same schema library Marten, Polecat and Fisher use for their own tables.

## Choosing an Approach

Weasel always computes the migration the same way: compare the tables Wolverine's configuration describes against the live database,
and produce the DDL for the difference. What you choose is *when* that runs and *who* runs it:

| Approach | How | Typical use |
|---|---|---|
| At application startup | The default. `AutoBuildMessageStorageOnStartup` is `CreateOrUpdate`, so Wolverine applies any outstanding change to its storage as the host starts. `UseResourceSetupOnStartup()` does the same for *every* stateful resource, message broker objects included | Development, integration tests, and production deployments where the application owns its schema |
| As an explicit deployment step | `dotnet run -- resources setup`, or `dotnet run -- `[`db-apply`](https://weasel.jasperfx.net/cli/db-apply.html) for the databases alone, with the application itself on `AutoCreate.None` | Production, when the deployment identity may run DDL |
| From reviewed SQL scripts | `dotnet run -- `[`db-patch`](https://weasel.jasperfx.net/cli/db-patch.html) and [`db-dump`](https://weasel.jasperfx.net/cli/db-dump.html), applied by a DBA or a migration tool, with the application on `AutoCreate.None` | Production, when the application's credentials cannot run DDL |

In every case, `dotnet run -- `[`db-assert`](https://weasel.jasperfx.net/cli/db-assert.html) or `resources check` reports whether the storage matches
the configuration without changing anything, and is the right gate for a deployment pipeline. `AutoCreate.None` on its own does not
report drift; Wolverine logs a warning at runtime when it detects a difference it is not allowed to apply.

The rest of this page covers each option. The `AutoCreate` policy itself, including the warning that `CreateOrUpdate` drops columns the
configuration no longer declares, is documented with the [Weasel migration engine](https://weasel.jasperfx.net/core/schema-migrations.html#autocreate-policy).

<Badge type="tip" text="7.0" /> Wolverine's own message store and database queue tables are the exception: their
migrations only ever add. A node on an older Wolverine version that migrates the shared storage leaves the columns and
indexes a newer version added alone, instead of dropping them. This came in 6.67.1 on the 6.x line, so run 6.67.1 or later
on any 6.x node that shares a message store with 7.0. See
[upgrading a 6.x message store](/guide/migration#upgrading-a-6-x-message-store). <!-- Jeremy to review -->

## Schema Names

Every `PersistMessagesWithXXX()` overload takes an optional schema name for Wolverine's tables, as do the
database-backed transports. That name has to be a **single database identifier**. Wolverine renders each of its
tables as `{schema}.{table}`, so a multi-part value like `crm.sales.opportunities` would produce
`crm.sales.opportunities.wolverine_incoming_envelopes` -- a name with more parts than any supported database engine
accepts. SQL Server reports *"The object name contains more than the maximum number of prefixes. The maximum is 2"*
and PostgreSQL reports *"improper qualified name (too many dotted names)"*.

The database itself is chosen by the connection string, never by the schema name:

```csharp
// ✅ the schema "sales", inside whatever database the connection string names
opts.PersistMessagesWithSqlServer(connectionString, "sales");

// ❌ throws immediately with an ArgumentOutOfRangeException
opts.PersistMessagesWithSqlServer(connectionString, "crm.sales.opportunities");
```

Wolverine rejects a multi-part schema name at the point where it is configured rather than letting it fail later as
unusable DDL. Delimiting the name yourself -- `"[crm.sales]"` on SQL Server -- is rejected too, and does not work if
you route around the check: the schema is created, but the `CREATE SCHEMA` guard compares `sys.schemas.name` against
the spelling it was handed, brackets and all, so it never matches and every restart after the first re-issues the
`CREATE SCHEMA` against a schema that now exists. Schema difference detection cannot match a delimited name against
the catalog either, so such a store re-applies its whole DDL on every start and never picks up a later
column-level change.

## When a Migration Fails <Badge type="tip" text="6.30" />

If a DDL statement in Wolverine's own storage migration fails, startup fails with a [`WolverineSchemaException`](/errors/wolverine-schema-exception) that
carries the exact SQL that could not be applied. Before 6.30 those failures were only logged, so a host could start
up against storage that had never been created and then die much later against an error that named nothing you had
configured.

Hosts that would rather start up anyway -- a replica in a rolling deploy where another node is mid-migration, for
instance -- can keep the older, tolerant behavior by setting the failure mode (or setting it once for every
Critter Stack library through the JasperFx profile's
[`ResourceMigrationFailureMode`](https://shared-libs.jasperfx.net/configuration/jasperfx-options.html#resourcemigrationfailuremode)):

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.ResourceMigrationFailureMode = ResourceMigrationFailureMode.ContinueOnFailures;
});
```

Note that Wolverine already serializes migrations across processes with a global advisory lock and retries the whole
migration once after a short delay, so a genuine race between two nodes starting at the same instant is resolved
without this setting.

The same setting governs **broker** resources -- the queues, topics, and subscriptions a transport provisions. Both
`resources setup` and `AddResourceSetupOnStartup()` sweep those, and by default a broker object that cannot be
provisioned fails the sweep, so a deploy step that provisions ahead of its hosts cannot exit 0 having created nothing.
`ContinueOnFailures` is the setting for a host whose broker topology is owned externally and whose broker may not
expose an administration API at all -- an Azure Service Bus emulator, for instance, with its queues declared in the
emulator's own configuration. Such a host logs the provisioning failure and starts.

## Disable Automatic Storage Migration

To disable the automatic storage migration, just flip this flag:

<!-- snippet: sample_disable_auto_build_envelope_storage -->
<a id='snippet-sample_disable_auto_build_envelope_storage'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Disable automatic database migrations for message
        // storage
        opts.AutoBuildMessageStorageOnStartup = AutoCreate.None;
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/DisablingStorageConstruction.cs#L11-L20' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_disable_auto_build_envelope_storage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
Disabling the automatic migration only affects the *passive* paths -- host startup and tenant store discovery. An
explicit setup operation ([`dotnet run -- resources setup`](https://shared-libs.jasperfx.net/cli/resources.html), `dotnet run -- db-apply`,
`IHost.SetupResources()`, or the `UseResourceSetupOnStartup()` / `AddResourceSetupOnStartup()` hosted service) is treated as intent to
provision the storage, so it always applies the message storage migration as `CreateOrUpdate` -- even when
`AutoBuildMessageStorageOnStartup` or the store's `AutoCreate` is `None`. `CreateOrUpdate` never drops existing
data. This is the recommended production recipe: disable automatic migrations, then run `resources setup` as an
explicit deployment step. When a schema difference is detected at runtime but `AutoCreate` is `None`, Wolverine
now logs a warning telling you the storage is out of date instead of silently skipping the migration.

`AutoBuildMessageStorageOnStartup` takes its default from the active JasperFx profile's `ResourceAutoCreate`, which Marten reads too, so
the one-liner that turns off automatic migration for Wolverine *and* Marten in production is
`services.CritterStackDefaults(x => x.Production.ResourceAutoCreate = AutoCreate.None)`. See
[Critter Stack Defaults](https://shared-libs.jasperfx.net/configuration/critter-stack-defaults.html).
:::

## Programmatic Management

Especially in automated tests, you may want to programmatically rebuild or clear out all persisted
messages. Here's a sample of the functionality in Wolverine to do just that:

<!-- snippet: sample_programmatic_management_of_message_storage -->
<a id='snippet-sample_programmatic_management_of_message_storage'></a>
```cs
// IHost would be your application in a testing harness
public static async Task testing_setup_or_teardown(IHost host)
{
    // Programmatically apply any outstanding message store
    // database changes
    await host.SetupResources();

    // Teardown the database message storage
    await host.TeardownResources();

    // Clear out any database message storage
    // also tries to clear out any messages held
    // by message brokers connected to your Wolverine app
    await host.ResetResourceState();

    var store = host.Services.GetRequiredService<IMessageStore>();

    // Rebuild the database schema objects
    // and delete existing message data
    // This is good for testing
    await store.Admin.RebuildAsync();

    // Remove all persisted messages
    await store.Admin.ClearAllAsync();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DocumentationSamples.cs#L22-L49' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_programmatic_management_of_message_storage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
`RebuildAsync()` and `ClearAllAsync()` operate on **envelope storage only** -- the incoming, outgoing,
and dead letter tables. They deliberately do not touch the tables owned by a
[database-backed queue transport](/guide/messaging/transports/postgresql), because those are transport
data rather than envelope storage, and the right scope is genuinely ambiguous per provider (SQL Server's
rate-limit table, for instance, is registered the same way but has to survive a reset).

If you want the whole Wolverine storage footprint wiped between integration test runs, use
`IHost.ClearAllWolverineStorageAsync()` instead -- see
[Resetting All Wolverine Storage in Tests](/guide/testing.html#resetting-all-wolverine-storage-in-tests).
:::

## Building Storage on Startup

To have any missing database schema objects built as needed on application startup -- and any message broker queues, exchanges, topics
and subscriptions the transports declare -- register the JasperFx resource setup hosted service. It runs `Setup()` on every
[stateful resource](https://shared-libs.jasperfx.net/cli/resources.html#setting-up-resources-at-application-startup) before any other
hosted service starts:

<!-- snippet: sample_resource_setup_on_startup -->
<a id='snippet-sample_resource_setup_on_startup'></a>
```cs
// This is rebuilding the persistent storage database schema on startup
builder.Services.AddResourceSetupOnStartup();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/EFCoreSample/Program.cs#L98-L102' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_resource_setup_on_startup' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The full sample is [EFCoreSample](https://github.com/JasperFx/CritterStackSamples/tree/main/EFCoreSample) in the CritterStackSamples repository.

::: warning
The setup hosted service is an *explicit* setup operation, just like `resources setup`, so it does **not**
honor `AutoBuildMessageStorageOnStartup = AutoCreate.None` or `ResourceAutoCreate = AutoCreate.None`. Wolverine's
message storage always migrates with `CreateOrUpdate` when it runs.

That matters if your running application connects with a database role that cannot execute DDL. As long as the
schema already matches the configuration, the setup service only compares and changes nothing, and the
application starts normally. As soon as the schema drifts though, say after a Wolverine upgrade adds a table or
after you register your first [recurring message](/guide/messaging/recurring), the application fails at startup with
an `InsufficientDatabasePrivilegeException` from Weasel.

If that fail-fast behavior is what you want, keep the setup service registered. Otherwise, leave it out of
applications that run under a restricted role, build the schema in a deployment step with an elevated role
(`resources setup`, `db-apply`, or a reviewed `db-patch` script), and use `db-assert` as the deployment gate.
:::

## Command Line Management

Assuming that you are using [JasperFx](https://github.com/JasperFx/jasperfx) as your command line parser in your Wolverine application as
shown in this last line of a `Program` code file:

<!-- snippet: sample_using_jasperfx_for_command_line_parsing -->
<a id='snippet-sample_using_jasperfx_for_command_line_parsing'></a>
```cs
// Opt into using JasperFx for command parsing
return await app.RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/EFCoreSample/Program.cs#L115-L119' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_jasperfx_for_command_line_parsing' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And you're using the message persistence from either the `WolverineFx.SqlServer` or `WolverineFx.Postgresql`
or `WolverineFx.Marten` Nugets installed in your application, you will have some extended command line options
that you can discover from typing `dotnet run -- help` at the command line at the root of your project:

```bash
The available commands are:

  Alias                   Description
━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━
  capabilities            Write the Wolverine capabilities of this application as JSON, to wolverine.json by default
  check-env               Execute all environment checks against the application
  clear-handled           Clear out all persisted inbox messages marked as `Handled`
  codegen                 Utilities for working with JasperFx.CodeGeneration and JasperFx.RuntimeCompiler
  db-apply                Applies all outstanding changes to the database(s) based on the current configuration
  db-assert               Assert that the existing database(s) matches the current configuration
  db-dump                 Dumps the entire DDL for the configured Marten database
  db-list                 List all database(s) based on the current configuration
  db-patch                Evaluates the current configuration against the database and writes a patch and drop file if there are any differences
  describe                Writes out a description of your running application to either the console or a file
  describe-event-model    Describe the application's Event Model -- every slice by domain and chapter, with its trigger, aggregate, events, code, specifications and hotspots
  event-model             Write the application's Event Model -- the roles every handler, HTTP and gRPC chain derives about itself, plus any registered overlay -- as JSON, without a running fleet
  event-query             Query events across all streams with filters, ordered by sequence ascending, paged
  help                    List all the available commands
  marten                  Advanced Marten operations to 'heal' event store projection issues or reset data
  projection-run          Replay a projection over a stream, stream slice, or tag query and show the per-event before/after state
  projections             Asynchronous projection and projection rebuilds
  resources               Check, setup, or teardown stateful resources of this system
  run                     Start and run this .Net application
  saga-flow               Draw each saga's flow -- messages in, the methods that handle them, what they send, schedule and append, NotFound and Compensate -- as a Mermaid diagram
  scaffold                Write implementation skeletons for the Event Model slices that are declared but have no code yet
  storage                 Administer the Wolverine message storage
  stream-query            Query event stream metadata (version, aggregate type, compaction watermark, archive flag) with filters and paging
  wolverine-diagnostics   Wolverine diagnostics tools for inspecting generated code and runtime behavior
```

That's the list from a Wolverine application using Marten, the
[OrderSagaSample](https://github.com/JasperFx/CritterStackSamples/tree/main/OrderSagaSample) in the CritterStackSamples repository. The exact
list depends on what you have installed. The `marten`, `projections`, `projection-run`, `event-query` and
`stream-query` commands come with Marten's event store, and other Wolverine packages bring their own, like `openapi`
from `WolverineFx.Http`, `kafka-replay` from `WolverineFx.Kafka` and `write-specs` from `WolverineFx.Bobcat.EventModel`.

There's admittedly some duplication here with different options coming from [JasperFx](https://github.com/JasperFx/jasperfx) itself, the [Weasel.CommandLine](https://weasel.jasperfx.net/cli/) library,
and the `storage` command from Wolverine itself. To build out the schema objects for [message persistence](/guide/durability/), you
can use this command to apply any outstanding database changes necessary to bring the database schema to the Wolverine configuration:

```bash
dotnet run -- db-apply
```

::: info
The `db-apply`, `db-assert`, `db-patch`, `db-dump`, and `db-list` commands come from Weasel. See the per-command references at:

- [`db-apply`](https://weasel.jasperfx.net/cli/db-apply.html) -- apply all outstanding changes to the configured database(s)
- [`db-assert`](https://weasel.jasperfx.net/cli/db-assert.html) -- assert the live schema matches the configuration (good for CI deploy gates)
- [`db-patch`](https://weasel.jasperfx.net/cli/db-patch.html) -- emit a SQL patch + rollback file for pending changes
- [`db-dump`](https://weasel.jasperfx.net/cli/db-dump.html) -- dump the full DDL for the configured database(s)
- [`db-list`](https://weasel.jasperfx.net/cli/db-list.html) -- list configured databases
:::

> NOTE: See the [Exporting SQL Scripts](#exporting-sql-scripts) section down the page for details of applying migrations when integrating with Marten

or this option -- but just know that this will also clear out any existing message data:

```bash
dotnet run -- storage rebuild
```

or this option which will also attempt to create Marten database objects or any known Wolverine transport objects like
Rabbit MQ / Azure Service Bus / AWS SQS queues (see [Stateful Resources](https://shared-libs.jasperfx.net/cli/resources.html) for
`resources list`, `check`, `clear`, `teardown` and the `--type` / `--name` filters):

```bash
dotnet run -- resources setup
```

## Stored Messages With an Unknown Message Type <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->

Wolverine stores a message with its message type name, which is the full name of the .NET type unless you give it an
[alias](/guide/messages#message-type-name-or-alias). Rename that type while messages of the old name are still in a message
store, and Wolverine can no longer handle them. The usual culprits are a scheduled saga timeout, a durable
[actor reminder](/guide/durability/actors), a scheduled or incoming envelope, or a dead letter waiting to be replayed.
Nothing tells you until those messages fail.

Wolverine can check for that at startup. It's off by default, so turn it on:

<!-- snippet: sample_warn_about_unknown_stored_message_types -->
<a id='snippet-sample_warn_about_unknown_stored_message_types'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.PersistMessagesWithPostgresql("some connection string");

        // Off by default. After startup, look in every message store for
        // stored messages whose message type name no handler or message
        // type alias recognises any more, and log a warning about them
        opts.Durability.WarnAboutUnknownStoredMessageTypes = true;

        // How long the check waits for the message stores. The default is 30 seconds
        opts.Durability.UnknownStoredMessageTypesTimeout = 10.Seconds();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DocumentationSamples.cs#L303-L318' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_warn_about_unknown_stored_message_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With that on, Wolverine logs one warning after it starts that names each unknown type, how many messages have it, and
where they are:

```text
warn: Wolverine.Runtime.WolverineRuntime[0]
      Wolverine found stored messages whose message type name no handler or message type alias recognises. These messages cannot be handled until a handler or a message type alias claims the name again. A renamed message type is the usual cause. See https://wolverinefx.net/guide/messages.html#message-type-name-or-alias
        'Orders.OrderTimeout': 3 scheduled, 1 dead letter in store 'default' (wolverinedb://postgresql/localhost/postgres/orders)
```

A message type name counts as known when the receiving side would recognise it: the name of a message type the
application handles, a message type alias, or one of Wolverine's own envelope types. The check looks at incoming and
scheduled envelopes, dead letters that are not archived, and actor reminders. Handled envelopes and archived dead letters
are left out. Outgoing envelopes are left out too, because the receiving application handles those, not this one.

To fix a warning, give the renamed type its old name back as an alias, or add a handler for the old name. Once the old
messages are gone, you can drop the alias again.

The check costs one query per message store, and the database groups the rows, so only the distinct type names come back.
With multi-tenancy, every tenant database is checked. The check runs in the background after startup, so a slow or
unreachable database never holds up the application. A store that doesn't answer within the timeout gets a warning of its own.

The `describe` command always shows the same report when the application has a message store, whether or not the startup
warning is on:

```bash
dotnet run -- describe
```

You can also run the check yourself, from a test or an admin endpoint for example:

<!-- snippet: sample_find_unknown_stored_message_types -->
<a id='snippet-sample_find_unknown_stored_message_types'></a>
```cs
var report = await host.FindUnknownStoredMessageTypesAsync();

foreach (var unknown in report.UnknownTypes)
{
    // The type name as it is stored, where the messages are (Incoming, Scheduled,
    // DeadLetter or ActorReminder), how many there are, and which store holds them
    Console.WriteLine(
        $"{unknown.MessageType}: {unknown.Count} {unknown.Location} in {unknown.StoreUri}");
}

// Stores that could not be reached in time
foreach (var failure in report.Failures)
{
    Console.WriteLine($"{failure.StoreUri}: {failure.Reason}");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DocumentationSamples.cs#L323-L340' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_find_unknown_stored_message_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Every message store Wolverine ships supports the check: PostgreSQL, SQL Server, MySQL, Oracle and SQLite, and through
them Marten, Polecat, Fisher and EF Core, plus RavenDB and Cosmos DB. A custom `IMessageStore` that doesn't implement
`IMessageStoreAdmin.FetchStoredMessageTypesAsync()` is listed as not checked.

## What Waits in the Outbox and Inbox <Badge type="tip" text="7.3" />

`IMessageStoreAdmin.FetchCountsAsync()` tells you how many rows the outbox holds, but not which destination they wait
for, since when, or which node holds them. Four read-only members of `IMessageStoreAdmin` answer that, for an operator
or a monitoring tool:

| Member | What it returns |
|---|---|
| `SummarizeOutgoingAsync()` | The outbox rows counted by destination and owner, with the oldest and newest stored timestamp of each group |
| `QueryOutgoingAsync(OutgoingEnvelopeQuery)` | One page of outbox rows, filtered by destination, owner and message type |
| `SummarizeIncomingAsync()` | The inbox rows that still wait (`Incoming` and `Scheduled`), counted by listener address, owner and status, with the same timestamps |
| `QueryIncomingAsync(IncomingEnvelopeQuery)` | One page of inbox rows, filtered by listener address, owner, status and message type |

<!-- snippet: sample_what_waits_in_the_outbox_and_inbox -->
<a id='snippet-sample_what_waits_in_the_outbox_and_inbox'></a>
```cs
var store = host.Services.GetRequiredService<IMessageStore>();

// The outbox counted by destination and by the node that holds the rows.
// Owner 0 means that no node holds them, and any node may recover them
foreach (var group in await store.Admin.SummarizeOutgoingAsync(token))
{
    Console.WriteLine(
        $"{group.Destination} (owner {group.OwnerId}): {group.Count} rows, the oldest from {group.OldestTimestamp}");
}

// One page of the rows waiting for one destination, without their message bodies
var page = await store.Admin.QueryOutgoingAsync(new OutgoingEnvelopeQuery
{
    Destination = "rabbitmq://queue/orders",
    PageNumber = 1,
    PageSize = 50
}, token);

foreach (var row in page.Envelopes)
{
    Console.WriteLine($"{row.Id} {row.MessageType}: {row.Attempts} attempts, stored at {row.Timestamp}");
}

// The inbox rows still waiting, counted by listener address, owner and status
var inbox = await store.Admin.SummarizeIncomingAsync(token);

// The scheduled messages that no node holds
var unowned = await store.Admin.QueryIncomingAsync(new IncomingEnvelopeQuery
{
    Status = EnvelopeStatus.Scheduled,
    OwnerId = 0
}, token);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/EnvelopeListingSamples.cs#L13-L47' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_what_waits_in_the_outbox_and_inbox' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

How they behave:

* **Read-only.** They take no lock, claim no row and change no owner, so any process can call them, not just the node
  that holds the rows.
* **No bodies.** A row is read from its columns: id, message type, destination or listener address, owner, attempts,
  `deliver_by` or `execution_time`, and the stored timestamp. The message itself is never read.
* **Bounded.** A page holds at most 1,000 rows (`StoredEnvelopeQuery.MaxPageSize`). Rows come oldest stored timestamp
  first, then by id. The summaries group in the database and return one row per group, but they still read the whole
  outbox, or the waiting part of the inbox, so poll them at the pace of a dashboard.
* **Owners.** An owner of `0` means no node holds the row, and any node may recover it. Any other value is the node
  number that holds it.
* **Timestamps.** The stored timestamp is when the row was written. The stale-time recovery (`OutboxStaleTime`,
  `InboxStaleTime`) restarts it when a node claims the row again. It is `null` when the table has no `timestamp`
  column, which is the case with `AlwaysProvisionOptionalSchemaObjects = false` and the stale time off.
* **Handled rows.** The inbox keeps `Handled` rows only to catch duplicates, so the summary leaves them out, and so
  does a listing without a status. Set `Status = EnvelopeStatus.Handled` to list them.
* **Multi-tenancy.** With a database per tenant, the summaries cover the main database and every tenant database, and
  each group's `Database` names its store. A page reads the tenant's database when the query has a `TenantId`, and the
  main database when it doesn't.

PostgreSQL, SQL Server, MySQL, Oracle and SQLite support them, and through those Marten, Polecat, Fisher and EF Core.
RavenDB and Cosmos DB don't support them yet, and neither does a custom `IMessageStore` that doesn't implement them:
the call throws `NotSupportedException`.

## Clearing Node Ownership

::: warning
Don't use this option in production if any nodes are currently running
:::

If you ever have a node crash and need to force any persisted, incoming or outgoing messages to be picked up 
by another node (this should be automatic anyway, but locks might persist and Wolverine might take a bit to recognize that a node has crashed),
you can release the ownership of messages of all persisted nodes by:

```bash
dotnet run -- storage release
```

## Deleting Message Data

At any time you can clear out any existing persisted message data with:

```bash
dotnet run -- storage clear
```

## Exporting SQL Scripts

If you just want to export the SQL to create the necessary database objects, you can use:

```bash
dotnet run -- db-dump export.sql
```
where `export.sql` should be a file name.

### Marten integration

When integrating with Marten, scripts must be generated separately for both Marten and Wolverine resources.  
Resources are separated into databases and can be listed as below:

```bash
dotnet run -- db-list
# ┌────────────────────────────────────────┬───────────────────────────┐
# │ DatabaseUri                            │ SubjectUri                │
# ├────────────────────────────────────────┼───────────────────────────┤
# │ postgresql://localhost/postgres/orders │ marten://store/           │
# │ postgresql://localhost/postgres        │ wolverine://messages/main │
# └────────────────────────────────────────┴───────────────────────────┘
```

Once you've identified the database, pass the `-d` parameter with the `SubjectUri` from the output above to the `db-dump` command:

```bash
dotnet run -- db-dump -d marten://store/ export_marten.sql
dotnet run -- db-dump -d wolverine://messages/main export_wolverine.sql
```

## Disabling All Persistence <Badge type="tip" text="3.6" />

Let's say that you want to use the command line tooling to generate OpenAPI documentation, but do so
without Wolverine being able to connect to any external databases (or transports, and you'll have to disable both for this to work).
You can now do that with the option shown below as part of an [Alba](https://jasperfx.github.io/alba) test:

<!-- snippet: sample_bootstrap_with_no_persistence -->
<a id='snippet-sample_bootstrap_with_no_persistence'></a>
```cs
using var host = await AlbaHost.For<WolverineWebApi.Program>(builder =>
{
    builder.ConfigureServices(services =>
    {
        // You probably have to do both
        services.DisableAllExternalWolverineTransports();
        services.DisableAllWolverineMessagePersistence();
    });
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/bootstrap_with_no_persistence.cs#L14-L25' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_bootstrap_with_no_persistence' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->
