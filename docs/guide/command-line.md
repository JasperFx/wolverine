# Command Line Integration

@[youtube](3C5bacH0akU)

With help from the shared [JasperFx](https://shared-libs.jasperfx.net/cli/) command line library (the successor to Oakton), Wolverine supports quite a few command line diagnostic and resource management
tools. To get started, apply JasperFx as the command line parser in your applications as shown in the last line of code in this
sample application bootstrapping from Wolverine's [Getting Started](/introduction/getting-started):

::: info
This page covers the Wolverine-specific CLI surface. The underlying JasperFx command-line library that backs `RunJasperFxCommands` -- including how to [author your own commands](https://shared-libs.jasperfx.net/cli/writing-commands.html), [argument/flag handling](https://shared-libs.jasperfx.net/cli/arguments-flags.html), and [environment checks](https://shared-libs.jasperfx.net/cli/environment-checks.html) -- is documented at [shared-libs.jasperfx.net/cli](https://shared-libs.jasperfx.net/cli/). When a command accepts a generic flag not listed on this page, that's where to look first.
:::

::: tip Native AOT
Since JasperFx 2.101.0 the command line also runs from a Native AOT binary, not only under `dotnet run`: commands are found,
parsed and created without reflection, so `help`, the default `run` and the rest are available from the published binary,
provided every assembly that contributes commands is built with `JasperFx.SourceGenerator` (Wolverine is, and it flows the
generator to your project). What a command then does is subject to the same AOT rules as the rest of your application. `codegen write` and `wolverine-diagnostics codegen-preview` build handler code at run time, so they stay dev-time commands under `dotnet run`. See
[Native AOT](https://shared-libs.jasperfx.net/cli/#native-aot) in the JasperFx documentation and
[the command line in an AOT binary](/guide/aot#the-command-line-in-an-aot-binary) in Wolverine's AOT guide.
:::

<!-- snippet: sample_quickstart_program -->
<a id='snippet-sample_quickstart_program'></a>
```cs
var builder = WebApplication.CreateBuilder(args);

// The almost inevitable inclusion of OpenApi:)
builder.Services.AddOpenApi();

// For now, this is enough to integrate Wolverine into
// your application, but there'll be *many* more
// options later of course :-)
builder.Host.UseWolverine();

// Wolverine.Http, Wolverine's own way of writing HTTP endpoints
builder.Services.AddWolverineHttp();

// Some in memory services for our application, the
// only thing that matters for now is that these are
// systems built by the application's IoC container
builder.Services.AddSingleton<UserRepository>();
builder.Services.AddSingleton<IssueRepository>();
builder.Services.AddSingleton<EmailGateway>();

var app = builder.Build();

// An endpoint to create a new issue. The request body goes
// straight to the CreateIssue message handler
app.MapPostToWolverine<CreateIssue>("/issues/create");

// An endpoint to assign an issue to an existing user, the same way
app.MapPostToWolverine<AssignIssue>("/issues/assign");

// Every [WolverineGet] (or [WolverinePost]...) method in the application
app.MapWolverineEndpoints();

app.MapOpenApi();

// Opt into using JasperFx for command line parsing
// to unlock built in diagnostics and utility tools within
// your Wolverine application
return await app.RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/Quickstart/Program.cs#L20-L60' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_quickstart_program' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The full sample is [Quickstart](https://github.com/JasperFx/CritterStackSamples/tree/main/Quickstart) in the CritterStackSamples repository.

From this project's root in the command line terminal tool of your choice, type:

```bash
dotnet run -- help
```

and you *should* get this hopefully helpful rundown of available command options:

<!-- Jeremy to review: the real 7.0 listing for an application with WolverineFx and WolverineFx.Http, like Quickstart -->
```bash
The available commands are:

  Alias                   Description
━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━
  capabilities            Write the Wolverine capabilities of this application
                          as JSON, to wolverine.json by default
  check-env               Execute all environment checks against the
                          application
  clear-handled           Clear out all persisted inbox messages marked as
                          `Handled`
  codegen                 Utilities for working with JasperFx.CodeGeneration
                          and JasperFx.RuntimeCompiler
  describe                Writes out a description of your running application
                          to either the console or a file
  describe-event-model    Describe the application's Event Model -- every
                          slice by domain and chapter, with its trigger,
                          aggregate, events, code, specifications and hotspots
  event-model             Write the application's Event Model — the roles
                          every handler, HTTP and gRPC chain derives about
                          itself, plus any registered overlay — as JSON,
                          without a running fleet
  event-query             Query events across all streams with filters,
                          ordered by sequence ascending, paged
  help                    List all the available commands
  openapi                 Generate the OpenAPI document for this
                          Wolverine.HTTP application without starting the
                          host, so no database or message broker connectivity
                          is required
  projection-run          Replay a projection over a stream, stream slice, or
                          tag query and show the per-event before/after state
  projections             Asynchronous projection and projection rebuilds
  resources               Check, setup, or teardown stateful resources of this
                          system
  run                     Start and run this .Net application
  saga-flow               Draw each saga's flow -- messages in, the methods
                          that handle them, what they send, schedule and
                          append, NotFound and Compensate -- as a Mermaid
                          diagram
  scaffold                Write implementation skeletons for the Event Model
                          slices that are declared but have no code yet
  storage                 Administer the Wolverine message storage
  stream-query            Query event stream metadata (version, aggregate
                          type, compaction watermark, archive flag) with
                          filters and paging
  wolverine-diagnostics   Wolverine diagnostics tools for inspecting generated
                          code and runtime behavior

Use dotnet run -- ? [command name] or dotnet run -- help [command name] to see
usage help about a specific command
```

<!-- Jeremy to review -->
The exact list depends on what the application references. `event-query`, `stream-query`, `projections` and
`projection-run` come from JasperFx.Events and work against an event store (Marten, Polecat or Fisher). Other packages
add commands of their own: `write-specs` from `WolverineFx.Bobcat.EventModel`, `kafka-replay` from `WolverineFx.Kafka`,
Weasel's `db-*` commands with a database-backed message store, and `marten` from Marten. See
[Other Highlights](#other-highlights) for where each one is documented.

## Running the Commands Outside Development <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->
A plain `dotnet run` in a project with no `Properties/launchSettings.json` runs in the `Production` environment, and
since 7.0 a Wolverine application in the Production profile loads pre-generated code (`TypeLoadMode.Static`) instead of
compiling it at runtime. Until that code has been generated with `codegen write` and compiled in, a command that needs
it stops with a [`MissingPreBuiltTypesException`](/errors/missing-pre-built-types-exception) before it prints anything:

<!-- Jeremy to review: GH-6419 -->
* `describe`, `saga-flow` and `capabilities` start Wolverine, so in Production they always need the generated code,
  with or without Wolverine.HTTP.
* `help`, `codegen`, the `wolverine-diagnostics` sub-commands, `event-model`, `describe-event-model`, `scaffold` and
  Wolverine.HTTP's `openapi` don't need it, with or without HTTP endpoints or gRPC services. `MapWolverineEndpoints()`
  and `MapWolverineGrpcServices()` don't look for the generated types while `Program.cs` maps them: Wolverine checks
  them when it starts, alongside the generated handler types
  ([GH-6419](https://github.com/JasperFx/wolverine/issues/6419), [GH-6422](https://github.com/JasperFx/wolverine/issues/6422)).
* Running the application itself (a plain `dotnet run`, or the `run` command) still stops with the exception, naming
  every handler, HTTP route or gRPC service whose generated type is missing.

For the diagnostic commands, the easy way out is the `Development` environment, where Wolverine compiles the code at
runtime as long as the application references `WolverineFx.RuntimeCompilation`. A `launchSettings.json` with a
Development profile, like the one `dotnet new web` writes, does that for every `dotnet run`. Otherwise name the
environment yourself:

```bash
# For any command
ASPNETCORE_ENVIRONMENT=Development dotnet run -- saga-flow

# The flag every command that builds the host takes (help doesn't)
dotnet run -- saga-flow --environment Development
```

Or generate the code with `dotnet run -- codegen write` and build again, or choose the Production profile's code mode
yourself; see [Working with Code Generation](/guide/codegen) and
[MissingPreBuiltTypesException](/errors/missing-pre-built-types-exception).

## Describe a Wolverine Application

::: tip
While Wolverine certainly knows upfront what message types it handles, you may need to help Wolverine "know" what types
will be outgoing messages later with the [message discovery](/guide/messages.html#message-discovery) support.
:::

Wolverine is admittedly a configuration-heavy framework, and some combinations of conventions, policies, and explicit configuration
could easily lead to confusion about how the system is going to behave. To help ameliorate that possible situation -- but also to help the 
Wolverine team be able to remotely support folks using Wolverine -- you have this command line tool:

```bash
dotnet run -- describe
```

After JasperFx's own sections (the application, its configuration, its referenced assemblies and the JasperFx options),
the "Wolverine" section of the report describes:

<!-- Jeremy to review: the list as 7.0 prints it -->
* "Named Connection Strings" - every connection string the application resolves by name, what needs it, and whether
  configuration has it. Only the names are printed, never the values, and only when something resolves one by name
* "Wolverine Options" - the basic properties as configured, including the code generation mode, what Wolverine thinks
  is the application assembly, any registered extensions and the serializers. With WolverineFx.HTTP, the HTTP endpoints
  follow it, each with its route, endpoint method and HTTP methods
* "Handler Discovery Rules" and "Message Handlers" - the assemblies Wolverine scanned, the type and method rules it
  applied, and a table of every message type and the handler that handles it
* "Message Routing" - a tabular list of all the message routing for *known* messages published within the system
* "Recurring Messages" - the messages scheduled with `opts.Schedules`, when there are any
* "Senders" - a tabular list of all *known*, configured endpoints that send messages externally
* "Listeners" - a tabular list of all the configured listening endpoints, including local queues, within the system and
  information about how they are configured
* "Error Handling" - a preview of the active message failure policies active within the system
* "Sending Failure Rules" <Badge type="tip" text="7.2" /> - the global [sending failure rules](/guide/messaging/sending-error-handling)
  from `opts.SendingFailure`, then each sending endpoint's own rules from `ConfigureSending(...)`, with what each rule
  does on every send attempt. When there are none, a line says so
* "Saga Flows" <Badge type="tip" text="7.0" /> - each saga's flow, actors included, as a Mermaid diagram, the same
  Markdown [`saga-flow`](#drawing-saga-flows) writes. Only when the application has sagas
* "Stored Messages With Unknown Message Types" <Badge type="tip" text="7.0" /> - stored messages whose type no handler
  or alias recognizes, in every message store. See
  [Stored Messages With an Unknown Message Type](/guide/durability/managing#stored-messages-with-an-unknown-message-type)

`describe` starts Wolverine in its lightweight mode, without listeners, durability agents or broker connections. The
last section reads the message stores, so without a database it prints a line saying it could not check them instead.
In the Production profile `describe` needs the pre-generated code, see
[Running the Commands Outside Development](#running-the-commands-outside-development).

The `describe` command itself comes from JasperFx. See [Describe Command](https://shared-libs.jasperfx.net/cli/describe)
in the JasperFx documentation for how to add your own sections to the report with a custom `ISystemPart`.

## Exporting System Capabilities <Badge type="tip" text="5.8" />

This command:

```bash
dotnet run -- capabilities

# or name the file
dotnet run -- capabilities my-service.json
```

Will write a JSON file to "wolverine.json", or to the file you name, that will completely describe all the configured settings, message types, message store,
messaging endpoints, and even event stores configured to this application. The Wolverine team may ask you for this file 
to help you troubleshoot issues in the future.

<!-- Jeremy to review -->
Unlike `describe`, `capabilities` starts the whole application to read it, so it needs the database and the message
brokers to be reachable, and in the Production profile the pre-generated code (see
[Running the Commands Outside Development](#running-the-commands-outside-development)).

This functionality was originally built for consumption in the "CritterWatch" add on tool, but was requested by a [JasperFx Software](https://jasperfx.net)
client to provide a mechanism to detect any unintentional changes to Wolverine application configuration.

## CLI Commands Work Without External Connectivity

::: tip
This applies to `codegen write`, `codegen preview`, `describe`, and OpenAPI generation tools such as
`GetDocument.Insider` (Microsoft.Extensions.ApiDescription.Server). You do **not** need a running
database or message broker for these commands to succeed.
The same goes for Wolverine's own diagnostics: the `wolverine-diagnostics` sub-commands, <!-- Jeremy to review -->
`saga-flow`, `event-model`, `describe-event-model` and `scaffold`, plus Wolverine.HTTP's `openapi` command.
`capabilities` is the exception, because it starts the whole application.
:::

Wolverine automatically detects when it is running in a metadata-only CLI mode and suppresses
persistence and transport initialization. No database connections or message broker connections
are opened. This allows commands like `codegen` and `describe` to work safely in CI pipelines or
developer machines that do not have external infrastructure available.

Detection is based on two signals:

1. **`DynamicCodeBuilder.WithinCodegenCommand`** -- set by JasperFx when the `codegen` command is
   used, either via `dotnet run -- codegen ...` or the `--start` flag. <!-- Jeremy to review --> Wolverine's
   `wolverine-diagnostics`, `event-model`, `describe-event-model` and `scaffold` commands set it too while they run.
2. **`ASPNETCORE_HOSTINGSTARTUPASSEMBLIES` environment variable** -- contains `"GetDocument"` when
   OpenAPI generation tools like `GetDocument.Insider` start the host.

When either condition is true, Wolverine applies the equivalent of "lightweight mode":
external transports are stubbed out, durability agents are disabled, and the durability
mode is set to `MediatorOnly`. Recurring messages registered with `opts.Schedules` do not stop
these commands: no recurring agent runs, and the startup refusal of schedules in `MediatorOnly`
mode is skipped.

<!-- Jeremy to review -->
`describe` and `saga-flow` get the same lightweight mode by starting Wolverine with `StartLightweightAsync()` rather
than through either signal, and `event-model`, `describe-event-model`, `scaffold` and
`wolverine-diagnostics describe-handlers` don't start Wolverine at all; they only compile the handler graph.

Working without connectivity is not the same as working without the generated code. In the Production profile most
of these commands still need it; see [Running the Commands Outside Development](#running-the-commands-outside-development).

If you need to explicitly disable persistence initialization for other tooling (e.g., your own
OpenAPI generation pipeline), you can use the `DisableAllWolverineMessagePersistence()` extension:

```csharp
// In Program.cs or Startup.cs, guard with an environment check for your tooling
builder.Services.DisableAllWolverineMessagePersistence();
```

## Wolverine Diagnostics Commands <Badge type="tip" text="5.14" />

The `wolverine-diagnostics` command is an extensible parent command for deeper Wolverine-specific
inspection tools. The first argument names the sub-command:

<!-- Jeremy to review -->
| Sub-command | What it does |
| --- | --- |
| [`codegen-preview`](#codegen-preview) | The generated code of one message handler (`--handler`), HTTP endpoint (`--route`) or gRPC service (`--grpc`) |
| [`describe-routing`](#describe-routing) | Where one message type routes, and why (`--explain`, `--json`), or the whole routing topology (`--all`) |
| [`describe-handlers`](#describe-handlers) | Why a type is, or is not, discovered as a message handler |
| `fsharp-coverage` | Which code generation frames can render F# yet (GH-2969), a tally the Wolverine team keeps for the F# support |


::: tip
`codegen-preview`, `describe-routing` and `describe-handlers` all work without database or message-broker
connectivity. Wolverine automatically detects CLI codegen mode and stubs out persistence and transports.
:::

### codegen-preview

Preview the full generated adapter code for a **specific** message handler, HTTP endpoint, or
proto-first gRPC service without generating all handlers at once. This is useful when you want to
understand exactly what middleware, dependency resolution, or transaction wrapping Wolverine
applies to a single entry point.

**Preview a message handler** (accepts fully-qualified name, short class name, or handler class name):

```bash
# Fully-qualified message type
dotnet run -- wolverine-diagnostics codegen-preview --handler MyApp.Orders.CreateOrder

# Short message type name (fuzzy match)
dotnet run -- wolverine-diagnostics codegen-preview --handler CreateOrder

# Handler class name, short or fully-qualified
dotnet run -- wolverine-diagnostics codegen-preview --handler CreateOrderHandler
dotnet run -- wolverine-diagnostics codegen-preview --handler MyApp.Orders.CreateOrderHandler
```

**Preview an HTTP endpoint** (requires Wolverine.HTTP; format: `"METHOD /path"`):

```bash
dotnet run -- wolverine-diagnostics codegen-preview --route "POST /api/orders"
dotnet run -- wolverine-diagnostics codegen-preview --route "GET /api/orders/{id}"
```

**Preview a proto-first gRPC service wrapper** (requires Wolverine.Grpc; accepts the proto service
name, the stub class name, or the generated file name):

```bash
# Bare proto service name (as it appears in the .proto file)
dotnet run -- wolverine-diagnostics codegen-preview --grpc Greeter

# Stub class name
dotnet run -- wolverine-diagnostics codegen-preview --grpc GreeterGrpcService

# Short alias
dotnet run -- wolverine-diagnostics codegen-preview -g Greeter
```

The output includes the full generated class -- the `Handle` or `HandleAsync` override, all
middleware calls in order, dependency resolution from the IoC container, and any
transaction-wrapping frames. This is identical to what `codegen preview` outputs, but scoped to
exactly one handler so the signal-to-noise ratio is much higher.

### describe-routing <Badge type="tip" text="5.15" />

Inspect the message routing configuration for a specific message type or show a complete view of
all message routing in your application.

**Inspect routing for a single message type** (accepts full name, short name, or fuzzy match):

```bash
# Short class name
dotnet run -- wolverine-diagnostics describe-routing CreateOrder

# Fully-qualified name
dotnet run -- wolverine-diagnostics describe-routing MyApp.Orders.CreateOrder
```

The output for a single message type includes:

- **Local handler** -- the handler class and method, if any
- **Routes table** -- each destination with its type (local vs. external), endpoint mode
  (Buffered/Durable/Inline), outbox enrollment, serialization format, and how the route was
  resolved (local handler convention, explicit publish rule, transport routing convention, or
  `[LocalQueue]` attribute)
- **Message-level attributes** -- any `ModifyEnvelopeAttribute`-derived attributes (e.g.,
  `[DeliverWithin]`) applied to the message class

**Explain *why* a message routes where it does** <Badge type="tip" text="6.0" /> -- add `--explain`
(`-e`) to print the route source chain in the order Wolverine consults it, what each source
produced, and which **terminating** source short-circuited the rest:

```bash
dotnet run -- wolverine-diagnostics describe-routing CreateOrder --explain
```

The explanation lists each route source (`MessageTransformations`, `AgentCommands`,
`ExplicitRouting`, `LocalRouting`, `ConventionalRouting`, plus any custom sources) with a short
description, whether it is additive or terminating, the routes it produced, and a skip reason when
an earlier terminating source already produced routes. Conventional broker routing also reports the
broker scheme/name and the transport's own description, so named brokers of the same transport type
can be told apart. This is the CLI surface over the `IWolverineRuntime.ExplainRoutingFor(Type)` API
(see [Troubleshooting Message Routing](/guide/diagnostics#troubleshooting-message-routing)).

For machine or AI-agent consumption, add `--json` (`-j`) to emit the same explanation as JSON:

```bash
dotnet run -- wolverine-diagnostics describe-routing CreateOrder --json
```

The text output is intentionally stable and labeled so it reads well for humans *and* parses cleanly
for AI agents; `--json` gives a fully structured form.

**Show the complete routing topology** (all message types):

```bash
dotnet run -- wolverine-diagnostics describe-routing --all
```

The `--all` output includes:

- **Routing Conventions** -- transport-level conventions registered via `RouteWith()`
- **Message Routing** table -- every known message type with its destinations, mode, outbox status,
  and serializer; unrouted types are flagged in yellow
- **Listeners** -- all configured listening endpoints with name, mode, and parallelism
- **Senders** -- all configured sending endpoints with name, mode, and subscription count

### describe-handlers <Badge type="tip" text="6.0" />

Explain *why* a candidate type is -- or is not -- discovered as a message handler. This is the command-line
surface over [`WolverineOptions.DescribeHandlerMatch(Type)`](/guide/diagnostics#troubleshooting-handler-discovery),
so you no longer have to drop a temporary `Console.WriteLine(...)` into your bootstrapping code.

```bash
# By handler class name
dotnet run -- wolverine-diagnostics describe-handlers CreateOrderHandler

# By fully-qualified name
dotnet run -- wolverine-diagnostics describe-handlers MyApp.Orders.CreateOrderHandler
```

The argument is matched against the types in your application -- exact full name, then exact short name, then
a fuzzy "contains" match. If the term matches **more than one** type, Wolverine prints a discovery report for
*each* match. For every matched type the report shows whether its assembly is being scanned, which type-level
include/exclude rules HIT or MISS, and -- for each method -- whether it satisfies the handler naming and
signature conventions.

`codegen-preview` and `describe-routing` start Wolverine in its lightweight mode, while this <!-- Jeremy to review -->
one only builds the host and compiles the handler graph without starting it. Either way, no database or message-broker
connections are opened.

## Other Highlights

* See the [code generation support](./codegen)
* The `storage` command helps manage the [durable messaging support](./durability/)
* `resources` is JasperFx's [stateful resource](https://shared-libs.jasperfx.net/cli/resources.html) model: `resources list`, `check`,
  `setup`, `clear` and `teardown` act on Wolverine's message storage *and* on every queue, exchange, topic or subscription its transports
  declare. See [Managing Message Storage](./durability/managing) for how it fits with the `db-*` commands and startup setup
* When a database-backed message store is configured, Weasel's [`db-apply`, `db-assert`, `db-patch`, `db-dump` and `db-list`](https://weasel.jasperfx.net/cli/)
  commands appear too, for migrating or scripting the storage schema on its own
* `check-env` runs JasperFx [environment checks](https://shared-libs.jasperfx.net/cli/environment-checks.html), and every stateful resource
  contributes one, so it confirms the database and the brokers are reachable and provisioned before the application takes traffic
<!-- Jeremy to review -->
* `clear-handled` purges the inbox rows already marked `Handled`. See [Managing Message Storage](./durability/managing#command-line-management)
* `openapi` comes with WolverineFx.Http and writes the OpenAPI document without starting the host. See
  [Generating the OpenAPI Document at the Command Line](/guide/http/metadata#generating-the-openapi-document-at-the-command-line)
* `kafka-replay` comes with WolverineFx.Kafka and replays a window of a topic through the handlers. See
  [Replaying a Topic](/guide/messaging/transports/kafka#replaying-a-topic)
* `event-query`, `stream-query`, `projections` and `projection-run` come from JasperFx.Events and work against the
  application's event store, Marten, Polecat or Fisher, and are documented with each store
* `saga-flow`, `event-model`, `describe-event-model`, `scaffold` and `write-specs` have sections of their own below

## Drawing Saga Flows <Badge type="tip" text="7.0" />

`saga-flow` draws each saga's flow as a Mermaid diagram, in Markdown that pastes into a README:

```bash
dotnet run -- saga-flow
dotnet run -- saga-flow OrderSaga --file docs/order-saga.md
dotnet run -- saga-flow OrderSaga --mermaid-only
```

`describe` prints the same diagrams in its "Saga Flows" section. See
[Drawing a Saga's Flow](/guide/durability/sagas#drawing-a-sagas-flow) for what the diagram shows.

<!-- Jeremy to review -->
| Argument or flag | What it does |
| --- | --- |
| `[SagaName]` | The saga to draw, by its class name or full name, ignoring case. Every saga when it's left out |
| `-f`, `--file <file>` | Write the Markdown to this file instead of the console |
| `--mermaid-only` | Write only the Mermaid source, without the Markdown heading and code fence. It draws one saga, so name it when the application has more than one |

The command fails, with a non-zero exit code, when the application has no sagas or none by that name, and the message
lists the sagas it does have.

An [actor](/guide/durability/actors) is a saga, so `saga-flow` and `describe` draw actors too, with the recurring
reminders declared by `[ActorReminder]` on the actor type. A message a method sends or schedules through `IMessageBus`,
or a reminder it schedules with `ScheduleReminder()`, is drawn only when the method declares it with `[Sends]` or
`[Schedules]`. See [Declaring what a method sends or schedules](/guide/durability/sagas#declaring-what-a-method-sends-or-schedules)
and [Actors and their reminders](/guide/durability/sagas#actors-and-their-reminders).

`saga-flow` starts Wolverine in its lightweight mode to read the sagas, so in the Production profile it needs the
pre-generated code; see [Running the Commands Outside Development](#running-the-commands-outside-development).

## Exporting the Event Model <Badge type="tip" text="7.0" />

<!-- Jeremy to review: the badges on this section and on "Scaffolding Declared Slices" name the 6.x release that first
shipped each command (event-model 6.30, scaffold 6.47, describe-event-model 6.49). Say if they should read 7.0. -->

::: tip
Added with GH-3988 / GH-3990. The design-time Event Modeling viewer that renders this file is
Bobcat's `bobcat ui`, or [critterstack](https://github.com/JasperFx/critterstack) on the same <!-- Jeremy to review -->
port; CritterWatch renders the same descriptor live from a running service.
:::

Every Wolverine message handler chain, HTTP endpoint chain and gRPC-forwarded RPC *derives* its own
[Event Modeling](https://eventmodeling.org/) roles -- the inbound command, the handler, the aggregate(s) the
handler decides against (`[WriteAggregate]` / `[WriteModel]`, `[AggregateHandler]` / `[DeciderFunction]`, the
DCB `[DcbModel]` / `[BoundaryModel]`), the events it emits (its declarative return values), the read models it loads
(`[ReadAggregate]` / `[ReadModel]`, `[Entity]`) or produces (`IStorageAction<T>`), the messages it cascades, how it is
triggered and which of the four slice patterns it is. Nothing is declared; it is all read off the chain, and it
flows out through the `ServiceCapabilities` snapshot CritterWatch already consumes and through JasperFx's
`IEventModelDefinitionSource` seam.

The `event-model` command writes that whole picture -- Wolverine's derived slices, Wolverine.HTTP's, and any
[overlay](https://shared-libs.jasperfx.net/event-modeling/overlay) the application registered with
`services.AddEventModel(...)` -- as one JSON `EventModelDescriptor`, **without a running fleet**:

```bash
dotnet run -- event-model                       # writes event-model.json in the working directory
dotnet run -- event-model --json ./docs/orders.json
dotnet run -- event-model --json ./out.json --name Orders
```

<!-- Jeremy to review -->
| Flag | What it does |
| --- | --- |
| `-j`, `--json <file>` | The JSON file to write; `event-model.json` unless `--url` is given |
| `-n`, `--name <model>` | Which of the application's Event Models to export, when it hosts more than one. Without it, several models are folded into one, with a `ModelCollapse` hotspot and a line saying so |
| `--format json\|mermaid\|emspec` | The descriptor (the default), a [Mermaid diagram](#drawing-the-model-as-a-mermaid-diagram) or [EM Spec JSON](#writing-the-model-as-em-spec-json) |
| `-o`, `--output <file>` | The file to write, whatever the format; `event-model.json`, `event-model.mmd` or `event-model.emspec.json` by default |
| `-u`, `--url <url>` | [Publish](#publishing-to-a-monitor) the descriptor to a monitor with an HTTP PUT, instead of or as well as writing it. The console's address is enough: a URL with no path, or the canvas page's `/event-model`, gets `/api/event-model` |
| `--specs <dll> [<dll> ...]` | [Link slices to their specifications](#linking-slices-to-their-specifications) from built spec assemblies |

Every `EventModelDefinition` subclass in the application's assemblies is registered for you (GH-4916), from the
manifest JasperFx's source generator writes at compile time, so one definition per chapter needs no
`AddEventModel<T>()` each. Definitions with no `Name` join the application's model. A definition you register
yourself is not registered twice, and `opts.AutoRegisterEventModelDefinitions = false` turns the discovery off.

To read the model rather than export it, `describe-event-model` (GH-4917) <Badge type="tip" text="7.0" /> prints it by domain and chapter: each
slice's trigger, command, aggregate (and whether it came from a `ForAggregate` default, `NoAggregate()` or a DCB
decider), the events it emits, what it publishes, reads and produces, the code behind it, its specifications and
its hotspots, with a summary per chapter. In a terminal it is a tree; redirected, it is plain text to paste into
an issue or a pull request, and standard output carries the report alone: the host's console logging, and
anything else written while the host is built, goes to standard error <Badge type="tip" text="7.2" />. A read the model
keys (`.Reads<Inventories, AddItem>(x => x.ProductId)`) says which member picks the record: `reads: Inventories by ProductId`.

```bash
dotnet run -- describe-event-model
dotnet run -- describe-event-model --chapter BookingAppointments
dotnet run -- describe-event-model --hotspots-only > open-questions.txt
```

<!-- Jeremy to review -->
| Flag | What it does |
| --- | --- |
| `--model <name>` | Which of the application's Event Models to describe, when it hosts more than one |
| `--chapter <chapter>` | Only the slices in this chapter |
| `--domain <domain>` | Only the slices in this domain |
| `--hotspots-only` | Only the slices with an open question (a hotspot) on them |
| `--specs <dll> [<dll> ...]` | [Link slices to their specifications](#linking-slices-to-their-specifications) from built spec assemblies |
| `--mermaid` | Write the model as a [Mermaid diagram](#drawing-the-model-as-a-mermaid-diagram) instead of the report |
| `--emspec` | Write the model as [EM Spec JSON](#writing-the-model-as-em-spec-json) instead of the report |
| `--out <file>` | Write the diagram, the JSON or the plain-text report to this file instead of standard output (see [The export alone on standard output](#the-export-alone-on-standard-output)) |

Neither command starts the host: both compile the handler graph and read the model off it, so no transport is opened
and no database is touched (more under [Publishing to a monitor](#publishing-to-a-monitor)).

See [Hotspots](https://shared-libs.jasperfx.net/event-modeling/hotspots) in the JasperFx documentation for what each
kind of hotspot means.

A slice's hotspots are the ones stored on it and the ones JasperFx computes on every read:
- a `PatternViolation`, a role the slice's pattern rules out, such as a Query that emits;
- the rule findings and inferred hints under [Rules, questions and inferred hints](#rules-questions-and-inferred-hints);
- an `IncompleteInformation` hotspot, a field of a view or an emitted event that comes from nowhere the model can see.

The last one is computed on the model rather than kept on a slice. `event-model` writes it in the model's
`incompleteInformation` array, and `describe-event-model` prints it under the slice it is about. See
[A field from nowhere is a question](https://shared-libs.jasperfx.net/event-modeling/hotspots#a-field-from-nowhere-is-a-question).

The report treats every kind alike. The slice's hotspot lines list them all, `--hotspots-only` keeps a slice that has
any of them, and the summary's `Hotspots` column counts them all.

<!-- Jeremy to review -->
Labels are not in that report. A type or a field with an
[`[EventModelLabel]`](https://shared-libs.jasperfx.net/event-modeling/declaring#labels-in-the-domain-language) carries
its label on the JSON descriptor, for a canvas to show. `describe-event-model`, the Mermaid diagram and the EM Spec JSON
keep the code's names: the report is for the developers, and `critterstack import-event-model` turns a board's titles
back into type names.

### What the derived model says about a slice <Badge type="tip" text="7.0" />

Beside the roles above, Wolverine fills the Event Model's round-two roles (JasperFx 3.17: jasperfx#1297, #1298
and #1299) from facts the running application already has. Nothing is read out of a method body: every fact below
comes from a registration, an attribute, a signature, a return type or an XML documentation comment.

<!-- Jeremy to review: the new `Shapes` label text and the `Labels` row in the table below -->

| Role | Where it comes from |
| --- | --- |
| The tag catalogue (`Tags`) | the event store's registered tag types -- `opts.Events.RegisterTagType<CourseId>()` -- named `courseId` for `CourseId`, with the primitive inside each |
| The tags an event carries (`EventTags`) | the registered tag types the event has exactly one public property of, which is the rule the store applies when it writes the event |
| What a command reads (`Reads`) and the boundary query | for a handler with a `Load()` / `Before()` method returning an `EventTagQuery`: the `[DcbModel]` model (`T` for a `[DcbModel] IEventBoundary<T>` parameter, else the aggregate a `[DeciderFunction]` folds), read by every tag the command carries as a member, plus every registry tag bound to the model with `ForAggregate<T>()`. The query is computed from the reads and the event tags; the body of `Load()` is never read, but `[ReadsBoundaryBy]` can state its tags <Badge type="tip" text="7.3" /> (see [When the code could read the boundary by a tag it doesn't use](#when-the-code-could-read-the-boundary-by-a-tag-it-doesn-t-use)). A host described without its store reads by the command's strong-typed identifiers instead. Each read also carries the events the code reads through it (`DerivedEventTypes`): the events the model folds, from its `Apply`, `Create`, `Evolve` and `ShouldDelete` methods, or "unknown" when they can't be listed <Badge type="tip" text="7.2" />. See [Which events a boundary reads](#which-events-a-boundary-reads) |
| What a query reads (`ReadsFrom`) | for an HTTP `GET`, the response type, the same as a `[ReadModel]` or `[Entity]` parameter of it. A collection of `T` reads `T`, and so does a store's streaming result: `StreamAggregate<T>`, `StreamOne<T>`, `StreamMany<T>`, `StreamPaged<T>` or `StreamPagedByCursor<T>` from Marten.AspNetCore, Polecat.AspNetCore or Fisher.AspNetCore <Badge type="tip" text="7.2" />. Before 7.2 a `StreamAggregate<T>` endpoint, which `wolverine scaffold` writes for a query, read ``StreamAggregate`1`` and disagreed with the model |
| What a command reads by key (`ReadKeys`) <Badge type="tip" text="7.4.1" /> | each `[Entity]` parameter of a handler or an HTTP endpoint (and `[Document]`, `[FromMarten]` and the other attributes built on it): the parameter's type, keyed by the command member that supplies its identity. That is the member the attribute names, `[Entity(nameof(AddItem.ProductId))]`, else `{Type}Id`, else `Id`, the names `[Entity]` tries. See [When the code keys a read differently](#when-the-code-keys-a-read-differently) |
| Rejection reasons | **never derived.** Which guard refuses with what message is in the method body; the Specified rung (Bobcat) and the declaration fill it |
| `Schedule` | `opts.Schedules.ScheduleRecurring<T>(cron)` makes `T`'s slice a cron schedule; a slice whose command another slice returns as a `ScheduledMessage<T>` or a `TimeoutMessage` is `scheduled by` that producer |
| `Actor` | the roles an HTTP endpoint requires through `[Authorize(Roles = "...")]`, on the method or its class; an `[AllowAnonymous]` endpoint requires none. The derived actor is named by its roles, and takes the name a declaration gave the same slice before the two merge, so agreeing roles raise no finding and differing roles do |
| `ExternalEvents` | a message that arrives on a listener outside this process (not the local transport) and that no slice in the model emits or publishes comes from the system the listener names with `.ExternalSystem("...")`, else from the listener itself |
| `Description` | the `<summary>` of the handler (else its method) from the XML documentation file beside the assembly; each command, event, aggregate and read model's own `<summary>` becomes its element description. Turn `GenerateDocumentationFile` on for the application project, or there is nothing to read |
| `Shapes` (fields) | reflected at describe time from every type the slices name: public properties and fields, base type first, `Nullable<T>` and a nullable annotation as optional (`[Required]` or `required` takes that back), arrays and `IEnumerable<T>` as many, `[Identity]`, `[Key]`, a member named `Id` or `{Type}Id` as the identity, a member of a registered tag type as that tag, `[JasperFx.Generated]` and `[JasperFx.Pii]` as the flags, and `[JasperFx.EventModelLabel]` (or any attribute of that name) on the member, else on the positional parameter, as the field's label. Under Native AOT nothing is reflected; the shapes `JasperFx.SourceGenerator` wrote into the event-model manifest are attached instead |
| Shapes of stream events and projection documents | <!-- Jeremy to review --> the events each aggregate applies get shapes too, though the handler appends them through the stream and its signature never names them. Once the sources are merged, every event and read model the model names with no shape gets one: the documents the store's projections build and the events they consume. They are reflected by the rules above where reflection is on. Otherwise they come from the shapes `JasperFx.SourceGenerator` writes for each projection document and the events it applies (jasperfx#1371). A shape another source supplied is kept as it is |
| Labels | `[EventModelLabel("…")]` on a command, event, aggregate or read model gives its cards, and the header of a slice named after it, the text the canvas shows in the domain's language. It is read with the type itself (JasperFx's `TypeDescriptor`), so every slice that names the type carries it. Display only: slice names, element ids and links keep the code's names. See [Labels in the Domain Language](https://shared-libs.jasperfx.net/event-modeling/declaring#labels-in-the-domain-language) |

A declared field the code lacks is a disagreement once the type exists; a field the code has and the declaration
does not is not (jasperfx#1299's rule). A `ScheduledMessage<T>` or `TimeoutMessage` a handler returns is also reported as
a message the slice publishes, which it was not before.

<!-- Jeremy to review -->
A handler of an [event-sourced saga](/guide/durability/sagas) or an [event-sourced actor](/guide/durability/actors)
<Badge type="tip" text="7.5" /> appends what it returns to the saga's own stream, as an aggregate handler does, so the
derived slice lists those types under `emits:` and never under `publishes:`, and asks no question about their delivery.
What Wolverine sends rather than appends is still published: an `OutgoingMessages`, a `DeliveryMessage<T>`, a
`TimeoutMessage`, and whatever a `NotFound` method returns, which has no stream to append to. Before 7.5 the returned
events were listed under both, with an `UndeclaredDelivery` question for each (GH-7025).

`describe-event-model` prints these as facts under each slice, in this order where a slice has them:

```
ChangeCourseCapacity  [Command]  <- Human via Http "Registrar changes the capacity"  (derived)
  description: Changes how many students a course can take.
  actor: Registrar [registrar]
  command: ChangeCourseCapacity
  decider: CourseState (DCB)
  emits: CourseCapacityChanged
  tags: CourseCapacityChanged [courseId]
  boundary reads: CourseState (model) folds [CourseCreated, CourseCapacityChanged] by courseId from CourseId
  boundary query: courseId: CourseCreated, CourseCapacityChanged
  refuses: "Capacity cannot be negative"; "Course is full"
  handled by: ChangeCourseCapacityHandler.Handle
  fields of ChangeCourseCapacity: CourseId: CourseId (tag courseId), Capacity: Int32
  fields of CourseCapacityChanged: CourseId: CourseId (tag courseId), Capacity: Int32
```

`schedule:` shows a cron expression, an interval or the producer of a scheduled message; `external event:` names the
event and the system it comes from; `untagged:` lists the projections a declaration marked as read without a tag.
The boundary query folds in the events each read model applies (`Apply` methods), so it is the query the store
would run, not only the slice's own append condition.

<!-- Jeremy to review -->
#### What the boundary query lists for each tag <Badge type="tip" text="7.0" />

The boundary query names, for each tag the command reads by, the events the store selects through that tag: the
ones the slice itself appends, and the ones the model applies that carry the tag. A `Load()` like the
HotelManagement sample's Book Room narrows each tag to its own events:

```cs
public static EventTagQuery Load(BookRoom command)
    => EventTagQuery
        .For(command.RoomNumber).AndEventsOfType<RoomAdded, RoomBooked, CheckedOut>()
        .Or(command.Email).AndEventsOfType<Registered>();
```

Wolverine doesn't read that body. It reads the `Apply` methods of the model, `[DcbModel] BookRoomDecision` or
`[DcbModel] IEventBoundary<BookRoomDecision>` alike, and the tags each event carries, from its `[DcbTag]` members,
the typed tag rules (`TagWith<TEvent, TTag>`), a declaration's `TaggedBy<T>()`, and, for an event with no tags of
its own, its members of a registered tag type. So `describe-event-model` prints:

```
  boundary query: roomNumber: RoomBooked, RoomAdded, CheckedOut; guestEmail: Registered, CheckedOut
```

That can be wider than the `Load()`: `CheckedOut` carries the guest's email, so the model can't rule out reading it
by the guest, though this `Load()` doesn't. An event whose tags nothing in the model reports, because nothing
emits it or because only an untyped tag rule (`TagWith<TEvent>`) tags it, is listed under every tag.

Before 7.0, a `[DcbModel] IEventBoundary<T>` parameter was reported as the boundary rather than the model `T`, so
the query listed only the slice's own events, and a tag the command appends nothing by showed `(no event types)`.

#### Which events a boundary reads <Badge type="tip" text="7.2" />

A DCB read has two sides, and JasperFx 3.30 (jasperfx#1445) keeps both of them on the read:

* **What the model declares.** In the model, `.Of<...>()` after a `.ByTag<...>(...)` names the events the read
  selects by that tag, as `AndEventsOfType<...>()` does in `Load()`. `.Of("RoomAdded", "RoomBooked")` does the same
  by name, before the types exist:

  ```cs
  model.Command<BookRoom>()
      .Decides<BookRoomDecision>()
      .ByTag<RoomNumber>(nameof(BookRoom.RoomNumber)).Of<RoomAdded, RoomBooked, CheckedOut>()
      .ByTag<GuestEmail>(nameof(BookRoom.Email)).Of<Registered>()
      .Emits<RoomBooked>();
  ```

* **What the code reads.** Wolverine still doesn't read `Load()`. It takes the events the `[DcbModel]` model folds,
  and puts them on every read of that model as `DerivedEventTypes`: the event parameter types of the model's public
  `Apply`, `Create`, `Evolve` and `ShouldDelete` methods (and their `Async` forms), instance or static, declared or
  inherited, with `IEvent<T>` read as `T`. The tags still come from the command's members, but <Badge type="tip" text="7.3" />
  when the command carries more than one tag, only the ones an event the model folds is tagged with count. A command often
  carries a tag it doesn't query by (`CheckOut(BookingId, GuestEmail)` checks the email against the booking), and the
  `Load()` that leaves it out can't be read, so a tag nothing folded carries is left out rather than reported as a
  disagreement with a declaration that leaves it out too. An event's own tags follow the store: an event with a
  `[DcbTag]` member (or a typed tag rule) is tagged with those alone, and the tag the store would infer from another
  property of a registered tag type applies only to an event with no tags of its own. When the events can't be
  listed, the read is marked `DerivedEventTypesUnknown` instead: an `Evolve(object)` or `Evolve(IEvent)`, a fold
  over a batch of events, an `Apply` that takes an interface or abstract type, or a model with none of those methods
  because a registered projection folds it.

The `boundary reads:` line prints the declared events after `reads`, or, when only the code says, the folded events
after `folds`. A read neither side narrows prints as before:

```
  boundary reads: BookRoomDecision (model) reads [RoomAdded, RoomBooked, CheckedOut] by roomNumber from RoomNumber; BookRoomDecision (model) reads [Registered] by guestEmail from Email
  boundary reads: BookRoomDecision (model) folds [RoomAdded, RoomBooked, CheckedOut, Registered] by roomNumber from RoomNumber; BookRoomDecision (model) folds [RoomAdded, RoomBooked, CheckedOut, Registered] by guestEmail from Email
```

The first line is from a model that declares the narrowing, the second from the code alone. Before 7.2 both
printed `BookRoomDecision (model) by roomNumber from RoomNumber`. The sample's `BookRoom` carries its tags as strong-typed
members (`GuestEmail Email`, `RoomNumber RoomNumber`), so the code reads each tag `from` its member, and the declaration
says the same with `ByTag<TTag>(nameof(BookRoom.Member))`. A command that carries plain values instead is read by each tag
the store binds to the model with `ForAggregate<TModel>()`, with no command member, and is declared with `ByTag<TTag>()`. A declared read is compared with the code's read of the same
model, tag and member, so declare the member the way the code reads it, or the two reads disagree as reads.

When the two sides disagree, the slice gets a hotspot. The comparison takes every read of one model together: the
events the reads declare against the events the code folds. It raises a `SourceDisagreement` hotspot when the code
reads an event the declaration doesn't name, or doesn't read one it does. `describe-event-model` prints it with the
slice's other hotspots, and `--hotspots-only` keeps the slice for it:

```
  SourceDisagreement: Boundary of BookRoomDecision by roomNumber, guestEmail: the code reads CheckedOut, which the declaration does not name. Correct the .Of<…>() or the events the code folds
```

Fix it on whichever side is wrong: the `.Of<...>()`, or the `Apply` methods of the model. Nothing is raised while
either side says nothing: a read of the model with no `.Of<...>()`, a model nothing derived (no handler yet), or a
fold marked unknown. The JSON export (`event-model`) carries the same hotspot in each slice's computed
`boundaryDisagreements` list, which is empty when nothing disagrees, and each read's `derivedEventTypes` (or
`"derivedEventTypesUnknown": true`) beside its declared `eventTypes`. The Mermaid diagram doesn't draw boundary
reads, so it doesn't change.

#### When the code could read the boundary by a tag it doesn't use <Badge type="tip" text="7.3" />

Wolverine can't see which tags `Load()` builds its query from. When a command carries more than one tag, and the
events the model folds carry more than one of them, the code *could* read the boundary by any of them, so each one
counts. HotelManagement's `CheckOut(BookingId, GuestEmail)` is the usual case: `CheckedOut` and `RoomBooked` carry the
guest's email as a `[DcbTag]`, so the code reads the boundary by booking and by email, while the declaration and
`Load()` read it by booking alone. That is reported as a `SourceDisagreement`, and there are three ways to settle it:

* Declare the email read in the model too, with another `.ByTag<GuestEmail>(nameof(CheckOut.Email))`, if `Load()`
  really reads by it.
* Drop `[DcbTag]` from the events' `GuestEmail` members if the email isn't a boundary at all. The events are then
  tagged by the booking alone, and the command's email no longer counts.
* State the tags `Load()` reads by with `[ReadsBoundaryBy]`, on the `Load()` method, the handler method or the handler
  class:

<!-- snippet: sample_reads_boundary_by -->
<a id='snippet-sample_reads_boundary_by'></a>
```cs
public class CheckOutByBookingHandler
{
    // Load() builds the query from the booking alone, though CheckOut also carries the guest's email
    [ReadsBoundaryBy(typeof(BookingId))]
    public static EventTagQuery Load(CheckOut command) => EventTagQuery.For(command.BookingId);

    public static CheckedOut? Handle(CheckOut command, [DcbModel] CheckOutDecision? decision)
        => decision is { CheckedOut: false } ? new CheckedOut(command.BookingId, command.Email) : null;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/event_model_reads_boundary_by_6808.cs#L137-L148' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_reads_boundary_by' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With `[ReadsBoundaryBy]`, the code reads the boundary by exactly the tags it names: from the command member of that
tag type, or with no member when the command carries the plain value the tag wraps. Nothing else is added, not even the
tags the store binds to the model with `ForAggregate<T>()`. The declaration is compared with those reads as before, so a
`[ReadsBoundaryBy(typeof(GuestEmail))]` against a "by booking" declaration is still a disagreement. A tag the attribute
names that no event the model folds carries is a `SourceDisagreement` of its own. The attribute changes nothing at
runtime: the query is still whatever `Load()` returns.

#### When the code keys a read differently <Badge type="tip" text="7.4.1" />

A keyed read in the model, `Reads<Inventories, AddItem>(x => x.ProductId)`, says which member of the command loads the
read model. The code says it with `[Entity]`, and the derived model records it on the slice's `ReadKeys`:

<!-- snippet: sample_read_key_from_entity -->
<a id='snippet-sample_read_key_from_entity'></a>
```cs
public class AddItemByProductHandler
{
    // The derived Event Model keys this read by AddItem.ProductId, as
    // Reads<Inventories, AddItem>(x => x.ProductId) declares it
    public static ItemAdded Handle(AddItem command, [Entity(nameof(AddItem.ProductId))] Inventories inventories)
        => new(command.CartId, command.ProductId, command.Quantity);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/event_model_read_keys_from_entity_6903.cs#L145-L153' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_read_key_from_entity' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

When the two name different members, say the handler loads `[Entity(nameof(AddItem.CartId))] Inventories`, the merged
slice has a `SourceDisagreement` on `ReadKeys`, `Inventories by ProductId` against `Inventories by CartId`, and
`describe-event-model` prints it under the slice. The declared key is the one the merged model keeps, because it's the
one `wolverine scaffold` writes code from. Fix whichever side is wrong.

Without an argument, the key is the member `[Entity]` would find first: `{Type}Id` (`InventoriesId`), else `Id`. The
model has no key for a read when the identity doesn't come from the command:

* the attribute reads it from somewhere else, with `FromHeader`, `FromRoute`, `FromClaim` or `FromMethod`;
* an HTTP endpoint's route has a parameter of that name, or the endpoint method has another parameter of that name,
  since `[Entity]` looks in the route and the query string before the request body;
* the command carries none of the names, and the store finds the entity by the member it maps as the identity.

Only the member's name is compared, since the store's identity type isn't known when the model is described. A read
only one side keys isn't a disagreement.

::: warning
CritterWatch 2.0.0 to 2.0.2 can't read an Event Model that has `ReadKeys` or `ViewLifecycle` roles (JasperFx 3.37,
jasperfx#1429), and Wolverine 7.4.1 now derives `ReadKeys` for every `[Entity]` read. Upgrade CritterWatch to 2.1.0 or
later before you deploy Wolverine 7.4.1.
:::

#### Views and their projections <Badge type="tip" text="7.0" />

A `View` slice is `handled by:` the projections that build its read model, for example
`handled by: BookingLookupProjection (projection)`. The store's registration decides which projections those
are, and the body of a projection is never read. A projection builds a view's read model when:

* its aggregate type is the read model, for a single-stream or multi-stream projection;
* it declares the read model among the documents it publishes, as an event projection that creates or stores them does;
* it names nothing it writes, like a batch `IProjection`, and it's registered under the read model's name:
  `opts.Projections.Add(new RoomAvailabilityProjection(), ProjectionLifecycle.Inline, "RoomAvailability")`;
* it names nothing it writes, and its class is named after the read model, `RoomAvailabilityProjection` for
  `RoomAvailability`, so the plain `opts.Projections.Add(new RoomAvailabilityProjection(), ProjectionLifecycle.Inline)`
  is enough <Badge type="tip" text="7.2" />.

Otherwise, say it on the view: `model.View<RoomAvailability>().Projects<RoomAvailabilityProjection>()`. The view is
then handled by the projection it declares once that projection is registered, under any name
<Badge type="tip" text="7.2" />. Or have the projection name the document it writes, at registration with
`asyncConfiguration: x => x.DeleteViewTypeOnTeardown<RoomAvailability>()`, which a rebuild of a batch projection
needs anyway, so the store's own projection source derives the view. A view with none of these is still
`handled by: nothing yet`.

A projection found here is read out of the store's registry, so it counts as code behind the slice, on the same rung
as a handler <Badge type="tip" text="7.2" />. The heading of the view says `(derived)`, and `scaffold` and the EM Spec
export treat the slice as implemented. Before 7.2 the projection was printed under `handled by:`, but the slice stayed
declared-only, and `scaffold` went on advising `opts.Projections.Snapshot<T>()` for a view a batch projection already
built (GH-6713).

### Linking slices to their specifications

`--specs` on either command (GH-5004) hands it one or more built specification assemblies. Each carries a
manifest Bobcat's source generator wrote at compile time, listing every specification and the command it sends,
and each slice handling that command is linked to those specifications before the model is rendered or
exported. A command several slices handle is not guessed at: it shows up as an `UnresolvedSpecification`
hotspot. With `--model` (or `--name` on `event-model`) only the selected model is linked.

```bash
dotnet run -- describe-event-model --specs ../Orders.Specs/bin/Debug/net10.0/Orders.Specs.dll
dotnet run -- event-model --specs ../Orders.Specs/bin/Debug/net10.0/Orders.Specs.dll ../Billing.Specs/bin/Debug/net10.0/Billing.Specs.dll
```

Several spec assemblies go after a single `--specs`. A path that does not exist fails the command; an assembly
with no manifest is reported and skipped.

Without `--specs`, no spec assembly is read, and a slice carries only the specifications its declaration links with
`LinksToSpecification`. `describe-event-model` says so in one line above its summary and heads the summary's column
`Specified (declared links only)`:

```
No specification assemblies were read, so Specified and UnclaimedRule count only the specifications declared in the model. Pass --specs <built spec assembly> to link the others.

Chapter | Slices | Implemented | Specified (declared links only) | Hotspots
```

The `UnclaimedRule` hotspots keep their text, so a rule that only a specification in an unread assembly claims still
shows as unclaimed. `event-model` writes the model as it is, with no notice.

A specification can carry its *body* <Badge type="tip" text="7.0" /> -- the example it states: the events given,
the one act (a message received or published, an HTTP request, a query, time passing, the scheduled messages
executing) and the outcomes (events, a read model, a message sent or scheduled, a refusal, a consistency boundary,
nothing emitted). When a bound specification has one, `describe-event-model` lists those steps under the slice as `given` /
`when` / `then` lines beneath its `spec:` line, and `event-model` writes them as `specifications[].body` on the
slice. A body comes from the spec project's generated manifest or from a declaration's
`LinksToSpecification(identity, body)` in an `EventModelDefinition`; the manifest's body replaces a declared one
for the same identity, and a declared one stands when the manifest's entry has none. Wolverine never fills a body
from the code it derives a slice from. A specification with no body is listed by its identity alone, as before.

A specification written on WolverineFx.Bobcat states its refusals, boundary expectations, scheduled messages and
time steps from the vocabulary itself; see
[What a specification's body states](/guide/testing-with-bobcat#what-a-specifications-body-states).

### Rules, questions and inferred hints <Badge type="tip" text="7.0" />

On JasperFx 3.19, a slice can carry Example Mapping's rules and questions (`.Rule("...")`, `.Question("...")`,
jasperfx#1307), and a definition can mark a hint as a guess with `.Inferred()` (jasperfx#1308). See
[Declaring the Model in Code](https://shared-libs.jasperfx.net/event-modeling/declaring) for both. `describe-event-model`
prints them under the slice, after its specifications:

```
ConfirmAppointment  [Command]  <- MessageHandler  (declared)
  command: ConfirmAppointmentRequest
  aggregate: Appointment
  emits: AppointmentConfirmed
  handled by: nothing yet
  spec: ConfirmAppointment/appointment confirmed
  spec: ConfirmAppointment/twice
  rule: Only a proposed appointment can be confirmed
    example: ConfirmAppointment/appointment confirmed
  rule: A cancelled appointment stays cancelled  (no examples)
  examples with no rule: ConfirmAppointment/twice
  question: Can a volunteer confirm their own home check?
  ! Question: Can a volunteer confirm their own home check?
  ! UnclaimedRule: The rule 'A cancelled appointment stays cancelled' has no example: no specification claims it
  ! InferredHint: Against Appointment is inferred: a guess, not a decision. Decide it, then delete .Inferred()
```

| Line | What it says |
| --- | --- |
| `rule:` | A rule on the slice, declared ones first and then the ones only a specification claims, marked `(not declared)`. `(no examples)` when no specification claims it |
| `example:` | Under a rule, each specification that claims it, by its `{Feature}/{Scenario}` identity |
| `examples with no rule:` | The slice's specifications that claim no rule, shown only when the slice has rules |
| `split?:` | Five rules or more on one slice, which makes it a candidate to split |
| `question:` | An open question, which is also a hotspot until it is answered and deleted |

The hotspots below the facts now include three kinds that JasperFx computes beside `slice.Hotspots` rather than keeps in
it: `UnclaimedRule` and `UndeclaredRule` from the slice's rules, and one `InferredHint` per `.Inferred()` marker. A
question is the existing `Prose` hotspot marked as a question, and the report labels it `Question`. `--hotspots-only`
keeps a slice whose only open question is one of these. The hotspot for a guess clears only when the marker is
deleted: code that agrees with the guess changes its text to say so (`the Derived model agrees. Delete .Inferred() to
confirm it`), and code that disagrees says to correct it.

`event-model` needs nothing new: the JSON it writes carries the slice's `rules`, `exampleMap`, `ruleHotspots`,
`inferredHints` and `inferredHintHotspots`, and a question's `isQuestion`, as JasperFx serializes them.

### Delivery guarantees and ordering <Badge type="tip" text="7.2" />

<!-- Jeremy to review -->
A model can say how each message type must be delivered and in what order (JasperFx 3.29, jasperfx#1438; the
semantics below are JasperFx 3.29.1's, jasperfx#1442, with 3.29.2 reading a buffered listener that acknowledges after
handling, jasperfx#1446). The
declaration is per message type, at model level, so every slice that publishes or handles the type inherits it:

```csharp
model.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce).OrderedBy(x => x.CartId);
model.Message<PriceChanged>().Delivery(DeliveryGuarantee.FireAndForget);
model.Message("ExternalInventoryChanged").Delivery(DeliveryGuarantee.EffectivelyOnce).Sequential();
```

The guarantees are `FireAndForget` (may be lost, never retried), `AtMostOnce` (never handled twice, may be lost),
`AtLeastOnce` (never lost once the sending transaction commits, may be handled twice, so the handler must be
idempotent) and `EffectivelyOnce` (at least once, plus explicit de-duplication, so a duplicate has no effect; not
exactly-once delivery). The orderings are `Unordered` (the default, in parallel), `Sequential()` (one at a time) and
`OrderedBy(key)` (in order per key, in parallel across keys). What each one means and when to choose it is in the
JasperFx documentation, [Delivery and Ordering of Messages](https://shared-libs.jasperfx.net/event-modeling/declaring.html#delivery-and-ordering-of-messages),
and what each one asks of Wolverine's configuration is in
[Delivery Guarantees and Ordering](/tutorials/event-modeling#delivery-guarantees-and-ordering) in the Event Modeling
tutorial.

Wolverine reports what the configuration actually does, as an observation for every endpoint a message crosses: the
endpoints it is routed to, and the endpoints its handler listens on. It reads the configuration only, and does so on a
host that was never started too. Local queues count: the queue a handled message is routed to is both its sender
and its listener.

| What Wolverine reads | Observation |
| --- | --- |
| The endpoint's mode: `Durable`, `BufferedInMemory`, `Inline` (`NativeAck` reads as `Inline`, since the broker holds the delivery) | `Durability`: `Durable`, `Buffered`, `Inline` |
| A durable sender with a message store, so `UseDurableOutbox()`, `opts.Policies.UseDurableOutboxOnAllSendingEndpoints()` or `UseDurableLocalQueues()` with persistence configured | sender `UsesOutbox` |
| A durable listener with a message store: `UseDurableInbox()`, `opts.Policies.UseDurableInboxOnAllListeners()`, `UseDurableLocalQueues()` | listener `UsesInbox` |
| `ProcessInline()` or `ProcessInParallelWithNativeAcks()` on a broker that delivers again what isn't acknowledged, so the listener acknowledges only after the handler is done, and a buffered listener that settles each message only once it is handled, which today is Kafka's (see the table below). Never a local queue or TCP | listener `AcknowledgesAfterHandling` |
| `[Deduplicated]` on the handler, or `opts.Policies.RequireDeduplicationId(...)` with a filter that matches its handler: logical de-duplication by a business id, and nothing else | listener `Deduplicated` |
| A durable sender (the outbox sends again what was not acknowledged); an inline sender with a sending failure rule that retries | sender `Redelivers` |
| A durable or native-ack listener, or an error policy that retries or requeues the message (`RetryTimes`, `RetryWithCooldown`, `ScheduleRetry`, `Requeue`, `MaximumAttempts` above 1), on the chain or globally | listener `Redelivers` |
| `PartitionProcessingByGroupId(...)` on the listener, with a message partitioning rule that groups the message by a member (`ByPropertyNamed`, inferred grouping, `ByMessage<T>()` with an unnamed key, `ByTenantId()`) | listener `Ordering = OrderedBy`, `OrderingKey` |
| `Sequential()` or `ListenWithStrictOrdering()`: one listener (`ListenerCount(1)`) and no parallelism; an inline listener with one listener | listener `Ordering = Sequential` |
| Any other listener | listener `Ordering = Unordered` |
| A Kafka topic, which keys each record by the envelope's group id, and a partitioned topology (`PublishToPartitionedLocalMessaging`, `GlobalPartitioned`) | sender `Ordering = OrderedBy` with the partitioning rule's member, else `Unordered` |

Which listeners acknowledge after handling. What decides is when the listener acknowledges, not its mode. An inline
(`ProcessInline()`) or native-ack (`ProcessInParallelWithNativeAcks()`) listener acknowledges once the handler is done.
A buffered listener (`BufferedInMemory()`) hands each message to an in-memory queue, and nearly every transport's
buffered listener acknowledges it right there, on receipt: a crash then loses whatever is still in the buffer, because
the broker has already forgotten it. Kafka's buffered listener is the exception: it settles a record only once its
message is handled, so a crash leaves the unfinished records with the consumer group.

| Transport | Inline or native ack | Buffered |
| --- | --- | --- |
| Kafka | yes: every `CommitOffsets(...)` mode commits only finished records, and the consumer group reads the rest again. Not a `TailFromLatest()` listener, nor one whose consumer options turn on Kafka's own auto-commit with automatic offset storage | yes, with the same exceptions: the committed offset never passes a record still in the buffer, so a crash hands it to the next consumer in the group |
| RabbitMQ | yes for a classic or quorum queue: Wolverine acks manually and RabbitMQ requeues what a closed channel left unacknowledged. Not a stream | no: acked on receipt, so a crash loses what is in the buffer |
| Azure Service Bus | yes: Wolverine receives in `PeekLock` mode, and a message whose lock runs out is delivered again | no: completed on receipt |
| Amazon SQS | yes: a message is deleted once it is handled, and reappears when its visibility timeout runs out | no: deleted on receipt |
| NATS | yes with JetStream (explicit acks, redelivered after `AckWait`); no for core NATS | no: JetStream acks on receipt, and core NATS never acknowledges anything |
| Pulsar | yes on a persistent topic; no for `TailFromLatest()`, which reads through a `Reader` with no cursor | no: acknowledged on receipt |
| GCP Pub/Sub | yes: a message comes back when its ack deadline passes | no: the subscriber callback answers `Ack` as soon as the message is queued |
| Redis Streams | only with `EnableAutoClaim()`, since an unacknowledged entry comes back only through `XAUTOCLAIM` | no: `XACK`ed on receipt |
| NServiceBus SQL Server and PostgreSQL interop queues | only with `ProcessInline().UseReceiveTransaction()`: the row stays in the table, locked, until the handler is done, and a failure or a crash rolls the receive back. Without it the listener pops the row with an autocommitted delete, so a crash mid-handler loses the message | no |
| MassTransit PostgreSQL interop queues | yes: MassTransit leases what `fetch_messages` hands over and delivers it again once the lease (`LockDuration()`, 5 minutes by default) runs out | no: deleted on receipt |
| Wolverine's own database queues (PostgreSQL, SQL Server, MySQL, Oracle, SQLite) | no: they are durable, where the pop moves the message into the inbox in the same transaction, or buffered, never inline | no |
| Local queues, TCP, MQTT, SignalR and every other endpoint | no | no |

Whether an endpoint retries in the process (`Redelivers`) is a separate fact: a retry inside the process does
nothing for a message a crash takes with it.

A durable endpoint in an application with no message persistence uses neither the outbox nor the inbox, and is reported
that way. Only explicit de-duplication is reported as `Deduplicated`: `[Deduplicated]` on the handler, or
`opts.Policies.RequireDeduplicationId(...)`. The durable inbox's own check of the message id and the
[in-memory idempotency guard](/guide/messaging/listeners#in-memory-idempotency-guard) both key on the envelope id, so they
catch the same delivery arriving again, not the same business message sent twice, and neither counts. There is no
`[Idempotent]` marker either: an idempotent handler is what `AtLeastOnce` asks of you, and it never makes a route
`EffectivelyOnce`. Sequential processing is per node: across a cluster, only a listener pinned to one node with
`ListenWithStrictOrdering()` keeps one sequence.

JasperFx infers the guarantee and ordering the application delivers as built from those observations, asking two
questions of every end: can a crash lose the message here, and can this end deliver it twice? A durable sender with the
outbox can't lose it, and neither can a durable listener with the inbox or a listener that acknowledges after handling;
every one of them can hand it over twice. So:

- the durable outbox, with the durable inbox or an acknowledging listener on the other end, gives `AtLeastOnce`, and
  de-duplication on every listener on top gives `EffectivelyOnce`;
- an inline sender that does not redeliver, with listeners that don't retry and that nothing redelivers to (a buffered
  listener that acknowledges on receipt, or an inline one with no broker behind it), gives `AtMostOnce`;
- anything else gives `FireAndForget`, including the mixed case of an end that can lose the message on a route where
  another can deliver it twice: the outbox into an inline listener that nothing redelivers to, or an inline sender into
  the inbox or an acknowledging listener.

When the ends disagree, a note names the ends that held the route down. A guarantee is a floor, the least the design
needs, so a configuration that delivers more keeps it:

| Declared | Kept by |
| --- | --- |
| `FireAndForget` | anything |
| `AtMostOnce` | `AtMostOnce` only |
| `AtLeastOnce` | `AtLeastOnce`, `EffectivelyOnce` |
| `EffectivelyOnce` | `EffectivelyOnce` |

The exception is `AtMostOnce`, a promise that the message is never handled twice: every stronger guarantee gets its
strength by redelivering, so a declared `AtMostOnce` on a durable route, or behind an acknowledging listener, disagrees.
A declared `FireAndForget` on a durable route is not a disagreement; `describe-event-model` still prints the inferred
`AtLeastOnce` beside it, so the cost of the stronger route stays visible. A declaration the inference does not
keep is a `SourceDisagreement` hotspot on the model, marked as a delivery or an ordering disagreement, and `describe-event-model`
prints it with the model's other hotspots. A new **Messages** section then shows each message: its declaration, what
the configuration delivers as built, and one line per observed endpoint. For a message declared `AtLeastOnce` on a
buffered local queue:

```
! SourceDisagreement: Delivery of CartPublished: declared AtLeastOnce, but the configuration delivers FireAndForget: the sender on local://shopping.cartpublished/ is buffered

Messages (delivery and ordering: declared, then as built)
  CartPublished: AtLeastOnce
    inferred FireAndForget, unordered (the sender on local://shopping.cartpublished/ is buffered)
    observed sender local://shopping.cartpublished/: Buffered, no outbox
    observed listener local://shopping.cartpublished/: Buffered, no inbox, unordered
```

The buffered sender can lose the message and send it again, so it is the end the note names. A listener that
acknowledges after handling shows `acks after handling` on its line:
`observed listener rabbitmq://queue/carts: Inline, no inbox, acks after handling, sequential`. `event-model` writes the observations and the inference on the model's `messages`
array, and the Event Model canvas (event-model-vue 0.25) draws them as badges on each message card.

A message the application only publishes is observed by its sending end alone <Badge type="tip" text="7.2" />. Which
messages are observed: every message a handler here handles, every message a derived slice visibly publishes, every
message a publishing rule names (`opts.PublishMessage<T>().To...()`, `opts.PublishMessage(typeof(T))`), and every message
the declared Event Model names, with `model.Message<T>()` or as what a declared slice `Publishes<T>()`. So an integration
contract routed like this, published from an `OutgoingMessages` and handled nowhere in the application, has its declared
`AtLeastOnce` checked against the outbox:

```cs
opts.PublishMessage<RoomBookedV1>().ToKafkaTopic("room-booked").PublishRawJson().UseDurableOutbox();
opts.MessagePartitioning.ByPropertyNamed(nameof(RoomBookedV1.BookingId));
```

```
Messages (delivery and ordering: declared, then as built)
  RoomBookedV1: AtLeastOnce, ordered by BookingId
    inferred AtLeastOnce, ordered by BookingId
    observed sender kafka://topic/room-booked: Durable, outbox, redelivers, ordered by BookingId
```

Before 7.2 it showed `nothing observed`. Keyed by a function instead, `ByMessage<RoomBookedV1>(x => x.BookingId.ToString())`,
the sender reads `ordered by key`, since the member a function reads has no name, and a declared `OrderedBy(x => x.BookingId)`
is not reported as a disagreement. A rule that names no type -- `PublishAllMessages()`, a namespace or an assembly --
and a broker routing convention (`UseConventionalRouting()`) route the messages something else names, so a declared message
they route is observed too. A declared message nothing routes and nothing handles still shows `nothing observed`. All of
it works on a host that was never started.

A message nobody declared is never a disagreement, but one case gets a question: a slice that appends events **and**
publishes or sends a message with no declared delivery guarantee gets the standard `Question`, `Must CartPublished
commit with the slice's events? Declare its delivery guarantee: ...`. If the events commit and the message is lost, or
the message goes out and the events roll back, the rest of the system sees something that didn't happen, so the answer
is `AtLeastOnce` or `EffectivelyOnce` when the message must commit with the events, and `FireAndForget` or `AtMostOnce`
when it doesn't have to. Declaring an ordering alone does not answer it. Nothing else asks.

`scaffold` turns every unmet declaration into a [notice](#delivery-and-ordering-notices) with the configuration line
that would meet it.

### Drawing the model as a Mermaid diagram <Badge type="tip" text="7.0" />

`event-model --format mermaid` writes the same assembled model as a Mermaid
[`eventmodeling`](https://mermaid.js.org/syntax/eventmodeling.html) diagram, which Mermaid 11.15 and later renders
-- so GitHub, Vitepress and most wikis draw it without a viewer. `describe-event-model --mermaid` prints the same
text to standard output, narrowed by `--chapter`, `--domain` and `--hotspots-only` the way the report is.

```bash
dotnet run -- event-model --format mermaid                        # writes event-model.mmd
dotnet run -- event-model --format mermaid --output docs/orders.mmd
dotnet run -- describe-event-model --mermaid --chapter BookingAppointments > booking.mmd
dotnet run -- describe-event-model --mermaid --chapter BookingAppointments --out booking.mmd
```

`--output` names the file for either format; `--json` keeps naming the JSON file. A monitor takes the JSON
descriptor only, so `--url` does not go with `--format mermaid`.

#### The export alone on standard output <Badge type="tip" text="7.0" />

While `describe-event-model` writes `--mermaid` or `--emspec` to standard output (GH-6084), nothing else goes there:
the host's console logging, Wolverine's handler discovery and any Spectre.Console output from building the host go to
standard error. The diagram starts with its `---` header and the EM Spec JSON with its opening `{`.

<!-- JEREMY: draft for your rewrite (GH-6095), replacing the sentence that said Wolverine could not move what
Program.cs logs before the command runs. -->
That includes what the application logs while `Program.cs` builds its host and maps its endpoints, before it hands
over to the command: Wolverine reads the process's command line when it is registered, so with `--mermaid` or
`--emspec` and no `--out`, the console logger writes to standard error from its first line (GH-6095). Some output is
printed before the command runs and does not go through that logger, so Wolverine cannot move it: `dotnet run`'s own
build output (`Building...`), JasperFx's `Searching '<assembly>' for commands` lines from command discovery, and
anything `Program.cs` writes to the console itself. `--out <file>` writes
the export, and nothing else, to the file, so it is the form to use under `dotnet run`. Without `--mermaid` or
`--emspec`, `--out` writes the plain-text report.

```bash
dotnet run -- describe-event-model --emspec --out booking.json
dotnet run -- describe-event-model --out model.txt
```

Each slice becomes a run of numbered frames by its pattern:

| Pattern | Frames |
|---------|--------|
| Command | `ui` when the trigger has a label and a person can reach it (an HTTP route, a message), then `cmd`, then one `evt` per emitted event |
| View | `rmo`, related back to the frames that emitted every event the view folds |
| Automation | the events it consumes, `rmo` for each read model it reads, `pcr` for the handler, `cmd` when it sends a command, then its events |
| Translation | the other system's `evt` in that system's lane, `pcr`, `cmd` when there is one, then the events it emits here |
| Query | `ui` when labelled, then `rmo` for each read model it reads |

A slice Wolverine could not give a pattern is drawn as a command. The dotted namespace on an identifier is the
diagram's lane: the stream an event is appended to or the aggregate the slice decides against, and failing both the
slice's domain. Every slice starts on a reset frame (`rf`), so one slice's last event does not flow into the next
slice's trigger by inference; slices connect where one consumes an event another emitted, with `->>` back to the
frame that emitted it, and producers are drawn before consumers (commands and translations, then automations, views
and queries) so those relations always point backwards.

Every bound specification becomes a `gwt` block on the slice's command frame, with the specification's identity as a
comment above it and the slice's own shape as its given / when / then: the events its aggregate folds, the command,
the events it emits. A specification with a body (JasperFx 3.18's `SpecificationBody`, which a board import or a Bobcat
manifest fills) states its own block instead: its given events and context read models, its act (`cmd` for a message or
an HTTP request, `rmo` for a query, `evt` for a foreign event) and the outcomes the grammar has an entity type for
(`evt`, `rmo`, `cmd` for a caused message). A refusal, nothing emitted, a boundary expectation, a clock move, a
scheduled run and the rule have no entity type, so they follow the block as `%%` comments in the descriptors' one-line
forms; a body with no given or no then the grammar can state is a comment alone.

What the grammar has no place for is not carried: hotspots, provenance, chapters, published messages and the URIs
of external systems. A slice's chapter and domain appear only in the `%%` comment above its frames. Names are
reduced to the grammar's identifiers deterministically -- `GET /api/accounts/{id}` becomes `GETApiAccountsId` and
`Customer at the ATM` becomes `CustomerAtTheATM` -- and the model's name is the diagram's title, as YAML front
matter.

This is what the command writes for the `BankAccountES` sample in `src/Samples/Bobcat`, where the overlay in
`Program.cs` labels every command's trigger:

```mermaid
---
title: "BankAccount"
---
eventmodeling

    %% OpenAccount (Command) in Banking
    rf 01 ui Banking.EnrolledClientAsksForAnAccount
    tf 02 cmd Banking.OpenAccount
    tf 03 evt Account.AccountOpened

    %% DepositFunds (Command) in Banking
    rf 04 ui Account.CustomerAtTheTeller
    tf 05 cmd Account.DepositFunds
    tf 06 evt Account.FundsDeposited

    %% WithdrawFunds (Command) in Banking
    rf 07 ui Account.CustomerAtTheATM
    tf 08 cmd Account.WithdrawFunds
    tf 09 evt Account.FundsWithdrawn

    %% EnrollClient (Command) in Banking
    rf 10 ui Banking.NewCustomerWalksIn
    tf 11 cmd Banking.EnrollClient
    tf 12 evt Client.ClientEnrolled

    %% UpdateClient (Command) in Banking
    rf 13 ui Client.CustomerCorrectsTheirDetails
    tf 14 cmd Client.UpdateClient
    tf 15 evt Client.ClientUpdated

    %% FreezeAccount (no pattern) in Banking
    rf 16 ui Account.TheFraudDesk
    tf 17 cmd Account.FreezeAccount
    tf 18 evt Account.AccountFrozen
    rf 19 evt Account.AccountFlagged ->> 17

    %% Account (View)
    rf 20 rmo Account ->> 03 ->> 06 ->> 09 ->> 18

    %% Client (View)
    rf 21 rmo Client ->> 12 ->> 15

    %% AccountTransactions (View)
    rf 22 rmo AccountTransactions ->> 03 ->> 06 ->> 09

    %% GET /api/accounts/{accountId}/transactions (Query)
    rf 23 rmo AccountTransactions

    %% GET /api/accounts/{id} (Query)
    rf 24 rmo Account

    %% GET /api/clients/{clientId}/accounts (Query)
    rf 25 rmo Account

    %% GET /api/clients/{id} (Query)
    rf 26 rmo Client
```

With a spec assembly on `--specs`, every slice a specification binds to also gets a `gwt` block per specification.

The grammar has nothing for a slice's Example Mapping rules, its questions or a hint marked `.Inferred()`, so they are
`%%` comments under the slice's heading, and a specification's `gwt` block says the rule it claims, with or without a
body:

```
    %% ConfirmAppointment (Command) in Shelter
    %% rule: Only a proposed slot can be confirmed
    %% rule: A confirmed slot is never double booked (no example)
    %% rule: A cancelled slot cannot be confirmed (undeclared)
    %% question: Can staff confirm on the client's behalf?
    %% inferred: Against Appointment (a guess, not a decision)
```

A declared rule no specification claims is marked `no example`, a rule a specification claims that the slice does not
declare is marked `undeclared`, and a slice with five rules or more gets a `split candidate` line.

### Writing the model as EM Spec JSON <Badge type="tip" text="7.0" />

`event-model --format emspec` writes the same assembled model in the EM Spec JSON shape -- Nebulit's `config.json`,
the format [eventmodelers.ai](https://app.eventmodelers.ai) exports and imports and the one published
[JSON Schema](https://github.com/dilgerma/event-modeling-spec) in the Event Modeling space. A model that started in
code can be opened on a board, a board's export and a code export can be diffed, and the file goes back through
`critterstack import-event-model`, which reads this format. `describe-event-model --emspec` prints the same JSON to standard
output, narrowed by `--chapter`, `--domain` and `--hotspots-only` the way the report is.

```bash
dotnet run -- event-model --format emspec                          # writes event-model.emspec.json
dotnet run -- event-model --format emspec --output docs/config.json
dotnet run -- describe-event-model --emspec --chapter BookingAppointments > booking.json
dotnet run -- describe-event-model --emspec --chapter BookingAppointments --out booking.json
dotnet run -- event-model --format emspec --specs ../Orders.Specs/bin/Debug/net10.0/Orders.Specs.dll
```

As with the diagram, `--output` names the file, `--json` keeps naming the descriptor's JSON file, and `--url` does not
go with it. `describe-event-model --emspec` keeps standard output to the JSON alone, and `--out` writes it to a file
(see [The export alone on standard output](#the-export-alone-on-standard-output)).

Every slice becomes one EM Spec slice: its `sliceType` from the pattern (Command `STATE_CHANGE`, View and Query
`STATE_VIEW`, Automation `AUTOMATION`, Translation `TRANSLATION`; a slice with no pattern is a state change), its domain
as the `context`, its chapter, its aggregates, its description, and its actor as `actors[]` with the roles it requires.
The `status` is the board's vocabulary read off the model: `Done` when code is behind the slice (the derived rung),
`InProgress` when specifications alone are, `Planned` for a declaration alone, and `Blocked` when one of its examples is pending (an example no implementation can pass as written)
or `Informational` when its examples only document.

<Badge type="tip" text="7.2" /> "Code behind the slice" is the rule `wolverine scaffold` uses
(see [Scaffolding Declared Slices](#scaffolding-declared-slices)): a message handler, an HTTP endpoint or
gRPC service, or a registered projection. A listener that receives the slice's command
(`ListenToKafkaTopic("...").ReceiveRawJson<T>()`, `DefaultIncomingMessage<T>()`) and the `.ExternalSystem("...")` it
names give the slice its trigger and external system but do not make it `Done`: a declared translation whose listener
is wired and whose handler is not written yet exports as `Planned` (or `InProgress` with specifications), and as `Done`
once the handler exists. Tooling can ask the same question of a slice with `SliceScaffolder.IsImplemented(slice)`, the
counterpart of `SliceScaffolder.IsDeclaredOnly(slice)` that the scaffold uses.

| Element | Where it comes from |
|---------|---------------------|
| `commands[]` | the slice's command, with `aggregate`, `createsAggregate` when the slice starts the stream, and `apiEndpoint` (`POST /api/accounts/{accountId}/deposits`) from the HTTP route that triggers it |
| `events[]` | the events the slice consumes, then the ones it emits, each with its stream as `aggregate` and `context: EXTERNAL` when it arrives from another system |
| `readmodels[]` | the read models the slice produces or reads |
| `screens[]` | the slice's declared screen, else a trigger label a person can reach (the same rule as the diagram's `ui` frame) |
| `processors[]` | on an automation or a translation, the handler |
| `dependencies[]` | the slice's computed edges, collapsed through the elements the format has no kind for (a command slice's handler, the aggregate, published messages, external systems, hotspots), plus the cross-slice links: an emitted event depends `OUTBOUND` on every read model that folds it, in whatever slice |
| `fields[]` | the model's shapes: the CLR type reduced to `String`, `Boolean`, `Int`, `Long`, `Double`, `Decimal`, `Date`, `DateTime`, `UUID` or `Custom` (with the type's name as `schema` and, when the model has its shape, its own `subfields`), `cardinality`, `idAttribute`, `optional`, `generated`, `pii`, `mapping`, and `tag: true` on a field the model marks as a consistency tag |
| `specifications[]` | every bound specification, with its identity as the title |

An event or a read model that several slices share is written once where it originates -- the slice that emits or
produces it -- and as a linked copy (`elementCopy: true`, `linkedId`) everywhere else, which is how the platform writes
it and how Bobcat resolves a specification step to its element.

A specification with a body (JasperFx 3.18's `SpecificationBody`, which a board import or a Bobcat manifest fills) is
written in the platform's own GWT shape: its given events as `given` steps, its context read models as `context`, its
act as the `when` step (a `SPEC_COMMAND` for a message or an HTTP request, the route's values among its fields; a
`QUERY` of a read model; a `SPEC_EVENT` for a foreign event), its outcomes as `then` steps (`SPEC_EVENT`, or
`SPEC_READMODEL` with its rows as `examples` and `expectEmptyList` for none), a refusal as `expectError` with the reason
as `errorDescription`, and its note as `contextNote`. Every example value rides `fields[].example`, typed from the
element's shape, and a step is linked to the element it names, which is how the stream, the tags and the generated
members come back on the way in. The rule, the clock, the tenant, the actor, a clock move, a scheduled run, a caused
message and a boundary expectation have no field, so they are the specification's `comments` rather than an invented
one. A specification the model knows only the identity of is an entry with empty steps.

This is the `DepositFunds` slice of the `BankAccountES` sample in `src/Samples/Bobcat`, trimmed to its command, its
event and its screen:

```json
{
  "id": "DepositFunds",
  "index": 1,
  "title": "DepositFunds",
  "status": "Done",
  "sliceType": "STATE_CHANGE",
  "context": "Banking",
  "commands": [
    {
      "id": "DepositFunds/Command/BankAccountES.DepositFunds",
      "title": "DepositFunds",
      "type": "COMMAND",
      "slice": "DepositFunds",
      "domain": "Banking",
      "fields": [
        { "name": "AccountId", "type": "UUID", "cardinality": "Single", "optional": false, "idAttribute": false },
        { "name": "Amount", "type": "Decimal", "cardinality": "Single", "optional": false, "idAttribute": false }
      ],
      "aggregate": "Account",
      "apiEndpoint": "POST /api/accounts/{accountId}/deposits",
      "dependencies": [
        { "id": "DepositFunds/Trigger/Customer at the teller", "type": "INBOUND", "title": "Customer at the teller", "elementType": "SCREEN" },
        { "id": "DepositFunds/Event/BankAccountES.FundsDeposited", "type": "OUTBOUND", "title": "FundsDeposited", "elementType": "EVENT" }
      ],
      "linkedId": "DepositFunds/Command/BankAccountES.DepositFunds",
      "elementCopy": false
    }
  ],
  "events": [
    {
      "id": "DepositFunds/Event/BankAccountES.FundsDeposited",
      "title": "FundsDeposited",
      "type": "EVENT",
      "slice": "DepositFunds",
      "domain": "Banking",
      "fields": [
        { "name": "AccountId", "type": "UUID", "cardinality": "Single", "optional": false, "idAttribute": false },
        { "name": "Amount", "type": "Decimal", "cardinality": "Single", "optional": false, "idAttribute": false },
        { "name": "NewBalance", "type": "Decimal", "cardinality": "Single", "optional": false, "idAttribute": false }
      ],
      "context": "INTERNAL",
      "aggregate": "Account",
      "dependencies": [
        { "id": "DepositFunds/Command/BankAccountES.DepositFunds", "type": "INBOUND", "title": "DepositFunds", "elementType": "COMMAND" },
        { "id": "Account/ReadModel/BankAccountES.Account", "type": "OUTBOUND", "title": "Account", "elementType": "READMODEL" },
        { "id": "AccountTransactions/ReadModel/BankAccountES.AccountTransactions", "type": "OUTBOUND", "title": "AccountTransactions", "elementType": "READMODEL" }
      ],
      "linkedId": "DepositFunds/Event/BankAccountES.FundsDeposited",
      "elementCopy": false
    }
  ],
  "readmodels": [],
  "screens": [
    {
      "id": "DepositFunds/Trigger/Customer at the teller",
      "title": "Customer at the teller",
      "type": "SCREEN",
      "slice": "DepositFunds",
      "domain": "Banking",
      "fields": [],
      "dependencies": [
        { "id": "DepositFunds/Command/BankAccountES.DepositFunds", "type": "OUTBOUND", "title": "DepositFunds", "elementType": "COMMAND" }
      ],
      "linkedId": "DepositFunds/Trigger/Customer at the teller",
      "elementCopy": false
    }
  ],
  "processors": [],
  "tables": [],
  "specifications": [],
  "aggregates": ["Account"]
}
```

What the format has no place for is not carried: the model's name (the file is named after it), provenance (which
source claimed a role), hotspots and disagreements, published messages, the URIs of external systems, the boundary
query and the tag catalogue, the source type of a field mapping, and field descriptions. A message received by a
command that also has an HTTP endpoint reads back as a request to that endpoint, since the format has one command
step. The published schema is behind the platform's own exports and allows nothing it does not list; the export writes
exactly the properties past it that the platform writes itself and Bobcat reads -- `chapter`, `description` and
`comments` on a slice, `tag` on a field, `context`, `contextNote`, `expectError` and `errorDescription` on a specification, and the
`QUERY` step type (`EventModelEmSpec.SchemaExtensions`) -- and nothing else, so a strict validation fails on exactly
those.

A slice's Example Mapping rules, its questions and its inferred hints have no field either, so they are the slice's
`comments`, in the shape a specification's `comments` take (`{ "description": "Rule: Only a proposed slot can be
confirmed" }`, `"Question: …"`, `"Inferred: Against Appointment (a guess, not a decision)"`), with the same marks as the
Mermaid comments. Every specification also says the rule it claims as a `Rule:` comment, with or without a body.
`critterstack import-event-model` does not read the slice comments back: an inferred hint stays a comment rather than
becoming a decision on the way back in.

### Publishing to a monitor

`--url` PUTs the assembled descriptor to a monitor instead of writing it to a file, which collapses the
design-time loop to a single command. The examples here publish to Bobcat's free
[`bobcat ui`](https://bobcat.jasperfx.net/bobcat-ui#the-event-model-canvas), which draws the model at
`http://localhost:5525/event-model`. <!-- Jeremy to review -->[critterstack](https://github.com/JasperFx/critterstack),
a free command line tool on NuGet (`dotnet tool install -g critterstack`, on the .NET 11
runtime), serves the same canvas on the same port, and `bobcat ui` stands aside for it when it is running.

```bash
dotnet watch run -- event-model --url http://localhost:5525
```

`--url` takes the console's address, as the browser shows it. A URL with no path gets the console's Event Model
endpoint, `/api/event-model`, the way Bobcat's `watch-event-model` and `import-event-model` add it, so the command
above PUTs to `http://localhost:5525/api/event-model`. So does the canvas page's own URL,
`http://localhost:5525/event-model`, which is what the browser shows while the canvas is open. Any other URL with a
path is used as given, so the endpoint's full URL works too, and it is the one to give for a console served under a
base path, such as `https://host/bobcat/api/event-model`.

The two flags compose. `--url` on its own publishes and writes nothing; add `--json` and you get both, with
the file and the request body byte-for-byte identical:

```bash
dotnet run -- event-model --url http://localhost:5525       # publish only
dotnet run -- event-model --url http://localhost:5525 --json ./out.json  # publish and write
```

Wolverine takes **no reference on the monitor** -- apart from that default path, this is an HTTP PUT to whatever
URL you name, so anything that accepts the descriptor works. A monitor that is down fails with a one-line message
and a non-zero exit rather than a stack trace, because under `dotnet watch` a console you have not started yet is
the ordinary case and must not look like a crash. A 404 from a URL with a path says what `--url` has to name, keeping
the path you gave, so a console under `https://host/bobcat` is pointed at `https://host/bobcat/api/event-model`.

::: tip
Note that the rebuild has to come from `dotnet watch`, not from a `--watch` flag on the command. The command's
process already has your assembly loaded, so an internal loop would re-serialize the same chains forever and
never see an edit -- only a fresh process picks up recompiled handlers.
:::

The host is built but **never started**: the handler graph is compiled the same way
`wolverine-diagnostics describe-handlers` does it, so no transport is opened, no database is touched, and no
runtime compiler is needed -- a `TypeLoadMode.Dynamic` application without `WolverineFx.RuntimeCompilation`
still exports. The JSON is written camelCase with enums as strings, exactly as CritterWatch puts the descriptor
on the wire, so the file round-trips through `EventModelDescriptor` and renders in the shared Event Modeling
component with the same output CritterWatch shows for the same host.
See [Descriptors & the Wire](https://shared-libs.jasperfx.net/event-modeling/descriptors) in the JasperFx
documentation for that wire contract.

From 7.2 the listeners and senders the built-in broker routing conventions create (`UseConventionalRouting()` on
RabbitMQ, Azure Service Bus, SQS and GCP Pub/Sub) are found on that unstarted host too, without connecting to the
broker, and a listener named with `ListenWithStrictOrdering(name)` or its siblings carries its name. A custom
`IMessageRoutingConvention` is only discovered once the host starts.

What is deliberately *not* visible here: imperative `session.Events.Append(...)` inside a handler body. That is
invisible at runtime, so only declarative returns are reported; CritterWatch's source generator covers the
imperative case.

### Naming the events a signature cannot carry

Two of the shapes the Critter Stack scaffolds for a modelled slice hand back a *collection* of events or a
stream side effect, and both erase the element types on the way out:

```cs
public static (ConfirmAppointmentResponse, EventsToAppend) Post(ConfirmAppointmentRequest request, [WriteModel] Appointment appointment)
public static StartStream Handle(HomeCheckAssignmentAccepted trigger)
```

The slice is known to append events; the events themselves are built in the method body, so nothing on the
signature says what they are. **The JasperFx.Events source generator reads them from the body instead**
(GH-4914): it records the events a handler passes to `AppendOne`/`AppendMany` on an `IEventStream<T>`, to
`Storage.StartStream` or `MartenOps`/`PolecatOps`/`FisherOps.StartStream`, or puts in an `EventsToAppend`, in an
assembly-level manifest that the derived model reads. Marten, Polecat and Fisher bundle that generator, so this
needs no setup once your store ships with JasperFx 2.82 or later. Until then, reference
`JasperFx.Events.SourceGenerator` 2.82+ in the application project directly.

The generator can't see an event built somewhere else, such as in a helper method or held as `object`. For
that, put `[Emits]` on the handler method (or on the handler type, when every method of it emits the same
events) to say it:

```cs
[Emits(typeof(AppointmentConfirmed))]
public static (ConfirmAppointmentResponse, EventsToAppend) Post(
    ConfirmAppointmentRequest request, [WriteModel] Appointment appointment)
{
    var events = new EventsToAppend { new AppointmentConfirmed(request.Id) };
    return (new ConfirmAppointmentResponse(request.Id), events);
}
```

It is additive -- everything the signature and the generator already say still holds -- and purely
diagnostic: nothing about dispatch, codegen or persistence reads it. Without it, or the generator, `emittedEvents`
on those slices is empty, which is indistinguishable from a slice that emits nothing at all.

The messages a handler sends or schedules through `IMessageBus` are in the same position, and
`[Sends(typeof(...))]` and `[Schedules(typeof(...))]` <Badge type="tip" text="7.0" /> declare them the same way. A
declared message is one of the slice's published messages, and the slice that handles a scheduled one is recorded as
"scheduled by" the declaring slice, just as if the handler had returned a `ScheduledMessage<T>`. Like `[Emits]`, both
attributes are additive and purely diagnostic. `saga-flow` draws them too, see
[Declaring what a method sends or schedules](/guide/durability/sagas#declaring-what-a-method-sends-or-schedules).
<!-- Jeremy to review -->

::: tip
`[Emits]` is worth reaching for precisely when a declared model says a slice emits an event. An empty derived
list cannot *contradict* a declaration, so drift goes unseen; a declared one can, and the merge raises it.
:::

### What the derived source will not claim

One role is deliberately left unclaimed rather than guessed at, so a declaration wins it by default:

| Role | Why the code cannot answer |
| --- | --- |
| `TriggerLabel` | A trigger label is a naming concern ("Customer at the ATM"). The structural facts already ride on `TriggerOrigin`. |

<!-- Jeremy to review -->
#### How a slice's pattern is decided <Badge type="tip" text="7.2" />

The first of these that applies decides the pattern:

1. **A declared pattern always wins.** That's `[SlicePattern]` on the handler or endpoint method, else on its type, or the
   pattern a declared Event Model gives the slice (`model.Command<T>()`, `model.Automation("...")`). Nothing inferred
   overrides it, and it raises no disagreement against the code.
2. **An HTTP endpoint, by its verb.** A `GET` is a `Query`. `POST`, `PUT`, `PATCH` and `DELETE` are `Command`s.
3. **Everything else is a `Command`.** That covers a message handler, whoever produces its message and whatever its input
   is (an event included), a `TimeoutMessage`, a cron-scheduled message and a gRPC RPC.

An inbound external system, a listener named with `.ExternalSystem("...")`, makes the slice a `Translation`, unless rule 1
says otherwise. A handler that only relays a message to an outbound external system, with no aggregate and no events of
its own, is a `Translation` too.

**Automation is only ever declared, never inferred.** When a slice is an automation, say so with
`[SlicePattern(SlicePattern.Automation)]` or in the declared model.

::: warning Changed in 7.2
Before 7.2, a message handler's pattern was left unclaimed unless something answered it. Wolverine promoted a handler to
`Automation` when another handler in the application produced its message, and a `TimeoutMessage` or a cron schedule was an
`Automation` from its trigger. A model that declared such a slice a `Command` then needed `[SlicePattern(SlicePattern.Command)]`
on the handler as well to silence the disagreement. Now every undeclared message handler is a `Command`, and a pattern the
declared model gives a slice wins over the derived one. If `describe-event-model` used to show one of your slices as an
`Automation` and that's what you want, declare it. A `GET` that writes is now a `Query`, and the write is reported as a pattern
violation.
:::

### Declaring the pattern of a message handler

When you know a slice's pattern and the defaults above don't give it, say so on the handler with `[SlicePattern]`, the
same way `[Emits]` names events:

```cs
[SlicePattern(SlicePattern.Automation)]
public static IEnumerable<RollAvailability> Handle(WeekElapsed tick, AvailabilityWindow window)
{
    // ...
}
```

Put it on the handler method, or on the handler type when every method of it has the same pattern. A declaration
on the method wins over one on the type.

::: tip
`[SlicePattern]` wins over every trigger: a schedule, a gRPC RPC, an inbound external system and an HTTP route.
Like `[Emits]`, it's purely diagnostic. A declared model's pattern wins over the code's defaults, but not over
`[SlicePattern]`: when the two declarations disagree, the merge reports it, so a stale attribute doesn't go unnoticed.
:::

<!-- Jeremy to review -->
#### On an HTTP endpoint <Badge type="tip" text="7.0" />

`[SlicePattern]` works on a Wolverine.HTTP endpoint method, or its endpoint type, too, and there it overrides the
verb. A route says how a request arrives, not why. An endpoint standing in for a feed from outside, such as one that
lets a test or a demo play the part of an outside weekly clock, is a `Translation`, though it's a `POST`:

```cs
[WolverinePost("/api/outside/week-elapsed")]
[EmptyResponse]
[SlicePattern(SlicePattern.Translation)]
public static WeekElapsed TickTheWeeklyClock(WeekElapsed tick) => tick;
```

Without it, a `GET` is a `Query` and any other verb a `Command`. Before 7.0 the attribute was ignored on an endpoint.

The [HotelManagement sample](https://github.com/JasperFx/CritterStackSamples/tree/main/HotelManagement) no longer needs one:
its weekly clock arrives from outside over Kafka, as a raw JSON `WeekElapsed` message, and the handler that turns it into
`BookingWindowExtended` is declared as `model.Translation("ExtendBookingWindow")`.

### Meeting a declared model

A declared model -- a curated board file, an overlay -- names a slice for the behaviour: `ConfirmAppointment`.
Wolverine's derived sources name it for what they can see: the message type `ConfirmAppointmentRequest`, the
triggering event `HomeCheckAssignmentAccepted`, the route `GET /api/appointmentsqueue/{id}`. Slice names are
the merge key, so left alone the two never meet and an eleven-slice application assembles as twenty-two slices
with no disagreements -- not because the sources agree, but because they were never compared.

`HandlerType` is the one role both kinds of source fill and mean the same thing by, so the export aligns on it:
where a declaration and the code describe the same handler type under different names, the **declared** name
wins and both fold into one slice. Neither side has to rename anything, and the real disagreements surface as
`SourceDisagreement` hotspots instead of duplicate slices.

Nothing is aligned between two sources on the *same* rung (Wolverine core and Wolverine.HTTP already agree on
how they name things), a handler type carrying more than one slice inside a source identifies none of them, and
a rename that would collide with a slice already in that source is dropped.

A model declared *stub-first* has no handler type yet, so the export also joins on the other roles a stub pins
down, in this order: the triggering message **and its domain** (see below), the triggering message on its own -- 
the event an automation reacts to with `On<T>()`, else the command from `Command<T>()` or `Automation<TCommand>()`,
which is also the request type a Wolverine.HTTP endpoint is named for -- and the read model of a `View<T>()`. A
stub *is* the real type, so these joins are exact, and a role declared by name matches the type of that name. The
same guards apply to every one of them, and a slice joined on an earlier key is never joined again on a later one.

An automation that hears its event through a handler of its own has two handlers: one for the event, which issues
the command, and one for the command. The trigger join cannot rename the first to the automation's name, because
the second already holds it. Since 7.2, a declared `Automation(...).On<T>().Command<C>()` **claims** the handler of
`T` that publishes `C`, or that publishes nothing the code can read, such as an `OutgoingMessages`. Its slice is
dropped, and its handler is recorded as an additional entry point of the automation's slice, so the model shows
one `ArchiveItem` slice instead of `ArchiveItem` plus a stray `PriceChanged`:

```cs
model.Automation(nameof(ArchiveItem))
    .On<PriceChanged>()       // PriceChangedHandler.Handle(PriceChanged) issues ArchiveItem
    .Command<ArchiveItem>()   // ArchiveItemHandler.Handle(ArchiveItem) decides
    .Emits<ItemArchived>();
```

This works when both handlers are methods of one class, too. Nothing is claimed when two automations hear `T`, or
when `T`'s handler publishes the commands of several automations. A specification that acts by receiving `T` links
to the automation, because no slice handles `T` as its command any more.

The automation need not be named for its command <Badge type="tip" text="7.2" />. The command an automation issues is a
join of its own, tried straight after the handler type and before the event it hears: the handler of `C` takes the
automation's name, and then the automation claims the handler of each event it hears. That holds however the command
decides -- against an aggregate with `Against<T>()`, through a DCB decider model with `Decides<T>().ByTag<TTag>(...)`, or by
appending what it emits -- and for an automation that hears several events, which claims a handler of each:

```cs
// CheckedOutHandler.Handle(CheckedOut) issues SettleFolio; SettleFolioHandler.Handle(SettleFolio) decides
model.Automation("FolioSettler")
    .On<CheckedOut>()
    .Command<SettleFolio>()
    .Decides<SettlementDecision>().ByTag<BookingId>(nameof(SettleFolio.BookingId))
    .Emits<FolioSettled>().TaggedBy<BookingId>();

// AvailabilityMaintainerAutomationHandler handles both events; RollAvailabilityHandler decides
model.Automation("AvailabilityMaintainer")
    .On<BookingWindowExtended>()
    .On<RoomAdded>()
    .Command<RollAvailability>()
    .Decides<RollAvailabilityDecision>().ByTag<RoomNumber>(nameof(RollAvailability.RoomNumber))
    .Emits<AvailabilityRolled>().TaggedBy<RoomNumber>();
```

Before 7.2 the first of these gave the automation's name to `CheckedOutHandler`, left `SettleFolioHandler` as a stray
`(no chapter)` slice named `SettleFolio`, and reported `SourceDisagreement: CommandType: ... claims CheckedOut; ... claims
SettleFolio`. The second left both of its event handlers stray. Now each reads as the one slice the board declares, with
the command's handler as its `handled by:` and the event handlers as its additional entry points, which is what
`describe-event-model` shows straight after `scaffold` writes the two handlers. A command that two automations issue, or
that a `Command<C>()` slice declared beside the automation handles, is left to the other joins: the scaffold writes its
handler for that slice, not for the automation.

An automation may also pass a message of its own between its handlers on the way to its command <Badge type="tip" text="7.3" />.
When the automation declares that message with `Publishes<M>()`, the handler of the event that publishes `M` is claimed, and
so is the handler of `M`, as long as it issues the command (passing on nothing but the automation's own messages, such as a
delayed retry of `M`) or publishes nothing the code can read, and appends no events of its own:

```cs
// FolioMailerHandler.Handle(FolioSettled) returns MailFolio;
// MailFolioHandler.Handle(MailFolio) returns RecordFolioSent, or MailFolio again 15 minutes later;
// RecordFolioSentHandler.Handle(RecordFolioSent) decides
model.Automation("FolioMailer")
    .On<FolioSettled>()
    .Command<RecordFolioSent>()
    .Decides<FolioSentDecision>().ByTag<BookingId>(nameof(RecordFolioSent.BookingId))
    .Emits<FolioSent>().TaggedBy<BookingId>()
    .Publishes<MailFolio>();
```

Before 7.3 both mailer handlers were left as `(no chapter)` slices.

A declared `Query<T>()` over HTTP also joins the GET at its route <Badge type="tip" text="7.2" />. `Query<CartItems>()` is
named `GetCartItems`, and the endpoint `scaffold` writes for it is a GET at `/api/cart-items/{id}`, which Wolverine.HTTP
derives as the slice `GET /api/cart-items/{id}`. What that GET returns may be a wrapper, `StreamAggregate<CartItems>`, so
the join on what a Query reads cannot see it. The export now also compares routes. A Query's route is the one it
declares, on its trigger or as its name (`Query<T>("GET /api/cart-items/{id}")`). When it declares none and is
triggered by `TriggerKind.Http` or `TriggerKind.Human`, its route is the one `scaffold` gives the endpoint,
`/api/{read-model}/{id}`. A derived GET at that route is the Query's own slice and takes the declared name. Case, a
trailing slash and the names and constraints of route parameters do not matter (`{id}` matches `{cartId:guid}`). So
`describe-event-model` shows one `GetCartItems` slice for the declaration and its endpoint, and a second `scaffold`
plans nothing for it, where it used to plan a second GET on the same route. The same guards apply: a route two
Queries share identifies neither.

### One message, several modules

In a modular monolith, every module's handler of the same message is
its own chain, and each gets its own slice. A message with a single handler keeps its bare name; a message with
several gets one slice per handler, named for its **domain** -- `OrderPlaced (Billing)`, `OrderPlaced (Shipping)` -- 
or, when no domain is declared, for its handler type: `OrderPlaced (MyApp.Billing.OrderPlacedHandler)`.

A module is a domain, and membership is **declared, never inferred** -- Wolverine never guesses a module from a
namespace or an assembly on its own. Declare it on the handler or endpoint, or as a policy on a declared model:

```cs
[Domain("Billing")]
public class OrderPlacedHandler
{
    public InvoiceRequested Handle(OrderPlaced e) => new(e.OrderId);
}

services.AddEventModel("Orders", model =>
{
    model.Domain("Shipping").IncludesNamespace("MyApp.Shipping");
    model.Domain("Billing").Includes(typeof(BillingModule).Assembly);
});
```

Every slice derived for such a handler carries that `Domain`, and a declaration that lost to a more specific one
 -- a namespace policy overridden by an attribute, say -- is called out as a hotspot on the slice rather than dropped.

### The slice next to the route

The assembled model is one picture of the whole service. A monitoring console often wants the other view -- 
walking the surface area endpoint by endpoint and asking "what does *this* one do?" -- so the derived slice is
also attached to the descriptor of the thing that starts it:

| Descriptor | Slot | What it carries |
| --- | --- | --- |
| `MessageHandlerDescriptor` | `EventModel` | the handler chain's slice (GH-3988) |
| `GrpcRpcDescriptor` | `EventModel` | the slice of the message the RPC forwards to the bus, with the RPC as its trigger (GH-4000) |

Both slots are nullable and additive on the wire, and both are *the same slice* the assembled model carries -- 
derived once, by the same code, so the two cannot drift.

Because an RPC's generated wrapper forwards its request to the bus, the slice on a `GrpcRpcDescriptor` is the
forwarded message's whole slice -- handler, aggregates, emitted events, cascaded messages -- not merely a note
that something was published. When nothing in the process handles that message, the slice is trigger-only: there
is still a boundary worth rendering. And where two RPCs forward the *same* message, each descriptor names its own
RPC as the trigger, while the assembled model -- which folds a message into one slice -- can only name the first.

### Naming the external system on an endpoint

The *edge* of a translation slice is derived -- a listener that receives from, or a subscriber that publishes to,
something outside your application *is* the external-system boundary -- but the **name** of that system is the one
thing code cannot say. Declare it on the endpoint, never in the event-model overlay:

```cs
opts.ListenToRabbitQueue("stripe-events")
    .ExternalSystem("Stripe")
    .DefaultIncomingMessage<StripeChargeSucceeded>();

opts.PublishMessage<IssueStripeRefund>()
    .ToRabbitQueue("stripe-refunds")
    .ExternalSystem("Stripe");
```

`.ExternalSystem("...")` is available on every listener and subscriber configuration. The name flows out through
the endpoint's `EndpointDescriptor.ExternalSystem` in the capabilities snapshot, and the Event Model attaches a
**Stripe** external-system element -- inbound -- to the slice the listener triggers (a handler stuck to that
listener, or the handler of its `DefaultIncomingMessage<T>()`), which makes that slice a `Translation` slice
triggered `External`; a named listener bound to no slice still renders as a trigger-only boundary.
From 7.2 a listener a broker's `UseConventionalRouting()` created for a message (RabbitMQ, Azure Service Bus, SQS, GCP
Pub/Sub) binds to that message's slice the same way: it is the slice's inbound edge, and with
`.ExternalSystem("...")` set through the convention's `ConfigureListeners(...)` it makes the slice a `Translation`. On the outbound
side, every slice whose published messages or emitted events the named endpoint subscribes to gets the system on
its far end (a pure relay becomes a `Translation` slice; a command slice that also notifies Stripe stays a command
slice).

## Scaffolding Declared Slices <Badge type="tip" text="7.0" />

Once a model is declared over stub types, the `scaffold` command writes an implementation skeleton for every slice
that is declared but has **no code behind it yet** -- something only the running application can tell, because it
takes the declared model and the derived chains assembled together:

```bash
dotnet run -- scaffold                         # write into the current directory
dotnet run -- scaffold --output ./src/MyApp    # somewhere else
dotnet run -- scaffold --dry-run               # report only
dotnet run -- scaffold --json                  # the plan as JSON, every notice with a stable code
dotnet run -- scaffold --strong-typed-ids      # a strong-typed id for every aggregate
dotnet run -- scaffold --documents immutable   # the aggregates and views it declares are records
```

See [Declaring the Model in Code](https://shared-libs.jasperfx.net/event-modeling/declaring) in the JasperFx
documentation for how to write the stub model this command needs.

**What counts as code behind a slice** <Badge type="tip" text="7.2" />: a message handler, an HTTP endpoint or gRPC
service for its command or trigger, or a registered projection of its view. An endpoint is not: a listener that
receives the slice's command (`ListenToKafkaTopic("...").ReceiveRawJson<T>()`, `DefaultIncomingMessage<T>()`), the
`.ExternalSystem("...")` it names, and the translation slice Wolverine derives from them fold into the declared slice
and give it its trigger and external system, but the slice stays declared-only until its handler exists. So a
translation whose listener you wire before you write its handler is still scaffolded: its handler skeleton, its pending
specification and, with `--pending-specs`, its [raw-JSON contract test](#a-raw-json-contract-test-per-translation).
The [EM Spec export](#writing-the-model-as-em-spec-json) reads `Done` off the same rule.

<!-- Jeremy to review -->
| Flag | What it does |
| --- | --- |
| `-o`, `--output <dir>` | The directory the skeletons are written under, beside the chapter's own types, or in `Features/{Chapter}/` when none of them has a source file yet; the current directory by default |
| `-n`, `--namespace <ns>` | The root namespace of the scaffolded code; the application assembly's name by default. A slice with a chapter goes in `{root}.{Chapter}` |
| `--name <model>` | Which of the application's Event Models to scaffold, when it hosts more than one. It has no short form: `-n` is `--namespace` (GH-6421) |
| `-d`, `--dry-run` | Report what would be written without writing anything |
| `--json` | Write the plan to standard output as JSON, every file and every notice with a stable code, instead of the text report. Standard output carries the JSON alone: the host's console logging, and anything else written to the console while the host is built, goes to standard error <Badge type="tip" text="7.2" /> |
| `-s`, `--strong-typed-ids` | Give every aggregate a strong-typed identity, unless the model declares one with `IdentifiedBy<TId>()` or the aggregate class already has one |
| `--pending-specs` | Also write a pending specification per declared-only slice and per declared refusal. See [Pending specifications for declared slices](#pending-specifications-for-declared-slices) |
| `--specs-out <dir>` | With `--pending-specs`, where the specification files go |
| `--specs-namespace <ns>` | With `--pending-specs`, the specifications' root namespace |
| `--documents mutable\|immutable` | The shape of the aggregates and views the scaffold declares itself: `mutable` (the default), a class with settable properties and `void Apply(E e)` methods that change it; or `immutable`, a record built by a static `Create(E e)` from the event that starts its stream and folded by `Apply(E e)` methods that return a copy with a `with` expression -- more allocations, and no state ever changed in place. An application that always wants one says so once, `[assembly: ScaffoldDocuments(ScaffoldDocuments.Immutable)]` (in `Wolverine.Configuration.EventModeling.Scaffolding`); the flag wins over it. An aggregate or view that already exists keeps its own shape, a record its `with` copies and a class its `void Apply`, with a `document-keeps-its-shape` warning when the flag or the attribute asks for the other <Badge type="tip" text="7.2" /> |

Like `event-model`, `scaffold` builds the host without starting it.

Each slice is written to its own file, and one model has one layout <Badge type="tip" text="7.2" />: a handler whose
command already exists is added to the command's file, and a new file goes in the folder and namespace where the
slice's chapter already keeps its types -- the slice's own command, aggregate, view or decider first, then any of
those a slice of the same chapter declares, found through the source file that declares it. Only when none of them has
a source file yet does it fall back to a folder and namespace per chapter, `Features/Scheduling/ConfirmAppointment.cs`
in `MyApp.Scheduling` (or `Features/` and the root namespace for a slice with no chapter), the layout
`critterstack import-event-model` writes. Events and messages never decide where a file goes, nor do the views a
slice reads: they may be another chapter's or module's. An automation whose own name is the file of the command
it issues gets a file named for its event's handler instead (`PriceChangedHandler.cs`). A chapter may share its name
with a type the code names, the chapter `Cart` beside the aggregate `Cart` <Badge type="tip" text="7.2" />. Inside
`MyApp.Cart`, or in any chapter beside it, a bare `Cart` would mean the namespace and not compile (CS0118), so the
scaffold writes that type `global::`-qualified there (`global::MyApp.Carts.Cart`). It qualifies only names that
collide; everything else is written as before. Skeletons are always in Wolverine's store-agnostic style, so the same
code runs on the in-memory prototyping store, Marten, Polecat or Fisher:

| Declared slice | Skeleton |
| --- | --- |
| `Command` triggered by `TriggerKind.Http` | a Wolverine.HTTP endpoint with a `[WolverinePost]` method, and a `Validate` only when the slice declares a refusal <Badge type="tip" text="7.2" />. `[EmptyResponse]` only where the first return would otherwise be the response body, a single event: an `EventsToAppend`, `OutgoingMessages`, `StartStream` or other side effect first answers 204 by itself (GH-6647), so it gets no attribute <Badge type="tip" text="7.2" /> |
| `Command` triggered by `TriggerKind.MessageHandler` | a message handler |
| `Automation` with `On<T>()` | a message handler for `T`, returning the command it issues as `OutgoingMessages`, in the automation's own file in its chapter, `Features/{Chapter}/{Automation}.cs` <Badge type="tip" text="7.0" /> <!-- Jeremy to review --> |
| `Automation` with `On<T>()` and `Command<TCommand>()` that decides: `.Against<A>()`, `.StartsStream<A>()`, `.DeciderModel<D>()` or `.Emits<E>()` <Badge type="tip" text="7.2" /> | two handlers in the automation's file. `{T}Handler`, named for the event, whose `Handle(T)` returns `IEnumerable<TCommand>`: one command per item on the automation's to-do list, each cascaded, because an event fans out (a price change touches every cart holding the product). It takes no `[WriteModel]`, since the event need not identify the stream, and what it `Reads<V>()` is a TODO. When `T` carries the id of the one `A` the command decides against and the automation reads nothing but documents keyed by a member of `T` (`Reads<V, T>(x => x.CartId)`), there is at most one command to issue, so `Handle(T)` returns `TCommand?` instead, null for none. <Badge type="tip" text="7.2" /> And `{TCommand}Handler`, whose `Handle(TCommand, [WriteModel] A)` decides exactly as a command slice's handler would, with a guard per declared refusal. The event's handler is named for the automation instead, `{Automation}AutomationHandler`, when it reacts to several events, and with a `trigger-handler-named-for-automation` notice when the application already has a type named `{T}Handler` or another such automation reacts to the same event. The command's handler goes into the file that declares `TCommand` when there is one, and is not written at all when another slice handles `TCommand` |
| `Translation` with `.Command<T>()` <Badge type="tip" text="7.2" /> | a message handler of the external message `T`. A translation records what the other system reports, as reported, so one that appends to a single aggregate's stream and declares no refusal never reads the aggregate: it takes no `[WriteModel]` and returns `Storage.AppendEvents<T>(id, ...)`, an `AppendEvents<T>` that appends without loading anything and starts the stream when it is missing, with the stream id the message carries: `public static AppendEvents<Product> Handle(ExternalInventoryChanged command)`, then `return Storage.AppendEvents<Product>(command.ProductId, new InventoryChanged(...));`. A comment says there is no optimistic concurrency check, and to take `[WriteModel] T` or `[WriteAggregate]` instead if the decision needs one. Its pending specification arranges no stream nothing starts, and an aggregate only such translations write to gets no `stream-start-undeclared` warning <Badge type="tip" text="7.2" />. A translation that declares a refusal, appends a `StartsOrAppendsTo<T>()` stream's creation event, or whose message carries no stream id decides against what the slice declares, exactly as a command slice's handler would. The listener that brings `T` in from the external system is the application's wiring, so it is a `translation-listener` notice with the shape (`opts.ListenToKafkaTopic("...").ExternalSystem("...")`, or `ListenTo...` for your transport), never generated. The notice suggests no interop mapper: the system may be another Wolverine service sending Wolverine envelopes. When it is not, choose how its messages are read (`ReceiveRawJson<T>()`, CloudEvents, NServiceBus or MassTransit interop) before wiring the listener |
| `Query<T>()` triggered by `TriggerKind.Http` | a `[WolverineGet]` endpoint returning `T`, in a class named for what it reads (`CartItemsEndpoint`, GH-6621), returning it as one expression. An aggregate or a view the model projects from one stream, keyed by a Guid or a string, is streamed straight from the event store's JSON by the store's `StreamAggregate<T>` when the host's store is Marten, Polecat or Fisher: `public static StreamAggregate<CartItems> Get(Guid id, IDocumentSession session) => new(session, id);` (`IQuerySession` on Polecat and Fisher; Marten.AspNetCore's `StreamAggregate<T>` takes only an `IDocumentSession`, because it streams through `IEventStoreOperations`, which a query session does not have), which OpenAPI describes as a 200 with `T`'s schema and a 404, and which answers 404 for a stream that does not exist. It lives in the store's ASP.NET Core package: WolverineFx.Http.Marten brings Marten.AspNetCore, and an application on Polecat or Fisher that does not reference Polecat.AspNetCore or Fisher.AspNetCore gets a `reference-store-aspnetcore` notice <Badge type="tip" text="7.2" />. The endpoint writes the store's JSON, PascalCase by default on Marten where Wolverine's own responses are camelCase, so each one gets a `stream-response-casing` `WROTE` notice pointing at [JSON casing of streamed responses](/guide/http/marten#json-casing-of-streamed-responses); the scaffold configures neither serializer <Badge type="tip" text="7.2" />. With no store known, or a strong-typed or numeric key, `T` is read with `[ReadModel]` (`FetchLatest`, whatever its lifecycle) <Badge type="tip" text="7.2" />; a multi-stream view or any other document is read with `[Entity]`, at the slice's route (and route name) or `/api/{t}/{id}`. A slice named for its route, `Query<T>("GET /api/availability")`, gets that route <Badge type="tip" text="7.0" />, and when nothing in the route identifies `T` the endpoint takes no `[Entity]` but a TODO to query it, with a `read-without-identity` notice <!-- Jeremy to review --> |
| `Query<T>()` triggered by `TriggerKind.MessageHandler` or gRPC | a query handler returning `T`, for the declared query message or a stub that carries the id |
| `.Against<T>()` | a non-nullable `[WriteModel] T` parameter. Stream starts are never inferred: when no slice of the model declares `.StartsStream<T>()`, a `stream-start-undeclared` warning comes first in the report, naming the slice that most likely starts the stream, the one emitting `T`'s creation event (`CartCreated`) <Badge type="tip" text="7.2" />. Never on an automation's event that carries no id for the stream (`[Identity]`, `{T}Id` or `Id`): Wolverine would refuse the handler when it compiles it, so the handler gets a TODO to issue a command that carries the id instead, with a `trigger-without-stream-id` warning <Badge type="tip" text="7.2" /> |
| `.StartsStream<T>()` | a `StartStream` return built with `Storage.StartStream<T>(...)`, under the id the command carries by the rule the aggregate handler workflow reads a stream id with (`[Identity]`, `{T}Id`, `Id`): `AddItem(Guid CartId, ...)` starts the cart its caller named <Badge type="tip" text="7.2" />. A Guid-keyed stream whose command carries no id gets one minted in the handler, a sequential `Guid.CreateVersion7()` |
| `.StartsOrAppendsTo<T>()` (JasperFx 3.28) <Badge type="tip" text="7.2" /> | a slice that starts its stream when it is missing and appends to it when it exists, a cart that begins with its first item: a nullable `[WriteModel] T?` (an endpoint's `Validate` gets it nullable too) that starts the stream on the first append, with the creation events (`CartCreated`) first, and only when it is null: `if (cart is null) events += new CartCreated(...);` then `events += new ItemAdded(...);`. No `CreationResponse`, since the stream may exist. A translation that appends no creation event reads nothing of the aggregate, so it appends with `Storage.AppendEvents<T>` instead (see `Translation`) <Badge type="tip" text="7.2" />. `--pending-specs` writes two specifications, one starting the stream and one onto a stream that exists, and `describe-event-model` says `starts or appends to: the Cart stream` |
| `model.ForAggregate<T>()` default | the same as `.Against<T>()` on every command that declares no aggregate of its own |
| `.Against<T>()`, `.StartsStream<T>()` or `.StartsOrAppendsTo<T>()` on a Command slice, where `T` is an `EventSourcedActor` <Badge type="tip" text="7.5" /> <!-- Jeremy to review --> | the actor decides, in its own mailbox on the node that owns it: a `Handle(TCommand)` method on the actor (`static Start(TCommand)` when the command starts its stream, `StartOrHandle(TCommand)` when it starts or appends to it) returning the events the actor appends, its refusals thrown, added to the actor's file as the missing `Apply` methods are, or given in an `actor-handler-by-hand` notice when the file is not found. An HTTP command gets an endpoint that cascades the command to the actor (sent after the endpoint finishes, through the outbox, not invoked) and answers 202 Accepted, `public static (Accepted, TCommand) Post(TCommand command) => (TypedResults.Accepted((string?)null), command);`, with no `[WriteModel]` and no `Validate`: the refusals are the actor's, so they never reach the caller. A message gets no handler of its own, because Wolverine routes it to the actor. An automation's command or a translation against an actor still gets the aggregate's handler, with a TODO and a `slice-on-actor` warning (GH-7024) |
| `.NoAggregate()` | a `StartStream` return built with `Storage.StartStream(id, ...)`, a stream with no aggregate type, and no warning |
| `.DeciderModel<T>()` | a `[DcbModel] T?` parameter fetched by a `Load` method returning an `EventTagQuery` over the command's strong-typed id members (a TODO when it has none), `T` getting `Apply` methods for what the slice emits, and a notice with the `opts.Events.RegisterTagType<TTag>()` lines to add. The parameter is nullable, because Wolverine passes null until an event matches the query; run against a host, the notice leaves out the tag types its event store registers already, and otherwise says to register them if you haven't already <Badge type="tip" text="7.0" /> <!-- Jeremy to review --> |
| `.Decides<T>().ByTag<TTag>(nameof(Command.Member))` <Badge type="tip" text="7.0" /> | the same, with `Load` written from the declared reads: `EventTagQuery.For(command.Member)` when the member is the tag, or `EventTagQuery.For(new TTag(command.Member))` when it is the plain value the tag wraps; `ByTag<TTag>()` with no member reads the member named like the tag. When the declared reads leave out a strong-typed id the command carries, `Load` is marked `[ReadsBoundaryBy(typeof(TTag), ...)]` with the tags it reads by <Badge type="tip" text="7.3" />, so `describe-event-model` doesn't read the boundary by the tag left out (see [When the code could read the boundary by a tag it doesn't use](#when-the-code-could-read-the-boundary-by-a-tag-it-doesn-t-use)). Over HTTP, `Load` comes first, `Validate` takes the model as `T?`, and the route attributes sit on `Post`. A `T` marked `[BoundaryAggregate]` is not advised to be registered as a live aggregation. `T` also gets `Apply` methods for the events its boundary reads <!-- Jeremy to review -->. Each tag of `Load` is narrowed with `AndEventsOfType<...>()` to the events the slice's declarations show it reads, and `T` gets `Apply` methods for those alone <Badge type="tip" text="7.2" />: what the slice appends, the events its examples arrange before the act (`GivenEvents` of `LinksToSpecification(...)` bodies), and the events a `T` that exists already applies, each only where it can carry the tag. One TODO above the query names every other event the model tags with each tag, for you to add where the decision needs it, and says how to declare them; a tag that nothing narrows reads every event carrying it, and the TODO says so. A read that names its own events is written as it says, with no TODO: `.ByTag<TTag>(...).Of<E1, E2>()` in the model (or `.Of("E1", "E2")`) narrows that tag of `Load` to exactly those events with `AndEventsOfType<E1, E2>()`, whichever tags the model says they carry <Badge type="tip" text="7.2" />. The declared narrowing wins over the rule above: when every read of `T` declares its events, `T` gets `Apply` methods for those events alone, not for what the slice appends, so the decider folds what its boundary reads and the derived model raises no boundary disagreement against it. A tag with no `.Of<...>()` beside one that has it keeps the rule above, and `T` then folds what the slice appends as well. `T` is marked `[BoundaryAggregate]` where the scaffold writes its `Apply` methods, as a new class or added to one declared ahead of it, which carries no attribute yet because an empty one is error `JFXEVT007`, so the source generator writes the evolver `[DcbModel]` fetches it with. The `register-dcb-tags` notice never advises registering `T` as a live single-stream aggregation <Badge type="tip" text="7.2" /> |
| `.Emits<T>()` | a `T` return when it is the slice's only event, since the command records it whenever it is accepted; `T?`, null to record nothing, only when the model has an example of the command recording nothing, a specification body with a `NothingEmitted()` outcome <Badge type="tip" text="7.2" />. Several events are an `EventsToAppend` return, built one event a line: `var events = new EventsToAppend(); events += new ItemAdded(...); return events;` <Badge type="tip" text="7.2" />. No `[Emits]`, because the source generator reads the events from the body |
| `.Reads<T, TMessage>(x => x.Key)` or `.Reads<T>("Key")` <Badge type="tip" text="7.2" /> | an `[Entity(nameof(TMessage.Key))] T?` parameter, loaded by the member the model keys the read with (JasperFx 3.27). Nullable, so a key that finds nothing passes a null rather than stopping the handler or answering 404: `[Entity]` reads `Required` off the parameter's nullability. On an automation that issues a command of its own, a read keyed by that command, `Reads<SubmittedCartData, PublishCart>(x => x.CartId)` (or keyed by name alone, which names the command), goes on the command's handler, which needs it to decide: `PublishCartHandler.Handle(PublishCart command, [WriteModel] Cart cart, [Entity(nameof(PublishCart.CartId))] SubmittedCartData? submittedCartData)`. A stub command gets the key as a member. Every other read, keyed by the event or not keyed at all (the automation's to-do list), stays on the event's handler <Badge type="tip" text="7.2" /> |
| `.Reads<T>()` / `.Produces<T>()` | an `[Entity] T` parameter / an `IStorageAction<T>` return. `[Entity]` is written only when the message carries a `{T}Id` (or a lone `Id`) to load it by, and a command declared by name is given one; an automation whose event identifies nothing gets a TODO to query its todo list instead, with a `read-without-identity` notice <Badge type="tip" text="7.0" /> <!-- Jeremy to review --> |
| an aggregate or view declared **by name** | a class with an `Apply` method per event it folds, each throwing `NotImplementedException` until it is filled in <Badge type="tip" text="7.2" />; with `--documents immutable`, a `public record T(Guid Id)` with a static `Create` for the event that starts its stream and an `Apply` returning `T` for every other event <Badge type="tip" text="7.2" /> |
| an aggregate or view that **already exists** | the `Apply` (or, for a record, `Create`) methods it is missing, added to the end of its class, each throwing with the shape to write in its message: `return this with { ... };` for a record's `Apply` |
| an aggregate no slice decides against <Badge type="tip" text="7.2" /> | when every slice on its stream is a translation that declares no refusal, recording what another system reports with `Storage.AppendEvents<T>` or `.StartsOrAppendsTo<T>()`, nothing ever reads its state, so it only names the stream: `public class Product { public Guid Id { get; set; } }` (`public record Product(Guid Id);` with `--documents immutable`) under a comment saying so, with no `Apply` methods that would copy what the views folding the same events (`Inventories`) hold already. One that already exists gets none added either. Either way an `aggregate-names-stream-only` notice says why. A command, automation or DCB decider on the stream, or a slice that starts it, keeps the `Apply` methods |
| an event that carries nothing to fold <Badge type="tip" text="7.2" /> | `Apply(CartCleared _)`: an event with no members, or only the id of its stream, which the store keys the aggregate or single-stream view by already, is a discard in every `Apply` written for it. A multi-stream view's `Apply` methods, which are on its projection, keep `e`, since it may group by any id an event carries, and so does an event declared by name, which has no members yet |
| a single-stream `View` <Badge type="tip" text="7.0" /> | an `EDIT` notice (`register-view-projection`) to register the view with the event store with the lifecycle the model declares, `View<T>().Inline()`, `.Async()` or `.Live()` (JasperFx 3.27): `opts.Projections.Snapshot<T>(SnapshotLifecycle.Inline)` or `(SnapshotLifecycle.Async)`, and for a live view `opts.Projections.LiveStreamAggregation<T>()` and nothing more. With nothing declared, Inline when an automation of the model `Reads<T>()` the view, since it must be current in the transaction that appends the events, else Async <Badge type="tip" text="7.2" />; and a live aggregation, `opts.Projections.LiveStreamAggregation<T>()`, when nothing reads the view but `GET` endpoints the scaffold writes with `StreamAggregate<T>`. That endpoint fetches the stream's latest state itself (Marten and Polecat read a stored Inline snapshot through `FetchLatest` when there is one, Fisher aggregates live), so a view read only through it needs no snapshot, and the notice says so <Badge type="tip" text="7.2" />; the slice stays declared-only until a projection of the view is registered, so the notice comes back on every run until then. A `View` that declares neither and folds only events DCB slices append is a multi-stream view instead, with an `IdentityFromTag<TTag>()` hint <!-- Jeremy to review -->. When every event it folds carries one tag, the hint and the notice also offer the store's `SingleTagProjection<TView, TTag>` (jasperfx#1420), one document per tag value, as the base class of the projection in place of its identity rules: `Marten.Events.Projections.SingleTagProjection<RoomAvailability, RoomNumber>`, from `Polecat.Projections` or `Fisher.Projections` on those stores <Badge type="tip" text="7.2" />. As a base class rather than registered bare, so the `Apply` methods the scaffold writes on the projection keep folding the view (GH-6720). A DCB slice is one that declares `.Decides<T>()`, whether or not its handler is written yet: once it is, the code derives the boundary model `T` as the slice's aggregate, and before 7.2 that was read as an aggregate stream, so the view got the `Snapshot<T>()` advice (GH-6713) <Badge type="tip" text="7.2" /> |
| a `View` that declares its projection, `.Projects<TProjection>()` <Badge type="tip" text="7.2" /> | an `EDIT` notice (`register-declared-projection`) to register that projection with the event store, with the view's lifecycle as above: `opts.Projections.Add(new TProjection(), ProjectionLifecycle.Async)`, or `Inline` when an automation reads the view. Neither a snapshot of the view nor `Apply` methods on it, because the projection folds the events. Once the projection is registered, under any name, the slice is implemented and the scaffold says nothing more about it |
| a multi-stream `View`, declared `.AsMultiStream()` or folding only events DCB slices append <Badge type="tip" text="7.2" /> | a `{View}Projection` class deriving from the store's multi-stream projection, with the identity rules to write as TODOs and an `Apply` method per event the view folds, each throwing until it is filled in: `public void Apply(RoomBooked e, CleaningSchedule cleaningSchedule)`, or for a record view a `Create` from the first event and `Apply` methods returning the new view. The view itself gets **no** `Apply` methods: the projection folds it, and before 7.2 the scaffold put throwing stubs on the view as well, which were dead code once the projection was filled in (GH-6720). An event an existing view already applies itself is left to the view. With no store known the projection is not written, and the `write-multi-stream-projection` notice lists the `Apply` methods to give it |
| a `View` whose projection class the application has already, `{View}Projection`, not registered yet <Badge type="tip" text="7.2" /> | an `EDIT` notice (`register-existing-projection`) to register that class, `opts.Projections.Add(new CleaningScheduleProjection(), ProjectionLifecycle.Async)` (`Inline` when an automation reads the view), and nothing written. A class counts when it derives from or implements a store projection type (an `EventProjection`, a batch `IProjection`, a `MultiStreamProjection` or `SingleTagProjection`) or declares fold methods of its own; the view gets no `Apply` methods, and no snapshot is advised. When the class folds by event type (`Apply`, `Create`, `Project`) and misses an event the view consumes, the notice names it and the `Apply` to add to the class; one that folds with `Evolve` or a batch `ApplyAsync` is taken as folding everything. Once registered, the model joins it to the view (GH-6713) and the scaffold says nothing more |
| a `View` joined to no projection, while the event store registers projections that name no document they write <Badge type="tip" text="7.2" /> | a `declare-view-projection` `EDIT` notice before the registration advice, naming those projections: if one of them builds the view, declare it on the view, `model.View<T>().Projects<TProjection>()`, or name the document at registration, `asyncConfiguration: x => x.DeleteViewTypeOnTeardown<T>()`, and the advice to register the view as a projection of its own does not apply. A projection the model already joins to a view is not named |
| any other role declared **by name** | a `public record` stub to give fields |
| `--strong-typed-ids`, or `model.Aggregate<T>().IdentifiedBy<TId>()` | a `public readonly record struct TId(Guid Value) : IParsable<TId>` with a `System.Text.Json` converter that writes the bare Guid, threaded through the aggregate's `Id`, its commands, stream starts and queries; a declared identity wins over the flag, an aggregate class that already exists keeps its own `Id` (with a notice), and a `string` identity, a stream keyed by a string, is a key the command carries. With neither a declared identity nor an aggregate class with an `Id`, an event store configured with `StreamIdentity.AsString` keys the stream by a string too, ahead of the flag (with a `store-keys-streams-by-string` notice when the flag is on) <Badge type="tip" text="7.2" />. A stream start reads the key from the member the aggregate handler workflow reads a stream id from at runtime: `[Identity]`, then `{Aggregate}Id`, then `Id`, each only when its type is the stream id's, then the one member of the stream's strong-typed id, found by its type even before the aggregate class is written. A command with none of them gets a TODO and a `missing-stream-id-member` warning |
| a command or event declared **by name** | a command stub carries the stream it identifies as `Id`, or `{Aggregate}Id` each when it identifies several; an event carries ids only in a multi-stream or DCB slice |
| `.Refuses("Course is full")` <Badge type="tip" text="7.0" /> | one guard per reason in the handler skeleton, the message in place: in an HTTP endpoint's `public static IEnumerable<string> Validate(...)`, `if (courseIsFull) yield return "Course is full";`, which Wolverine.HTTP answers with a 400 `ProblemDetails` carrying the messages in its `errors` <Badge type="tip" text="7.2" />; in a message handler's `Handle`, `if (courseIsFull) throw new InvalidOperationException("Course is full");`. A command only an automation issues -- `Automation(...).Command<T>()`, which no endpoint, person, external system or command slice issues too -- records nothing instead of throwing: the automation read its to-do list before the command ran, so a guard that holds is a race with whatever changed since (the cart was submitted in between), and a throw would only put the message in the error queue. Its guard returns nothing to append, `if (theCartHasAlreadyBeenSubmitted) return null;` (the single event return becomes `T?`), `return [];` for an `EventsToAppend`, `return ([], []);` with `OutgoingMessages`, under a comment saying why, and the refusal's pending specification expects no events <Badge type="tip" text="7.2" />. Each `courseIsFull` is a local set to `false` with a TODO, because the rule is the one thing the model cannot say The endpoint's `Validate` takes the command, the aggregate and every document the endpoint loads with `[Entity]`, by the same type and name with no attribute, so a guard can see what the body sees (`Validate(AddItem command, Cart cart, Inventories? inventories)`) <Badge type="tip" text="7.2" />, except a document the slice also publishes (`.Publishes<SubmittedCartData>()`): the endpoint only passes it on, no guard decides on it, and its `[Entity]` on the endpoint answers 404 already when it is required and missing, so `RetryCartPublicationEndpoint.Validate(RetryCartPublication command, Cart cart)` takes the command and the aggregate alone <Badge type="tip" text="7.2" /> |

An automation that reacts to an event the application appends itself (one another slice of the model `.Emits<T>()`)
runs only when the event store forwards appended events to Wolverine handlers: `m.UseFastEventForwarding = true` inside
`IntegrateWithWolverine(...)`, or a subscription (`PublishEventsToWolverine(...)`). When the host's event store integration
does not forward, the report says so with one `forward-trigger-event` EDIT notice naming each such event, the slice that
appends it and the automation that reacts to it <Badge type="tip" text="7.2" />. The automation's pending specification
acts with the event itself and passes either way; a specification that acts on the slice appending the event (posting
the command, or publishing the external message) is the one that proves the wiring. An event the automation consumes from
an external system, `.On<T>().External("...")`, arrives on a listener and needs no forwarding.

Every placeholder throws `NotImplementedException` -- handler and endpoint bodies, and `Apply` and `Create` methods
too <Badge type="tip" text="7.2" /> -- with the shape to write in its message
(`TODO: AddItem -- var events = new EventsToAppend(); events += new ItemAdded(...); return events;`), so a slice nobody has filled in yet never stops
the rest of the application compiling, and a specification over it fails loudly instead of reading back defaults. An
event that records a failure (`CartPublicationFailed`) is named in the message as the alternative to the success,
never appended beside it. Each decision the model leaves open is one short TODO comment: a guard, a read nothing
identifies, a member a stream needs. Nothing else is commented, and no file carries a banner; a file leaves out the
usings the application's `ImplicitUsings` brings in already, and names `Wolverine` only when it uses
`OutgoingMessages`. A guard is written only for a refusal the slice declares with
`Refuses("...")` (GH-6006): the generated specification's `ThenRefusedWith("Course is full")` then binds to the
message `Validate` yields (one of the 400 `ProblemDetails`' `errors`) or the exception message on day one, and you replace the `false` with the rule. Guards go only
into a skeleton the command writes; an existing handler is never touched, and the `refusal-guards` notice says how
many were written and for which reasons.

The command **never overwrites a file**. An implemented slice is not declared-only, so running it again is a no-op,
and a file that already exists is reported and left alone. The report is one line per slice, written to be acted on
by a person or an agent:

```
WROTE Features/Scheduling/ConfirmAppointment.cs -- ConfirmAppointment: scaffolded.
WROTE Features/Scheduling/ConfirmAppointment.cs -- ConfirmAppointment: 1 guard(s) written for the declared refusals "Appointment is already confirmed" -- each refuses with its message in place, yielded by Validate, which Wolverine.HTTP answers with a 400 ProblemDetails; the rule behind each is a TODO.
EDIT src/Domain/Appointment.cs -- MyApp.Appointment (aggregate): the aggregate already exists, so it was not rewritten. Add these methods to it by hand: public void Apply(AppointmentConfirmed e).
UNKNOWN BookAppointment: trigger Unknown -- no HTTP endpoint, message handler or gRPC service handles BookAppointmentRequest yet, and the declaration does not say which it will be. Declare .TriggeredBy(TriggerKind.Http) or .TriggeredBy(TriggerKind.MessageHandler) and run the scaffold again.
```

A stub type that already exists -- an aggregate or a view -- is never rewritten: `EDIT` names the file it is declared in
and the exact `Apply` methods it is missing. And a command slice whose trigger neither the declaration nor the code
reveals is reported as `UNKNOWN` rather than guessed.

### A DCB boundary the model narrows <Badge type="tip" text="7.2" />

With JasperFx 3.30, a DCB read in the model can name the events it selects: `.Of<...>()` after a `.ByTag<...>(...)`.
The scaffold writes `Load` from exactly that set, and gives the decider `Apply` methods for those events alone. From
this declaration:

```cs
model.Command<BookRoom>().TriggeredBy(TriggerKind.MessageHandler)
    .Decides("BookRoomDecision")
    .ByTag<RoomNumber>(nameof(BookRoom.RoomNumber)).Of<RoomAdded, RoomBooked, CheckedOut>()
    .ByTag<GuestEmail>(nameof(BookRoom.Email)).Of<Registered>()
    .Emits<RoomBooked>().TaggedBy<BookingId>().TaggedBy<RoomNumber>();
```

`scaffold` writes the handler's `Load` with no TODO above it:

```cs
public static EventTagQuery Load(BookRoom command)
{
    return EventTagQuery
        .For(command.RoomNumber).AndEventsOfType<RoomAdded, RoomBooked, CheckedOut>()
        .Or(command.Email).AndEventsOfType<Registered>();
}
```

`BookRoomDecision` gets `Apply(RoomAdded)`, `Apply(RoomBooked)`, `Apply(CheckedOut)` and
`Apply(Registered)`, and nothing for the other events the model tags with the room, such as `RoomReadied`. The
declared set wins even over what the slice appends: with `.Of<RoomAdded, CheckedOut>()` the decider gets no
`Apply(RoomBooked)`, because its boundary never reads one. The decider then folds what its boundary reads, so once
the handler exists `describe-event-model` raises no
[boundary disagreement](#which-events-a-boundary-reads) for the slice.

#### The decider needs no `[BoundaryAggregate]` <Badge type="tip" text="7.4" />

From Wolverine 7.4 (on JasperFx 3.36), the scaffold no longer puts `[BoundaryAggregate]` on a DCB decider it writes or
gives `Apply` methods. The JasperFx.Events source generator infers the decider a boundary model from the scaffolded
handler's `[DcbModel]` parameter and writes its evolver. The one exception is a decider that already exists in another
assembly than the application's. The generator can't see the `[DcbModel]` use from there, so the scaffold still marks
that decider `[BoundaryAggregate]` where it adds the `Apply` methods, and its notice says why. Either way, the register
notice never advises registering the decider as a live single-stream aggregation.

A tag with no `.Of<...>()` is narrowed by the GH-6714 rule in the table above. Its TODO names the events left out
and suggests `.Decides<T>().ByTag<TTag>(...).Of<E1, E2>()` to declare them. Before 7.2 that TODO said the model
couldn't declare a read's events.

### Delivery and ordering notices <Badge type="tip" text="7.2" />

<!-- Jeremy to review -->
For every [declared delivery guarantee or ordering](#delivery-guarantees-and-ordering) an observed endpoint does not meet,
the scaffold prints a `⚠ WARN` notice with the exact configuration line that would meet it and the endpoint it goes on,
`delivery-not-met` or `ordering-not-met` in `--json`:

```
⚠ WARN CartPublished: to deliver CartPublished AtLeastOnce, the sender needs .UseDurableOutbox() on the subscriber rule that sends it to rabbitmq://queue/carts, or opts.Policies.UseDurableOutboxOnAllSendingEndpoints(); the durable outbox is a choice to make with your team, not a default. The scaffold changes no configuration.
⚠ WARN CartPublished: to deliver CartPublished AtLeastOnce, the listener needs .UseDurableInbox() on the listener rabbitmq://queue/carts, or opts.Policies.UseDurableInboxOnAllListeners(); on a broker that redelivers what is not acknowledged, .ProcessInline() also keeps it, since it acknowledges only after handling. Either is a choice to make with your team, not a default. The scaffold changes no configuration.
⚠ WARN CartPublished: to keep CartPublished sequential, the local queue local://shopping.cartpublished/ needs opts.LocalQueue("shopping.cartpublished").Sequential(). The scaffold changes no configuration.
```

The notices only advise. The scaffold never changes configuration, and the durable outbox and inbox in particular are
per-route choices to discuss with the team, never defaults
([What it means for Wolverine](https://shared-libs.jasperfx.net/event-modeling/declaring.html#what-it-means-for-wolverine)
in the JasperFx documentation). The lines it names:

| Declared | Not met by | The line |
| --- | --- | --- |
| `AtLeastOnce`, `EffectivelyOnce` | a sender | `.UseDurableOutbox()` on the subscriber rule, or `opts.Policies.UseDurableOutboxOnAllSendingEndpoints()` |
| `AtLeastOnce`, `EffectivelyOnce` | a buffered listener | `.UseDurableInbox()` on the listener, or `opts.Policies.UseDurableInboxOnAllListeners()`; on a broker that redelivers what isn't acknowledged, `.ProcessInline()` too |
| `AtLeastOnce`, `EffectivelyOnce` | an inline listener nothing redelivers to | `.UseDurableInbox()` on the listener, or `opts.Policies.UseDurableInboxOnAllListeners()` |
| `AtLeastOnce`, `EffectivelyOnce` | a local queue | `opts.LocalQueue("...").UseDurableInbox()`, or `opts.Policies.UseDurableLocalQueues()` |
| `AtLeastOnce`, `EffectivelyOnce` | a durable endpoint with no message store | message persistence, such as `opts.PersistMessagesWithPostgresql(...)` |
| `EffectivelyOnce` | an at-least-once listener that does not de-duplicate | `[Deduplicated]` on the handler, or `opts.Policies.RequireDeduplicationId(...)` |
| `AtMostOnce` | a sender | `.SendInline()` on the subscriber rule (a local queue never sends inline) |
| `AtMostOnce` | a durable listener | `.BufferedInMemory()`, which acknowledges on receipt, or `.ProcessInline()` where nothing redelivers to it |
| `AtMostOnce` | a listener that acknowledges after handling | `.BufferedInMemory()`; on Kafka, which commits only finished records in every mode, `.TailFromLatest()` |
| `AtMostOnce` | a listener that retries | no error policy that retries or requeues the message |

A declared `FireAndForget` never gets a notice: every configuration keeps it.
| `Sequential()` | a listener | `.Sequential()` (and `.ListenerCount(1)`), `opts.LocalQueue("...").Sequential()` for a local queue |
| `OrderedBy(key)` | a listener | `.PartitionProcessingByGroupId(PartitionSlots.Five)`, with `opts.MessagePartitioning.ByMessage<T>(x => x.Key.ToString())` |
| `OrderedBy(key)` | a Kafka sender with no group id | `opts.MessagePartitioning.ByMessage<T>(x => x.Key.ToString())` |

### Inferred hints <Badge type="tip" text="7.0" />

A hint a definition marks with `.Inferred()` (JasperFx 3.19, jasperfx#1308) is a guess, usually one `critterstack
import-event-model` made from a board. `scaffold` still writes the slice exactly as the hint says, but the report says
so first, one `⚠ WARN` line per guess, under the code the import gives the same guess:

| Marked hint | Notice code |
| --- | --- |
| `.StartsStream<T>().Inferred()` | `inferred-stream-start` |
| `.Against<T>().Inferred()`, or `model.ForAggregate<T>().Inferred()` on a slice that takes the default | `inferred-against`, or `stream-start-unknown` when no slice in the model starts `T`'s stream, so whether this one does is the open question |
| More than one inferred `.Against<T>()`, or `.Decides<T>()` / `.DcbModel<T>()` marked | `several-streams`, once for the slice, beside the per-hint notices |
| `.Pattern(...)`, or the opener itself, marked | `inferred-pattern` |
| `.TriggeredBy(...)` marked | `inferred-trigger` |

```
⚠ WARN ConfirmAppointment: 'decides against Appointment' is marked .Inferred() on the model: a guess, not a decision. It was taken as declared. Decide it, then delete .Inferred().
WROTE Features/Scheduling/ConfirmAppointment.cs -- ConfirmAppointment: scaffolded.
```

The handler skeleton names the guess in a TODO above the shape of the decision, so it is in the file as well as in the
report:

```csharp
// TODO: inferred: decides against Appointment -- a guess on the model. Decide it, then delete .Inferred()
throw new NotImplementedException("TODO: ConfirmAppointment -- return new AppointmentConfirmed(...);");
```

With `--json` each notice carries its `code` and `kind: Warning`. When the code already agrees with a guess, the message
says so, but the notice stays until the marker is deleted, because a skeleton `scaffold` wrote from the guess is the
guess read back. A pending specification `--pending-specs` writes for the slice carries the same TODO lines.

### Pending specifications for declared slices <Badge type="tip" text="7.0" />

A slice declared in code with no board behind it has no specification until somebody writes one, so nothing says it
is uncovered. `--pending-specs` writes the skeletons while it scaffolds: one pending
[WolverineFx.Bobcat](/guide/testing-with-bobcat) specification for every declared-only slice, and one more for every
refusal the slice declares with `Refuses("...")`. It is opt-in, and it needs the `WolverineFx.Bobcat.EventModel`
package in the application, which is where the specification writer lives; without the flag `scaffold` writes exactly
what it always has, and without the package the flag is refused before anything is written.

```bash
dotnet run -- scaffold --pending-specs                              # into ../MyApp.Specs, namespace MyApp.Specs
dotnet run -- scaffold --pending-specs --specs-out ./tests/Specs    # somewhere else
dotnet run -- scaffold --pending-specs --specs-namespace MyApp.Behaviour
dotnet run -- scaffold --pending-specs --dry-run                    # report only
```

The spec directory and namespace are resolved the way [`write-specs`](#writing-specifications-from-a-board) resolves
`--specs-out` and `--specs-namespace`: a sibling of `--output` named for the spec namespace, which is the root
namespace plus `.Specs`. The spec project around the specifications (the `.csproj`, `global.json`, `TestSupport.cs`
and `GlobalUsings.cs`) is written when the directory has none, as `write-specs` writes it, without a banner on any of
them <Badge type="tip" text="7.2" />. The `.csproj` keeps every package version in a property beside
`BobcatVersion` -- `XunitV3Version`, `AlbaVersion`, `MicrosoftNETTestSdkVersion`, `XunitRunnerVisualStudioVersion` --
each set only when nothing else sets it, so a `Directory.Build.props` wins. The scaffold adds the spec project to the
solution (`dotnet sln add` for an `.sln`; an `.slnx` is edited in place, beside the application's project) rather than
saying how. When the application listens to or publishes on a broker, `TestSupport.cs` still stubs it out with
`DisableAllExternalWolverineTransports()`, with a comment above the call saying when to remove it, and the report says
so too. When no broker is in use yet but the Event Model declares external systems (`.ExternalSystem("Inventory system", ...)`,
whose listener a translation's notice asks you to wire after the scaffold), the comment names those systems instead, as a
sentence would: "talks to the inventory system", "the inventory and pricing systems", "the inventory, pricing, and order
systems" <Badge type="tip" text="7.2" />. A host that fails to start fails every specification with
`The application did not start: ...`, the startup exception's own message, with the exception inside it, and
`AppFixture.DisposeAsync` disposes the host only when it started. It used to dispose the host it never built, so every
specification reported a `NullReferenceException` from `DisposeAsync` and the cause was only in the log
<Badge type="tip" text="7.2" />.

For a command slice declared `.Command<ConfirmAppointment>().Against<Appointment>().Emits<AppointmentConfirmed>()`
with two `Refuses(...)` reasons, that is three specifications:

```csharp
[BobcatFeature("ConfirmAppointment")]
[BobcatSlice(SliceType = typeof(ConfirmAppointment))]
public class confirm_appointment_specs(AppFixture app) : ClinicSpec(app)
{
    [BobcatSpec(Pending = true)]
    public async Task confirm_appointment()
    {
        var theAppointment = Guid.CreateVersion7();

        await GivenEvents<Appointment>(theAppointment, Booked(theAppointment));

        await WhenReceived(Specify<ConfirmAppointment>());

        ThenEvents(typeof(AppointmentConfirmed));
    }

    [BobcatSpec(Pending = true)]
    public async Task appointment_is_already_confirmed()
    {
        // TODO: the events that make this refusal true

        var theAppointment = Guid.CreateVersion7();

        await GivenEvents<Appointment>(theAppointment, Booked(theAppointment));

        await WhenReceived(Specify<ConfirmAppointment>());

        ThenRefusedWith("Appointment is already confirmed");
        ThenNoEvents();
    }

    // ... and the_slot_has_been_taken(), the same shape for the second reason
}
```

The specifications come out of the same writer `write-specs` uses, over the model instead of a board's examples, so
each pattern gets the shape that command gives it:

| Declared slice | Pending specification |
| --- | --- |
| A command | The act the skeleton takes: `WhenPosted(Specify<T>(), "/api/...")` at the endpoint's route when the slice is `TriggeredBy(TriggerKind.Http)` and the application maps Wolverine.HTTP endpoints, otherwise `WhenReceived(Specify<T>())`. Then `ThenEvents(typeof(E), ...)` for the events it declares, `ThenMessageSent<M>()` for what it publishes, and `ThenTheActSucceeded()` with `ThenNoEvents()` when it declares neither |
| `.StartsStream<T>()` | Nothing is given; the events are expected with `ThenStreamIsStartedWithEvents<T>(...)` |
| `.StartsOrAppendsTo<T>()` <Badge type="tip" text="7.2" /> | Two specifications. The first gives nothing and expects every declared event with `ThenStreamIsStartedWithEvents<T>(...)`. The second, named `... to an existing T`, gives the stream's creation events with `GivenEvents<T>(id, ...)` and expects only the events that are not creation events with `ThenEvents(...)` |
| `.Against<T>()` | `GivenEvents<T>(id, ...)` with the events of the slices that declare `.StartsStream<T>()`, because the stream has to exist. When the model declares no slice that starts it, the specification arranges nothing and its TODO says to arrange the stream's events or declare the start; on the slice that most likely starts it, the one emitting the creation event, the TODO says to declare `.StartsStream<T>()` there <Badge type="tip" text="7.2" /> |
| An event that records a failure (`...Failed`, `...Rejected`, ...) <Badge type="tip" text="7.2" /> | One specification per outcome: the success expects the other events, and the failure event gets a specification of its own, named for it, with a TODO for what makes the slice fail |
| `.Refuses("...")` | One specification per reason, named for the reason: the same act, then `ThenRefusedWith("...")` -- or, for a command only an automation issues, whose guard records nothing rather than throwing, `ThenTheActSucceeded()` and `ThenNoEvents()` with a comment naming the refusal <Badge type="tip" text="7.2" /> -- which an HTTP endpoint satisfies with the reason anywhere in its 4xx `ProblemDetails` -- one of the `errors` an `IEnumerable<string>` `Validate` yields, or the detail -- and binds the reason to the model's refusal <Badge type="tip" text="7.2" />. These are the reasons the handler skeleton's guards refuse with. For an HTTP endpoint's `Validate`, a pending unit test per reason too, in `{Slice}ValidationTests.cs` beside the slice's specifications: plain xUnit, `{slice}_validation_tests`, each test skipped until its arrangement is written, building `Validate`'s arguments with `Specifications.Specify<T>().Build()` and asserting `Assert.Contains("...", Endpoint.Validate(...))` <Badge type="tip" text="7.2" />. The given is the model's example of that refusal, a specification body on the slice that refuses with the reason (`LinksToSpecification(identity, body)`), when it has one; otherwise the same given as the success and a `// TODO: the events that make this refusal true` <Badge type="tip" text="7.2" />. An example that arranges nothing arranges nothing, with no TODO <Badge type="tip" text="7.2" /> |
| An example that records nothing, a body whose only outcome is `NothingEmitted()` <Badge type="tip" text="7.2" /> | One specification per example, named for the example's scenario (`ArchiveItem/an item already removed is not archived` is `an_item_already_removed_is_not_archived`): the example's given, the same act, then `ThenTheActSucceeded()` and `ThenNoEvents()` |
| A stream the slice only reads <Badge type="tip" text="7.2" /> | An example that arranges events on a stream of no aggregate the slice declares (`Against<T>()`, `StartsStream<T>()`, `StartsOrAppendsTo<T>()`), the `Product` whose inventory an `AddItem` checks, arranges it with `GivenContext<Product>(id, ...)`, which the Event Model reads as a stream the slice looks up rather than one it decides against. The slice's own stream is arranged first, with `GivenEvents<Cart>(id, ...)`, and is the act's |
| A view | `GivenEvents` with the events it folds, each on the stream the model stores it on, then `ThenSingleReadModel<T>()` -- `FetchLatest` on the scenario's stream, whatever the view's lifecycle, a live aggregation included -- for a view projected from one stream <Badge type="tip" text="7.2" />, else `ThenReadModel<T>(id)` |
| An automation | `WhenReceived` of the event it reacts to, then what it emits and publishes. One that issues a command of its own, which decides (scaffolded as two handlers), expects the events from the act's cascade and the command it caused: `ThenCaused<E>()`, then `ThenMessageSent<TCommand>()` <Badge type="tip" text="7.2" />. What the command's own handler decides is specified on the command, as for a command slice: one specification per declared refusal and one per example that records nothing, each acting with `WhenReceived(Specify<TCommand>())` on the stream its example arranges. The event's handler may never issue the command in such a case, so its cascade could not show it <Badge type="tip" text="7.2" />. An example of the automation's to-do list, whose act is the event the automation reacts to and whose given is the read models it reads, as rows, acts on that event with the example's values, arranges each row with `GivenReadModel<V>(...)`, and expects the command it issues, `ThenMessageSent(Specify<TCommand>().With(...))`, or, when the example records nothing, `ThenTheActSucceeded()` and `ThenNoMessageSent<TCommand>()` <Badge type="tip" text="7.2" /> |
| A translation <Badge type="tip" text="7.2" /> | `WhenPublished` of the external message, as the external system sends it, then the events the handler records |
| A query | `WhenReading<T>` at the route the `[WolverineGet]` skeleton gets, addressed to the stream the specification arranges with the view's events (never `default`), and nothing asserted about events, since a read appends none; or `WhenReceived` of the query message |

A stream a specification arranges gets a local for its id: `var theAppointment = Guid.CreateVersion7();`, or a string
such as `var theCustomer = "customer-1";` when the application keys the stream by a string. That is read as
`scaffold` reads it for the handler: the `IdentifiedBy<TId>()` the model declares for the aggregate, else the `Id` of
the aggregate's class, with a strong-typed id over a string counting as a string, else the event store's own
`StreamIdentity`, so a store configured with `StreamIdentity.AsString` arranges a string.

A declaration has no values to give, so a specification of a slice with no examples names no value and no member.
The model's examples do have values, and a specification arranged from an example carries them
<Badge type="tip" text="7.2" />: the given events', the act's and the expected events'. An identity the example names
becomes one local, so every event and the act agree on it, `var theCart = Guid.CreateVersion7(); // "C1" in the model`.
Other values are written as the application's type declares the member, after the stream's
[Given factory](#one-given-vocabulary-per-aggregate) when the event is a given,
`ChangedInventory(theProduct).With(x => x.Inventory, 5)`, and as a partial object otherwise,
`Specify<InventoryChanged>().With(x => x.ProductId, theProduct).With(x => x.Inventory, 5)`. An event that leaves its
stream's identity out (`ItemAdded(ItemId: "I2")` after `CartCreated(CartId: "C1")`) goes on the stream the example names
elsewhere, never on a stream keyed by its other id. A value is kept only where the application's type has the member,
of a type the writer can state (a `Guid`, `string`, number, `bool`, `DateTimeOffset`, `DateTime`, `DateOnly`, `TimeOnly` or
`TimeSpan`), and the value reads as that type. Dates and times are written as constructors, `new DateOnly(2026, 8, 1)`,
`new DateTimeOffset(2026, 9, 12, 9, 15, 0, TimeSpan.Zero)` (an instant with no offset is UTC), `new TimeOnly(11, 0)`,
never `DateOnly.Parse("2026-08-01")`: `bobcat preview` reads a constructor of literals as a value and shows a `Parse` call
as code, and the same holds for a specification's clock, `GivenTheDateIs(new DateOnly(2026, 8, 1))`. Only a value no
constructor states exactly, below a millisecond, keeps its `Parse` <Badge type="tip" text="7.2" />. Any other value is left out, as are the values of a type the scaffold is only now writing.
Besides the refusals and the examples that record nothing, the success specification takes the model's first example of
a success. For a `StartsOrAppendsTo<T>()` slice, the first such example that arranges nothing on `T`'s stream starts it,
and the first that arranges `T`'s stream is the `... to an existing T` one.

Every specification is written `[BobcatSpec(Pending = true)]`: it compiles, it is reported skipped as pending rather
than failing, and Bobcat's generator records each as a `PendingSpecification` hotspot on its slice. Fill in what is
missing, make it a `[Fact]`, and the hotspot goes away.

A specification's identity is `{Feature}/{Scenario}` as everywhere else: the feature is the slice, and the scenario
is the slice's name for the success specification (`ConfirmAppointment/confirm appointment`) and the reason for a
refusal (`ConfirmAppointment/appointment is already confirmed`). The class is the slice in snake case with `_specs`
after it, `confirm_appointment_specs`, in a file named as `scaffold` names the slice <Badge type="tip" text="7.2" />.

A slice that already has a specification gets nothing: one linked on the model with `LinksToSpecification(...)` and
no body (an example the model carries as a body is what a refusal's given is arranged from instead), or a
class bound to `[BobcatFeature("...")]` for the slice anywhere in the spec project. Like everything else `scaffold`
writes, no file is ever overwritten, and `GlobalUsings.cs` only gains the namespaces it lacks. A specification names
only types that exist or that this run scaffolds, so the spec project compiles; a slice declared by name with no
trigger gets no skeleton and so no specification, and the report says which types were missing. A type whose name is
also a chapter's namespace, the aggregate `Cart` in the chapter `Cart` (`MyApp.Specs.Cart`), is written
`global::`-qualified wherever a bare name would bind to that namespace (`GivenEvents<global::MyApp.Carts.Cart>(...)`).
The validation tests written beside the specifications are qualified the same way <Badge type="tip" text="7.2" />. Each skeleton is a
line in the report and a notice in `--json` (`pending-spec`), with `pending-spec-skipped` for a slice that got none and
`spec-project-file` for the project's own files, all with paths relative to `--output`:

```
WROTE ../MyApp.Specs/Scheduling/ConfirmAppointment.cs -- ConfirmAppointment: pending specification 'ConfirmAppointment/confirm appointment' for the declared slice.
WROTE ../MyApp.Specs/Scheduling/ConfirmAppointment.cs -- ConfirmAppointment: pending specification 'ConfirmAppointment/appointment is already confirmed' for the declared refusal "Appointment is already confirmed".
SKIPPED CancelAppointment: the model already binds 1 specification(s) to the slice ('CancelAppointment/cancels a booked appointment'), so no pending specification was written.
```

#### One Given vocabulary per aggregate <Badge type="tip" text="7.2" />

A suite of pending specifications arranges the same streams over and over, so the givens come from one static class
per aggregate rather than a `Specify<...>()` chain repeated in every class. `--pending-specs` writes
`Givens/{Aggregate}Events.cs` in the spec project, with one factory per event the model stores on the aggregate's
stream, keyed by the stream's id, and brings each class into every specification with `global using static` in
`GlobalUsings.cs`:

```csharp
namespace ShopFloor.Specs.Givens;

public static class BoxEvents
{
    public static Specified<BoxOpened> Opened(Guid box) => Specifications.Specify<BoxOpened>().With(x => x.BoxId, box);

    public static Specified<MealPacked> PackedMeal(Guid box)
        => Specifications.Specify<MealPacked>().With(x => x.BoxId, box);
}
```

```csharp
// in GlobalUsings.cs
global using static ShopFloor.Specs.Givens.BoxEvents;

// in a specification
await GivenEvents<Box>(theBox, Opened(theBox), PackedMeal(theBox));
```

The `GivenEvents` call stays in the specification, so the Event Model still reads what it arranges. A factory sets the
member that holds the stream's id, `{Aggregate}Id` or else `Id` when the application's event has one of the stream's
key type, and a specification adds anything else with `.With(...)`, `Opened(theBox).With(x => x.SubscriberId, theSubscriber)`.
An event with no such member gets a factory that takes nothing, `Opened()`.

A factory is a simple name beside the application's types, so it can't be the event's own name. The aggregate's name
comes off the front of the event's (`BoxOpened` is `Opened`), and an event that doesn't start with it puts its
participle first (`MealPacked` is `PackedMeal`, `ItemPutInBasket` is `PutItemInBasket`), or gets `Event` after it when it
has none. A name that's still taken gets the aggregate's name after it (`CreatedProduct`), or before it when it would
still read as a step, then a number. A name is taken by a type, by a member of the specification base class or anything
that reads like one of its steps (starting `Given`, `When`, `Then`, `The`, `While` or `After`), or by another
aggregate's factory, which would make the call ambiguous.

The classes are written once and extended on later runs. Before it writes anything, the scaffold reads the `Givens`
folder: a specification arranges an event through the factory the folder already has for it (any static method
returning `Specified<TEvent>`), under whatever name you gave it, and passes the stream's id when the factory takes a
parameter. Only an event with no factory gets a new one, appended to its class. Rename `PackedMeal` to `Packed`, give
it more parameters with defaults, or move a class elsewhere in the folder, and the next run calls it as it is.
[`write-specs`](#writing-specifications-from-a-board) arranges through the same vocabulary.

#### One Given vocabulary per tag type in a DCB model <Badge type="tip" text="7.2" />

A Dynamic Consistency Boundary model keeps its events on no aggregate's stream, so its pending specifications share
their givens by tag type instead: `Givens/{Subject}Events.cs`, one class per tag type, with a factory for each event
of the model that is on no stream, in the class of the first tag the model says it carries. The class is named for
what the tag identifies, the tag type's name without a trailing `Id`, `Number`, `Email`, `Key` or `Code` (`RoomNumber`
is `RoomEvents`, `GuestEmail` is `GuestEvents`, `BookingId` is `BookingEvents`), or for the whole tag
type when an aggregate's vocabulary has the shorter name. A boundary reads events by their tags rather than by one
stream's id, so a factory takes nothing:

```csharp
namespace Hotel.Specs.Givens;

/// <summary>
/// The shared Given vocabulary of the events tagged by RoomNumber: one partial event per event, ...
/// </summary>
public static class RoomEvents
{
    public static Specified<RoomAdded> Added() => Specifications.Specify<RoomAdded>();

    public static Specified<AvailabilityRolled> RolledAvailability() => Specifications.Specify<AvailabilityRolled>();
}
```

```csharp
// in a specification
await GivenEvents(theStream, Added().With(x => x.RoomType, "Double"), Registered());
```

Give each factory the tag and the defaults your specifications share; the next run arranges through it as it is, as
for an aggregate's class. A factory you gave a parameter of your own is left alone, and a specification arranges that
event with `Specify<T>()` instead.

#### A specification of a sending failure rule <Badge type="tip" text="7.2" />

When a slice publishes a message to an external endpoint that has sending failure rules, the endpoint's own
`ConfigureSending(...)` or the global [`SendingFailure`](/guide/messaging/sending-error-handling) rules, the scaffold
writes one more pending specification for the slice, in `{Slice}DeliveryFailure.cs`, bound to the slice as
`{Slice} delivery failure`. Its class makes every send to that endpoint fail for each of its specifications, with the
stubbed transport's `SimulateSendFailures` in `InitializeAsync` and `RestoreSends` in `DisposeAsync`, then arranges and
acts as the slice's success specification does:

```csharp
// Every send to tcp://localhost:5997/ fails in these specifications (SimulateSendFailures), so the endpoint's
// sending failure rules decide what becomes of BoxShipped:
//   Exception is System.Exception:
//     send attempt 1: Retry inline with a delay of 00:00:00.1000000
//     send attempt 2: Retry inline with a delay of 00:00:00.2500000
//     after that: move to error queue
[BobcatFeature("Dispatch Box delivery failure")]
[BobcatSlice(SliceType = typeof(DispatchBox))]
public class dispatch_box_delivery_failure_specs(AppFixture app) : ShopFloorSpec(app), IAsyncLifetime
{
    private static readonly Uri Courier = new("tcp://localhost:5997/");

    async ValueTask IAsyncLifetime.InitializeAsync()
    {
        await ResetAsync();
        Host.SimulateSendFailures(Courier);
    }

    ValueTask IAsyncDisposable.DisposeAsync()
    {
        Host.RestoreSends(Courier);
        return ValueTask.CompletedTask;
    }

    [BobcatSpec(Pending = true)]
    public async Task box_shipped_cannot_be_delivered()
    {
        // TODO: assert what the rules cause once delivery fails -- the events or messages they record, or nothing at all

        await WhenReceived(Specify<BoxSealed>());

        ThenCaused<BoxDispatched>();
        ThenMessageSent<DispatchBox>();

        await ThenSendAttempts(Courier, 3);
        await ThenNoOutgoingEnvelopesFor(Courier);
    }
}
```

It keeps the success's outcomes, except the messages that can't be delivered, and leaves what the rules cause, such as
the event a `CustomAction` records, as the TODO. Then it checks the delivery itself with WolverineFx.Bobcat's
[delivery steps](/guide/testing-with-bobcat): `ThenSendAttempts(uri, n)`, where `n` is the send attempt on which the
rules stop retrying (discard, move to the error queue, run a custom action), and `ThenNoOutgoingEnvelopesFor(uri)`, so
nothing is left in the outbox for that endpoint. When the rules never stop retrying, or match none of the failures a
stubbed send raises, the endpoint's circuit breaker decides, so the count is a TODO instead; and an application with no
message store has no outbox to check, which a comment says. The report names each rule and the API. The scaffold reads the rules
the way `describe` lists them, from the host it builds and never starts, for every endpoint a message the model
publishes is explicitly routed to (`PublishMessage<T>().To...()`). Nothing it writes turns on the durable outbox: the
rules run in whatever sending agent the endpoint has, and whether it's durable is still your choice.

#### A raw-JSON contract test per translation <Badge type="tip" text="7.2" />

A translation's message comes from a system that isn't a Wolverine application, and when its listener reads every
message as one type (`ReceiveRawJson<T>()` on Kafka or NATS, `DefaultIncomingMessage<T>()` on any transport), the wire
format is a contract nothing in the Event Model states. The scaffold writes a pending contract test for each such
translation, in `Contracts/RawJsonContracts.cs`: plain xUnit, skipped until you've checked the sample, with the
sample JSON a literal in the test so the test documents the contract too:

```csharp
[Fact(Skip = "Pending: check the sample is what the Kitchen sends, then remove Skip")]
public async Task the_kitchen_sends_recipe_stock_reported()
{
    const string sent = """
        {
          "recipeId": "0b8d2f3e-6a51-4c8e-9a47-1f2d3c4b5a69",
          "portions": 5
        }
        """;

    var received = await Listener("kafka://topic/recipe-stock").ReadRawMessageAsync<RecipeStockReported>(sent);

    Assert.Equal(Guid.Parse("0b8d2f3e-6a51-4c8e-9a47-1f2d3c4b5a69"), received.RecipeId);
    Assert.Equal(5, received.Portions);
}
```

The sample is built from the model's example values for the message, in camel case as Wolverine's default
System.Text.Json serializer reads them. A member the examples give no value gets its type's default and a
`// TODO: what the Kitchen sends for ...` line, and with no values at all the assertions are a TODO. The test reads the
sample from the running test host with the listener endpoint's `ReadRawMessageAsync<T>()`, through the endpoint's own
envelope mapper, exactly as the listener would (see [reading a raw message as the listener would](/guide/messaging/transports/kafka#reading-a-raw-message-as-the-listener-would)).
Kafka, RabbitMQ, Azure Service Bus, Amazon SQS and NATS endpoints read raw payloads that way. A listener on any other
transport keeps its contract test, which then reads the sample with the endpoint's message type and serializer, with a
TODO saying raw reading isn't supported there yet. To take a sample on through the handler as well, act with
`WhenReceivedRaw(uri, json)` in a specification. The file is written once, and a later run adds the tests of new
translations to it.

The contract test follows the listener, not the slice's state <Badge type="tip" text="7.2" />: every translation whose
message a raw-JSON listener reads gets one, whether or not its handler is written yet, so the order you work in doesn't
matter. Wire the listener first and the first run writes the handler skeleton, the pending specification and the
contract test together. Scaffold first, as the `translation-listener` notice suggests, then wire the listener and write
the handler, and the next run adds only the contract test, to the existing `Contracts/RawJsonContracts.cs`:

```
Every slice of the Event Model 'Hotel' already has code behind it; the scaffold has 1 file(s) to add to the spec project. Output: ...
WROTE ../Hotel.Specs/Contracts/RawJsonContracts.cs -- ExtendBookingWindow: pending raw-JSON contract test the_weekly_clock_sends_week_elapsed: kafka://topic/week-elapsed reads each message as WeekElapsed (ReceiveRawJson<T>()), ...
```

A test that's already in the file is never written again. A message whose namespace the spec project's
`GlobalUsings.cs` doesn't bring in is named `global::`-qualified. When the run writes no pending specification and
there's no spec project yet (no `TestSupport.cs` in the spec directory), the contract test has no fixture to run in, so
it is reported as `SKIPPED` instead, and the run that writes the first pending specification writes it with the spec
project.

## Writing Specifications from a Board <Badge type="tip" text="7.0" />

`write-specs` comes with the `WolverineFx.Bobcat.EventModel` package and writes one
[WolverineFx.Bobcat](/guide/testing-with-bobcat) specification for every example on an Event Model, plus the spec
project around them when the spec directory has none. It takes an eventmodelers.ai export (a board backup or a
`config.json`), an emlang model, a dcb.events Playground model or an ESDM document, and it runs in the application,
next to `scaffold`:

```bash
dotnet run -- write-specs board.json --out ./src/MyApp --store marten
dotnet run -- write-specs board.json --acts http        # every command is an HTTP endpoint
dotnet run -- write-specs board.json --acts message     # every command is a message received
dotnet run -- write-specs board.json --json             # the run as JSON, every callout with a stable code
```

<!-- Jeremy to review -->
| Argument or flag | What it does |
| --- | --- |
| `<filepath>` | The board: an eventmodelers.ai export (a board backup or `config.json`), an emlang model, a dcb.events Playground model or an ESDM document |
| `--acts board\|http\|message` | How a command example's act is written. See [Which act a command gets](#which-act-a-command-gets-acts) |
| `-m`, `--model <name>` | The model name, the merge key with the code-derived sources; the file name by default |
| `-n`, `--namespace <ns>` | The namespace of the stubs and definitions `critterstack import-event-model` wrote; the model name by default |
| `-o`, `--out <dir>` | The application project's directory, where the stubs and definitions are. The members the specifications need are merged into those stubs. Beside the input by default |
| `--specs-out <dir>` | Where the specification files go; a sibling of `--out` named for the spec namespace by default |
| `--specs-namespace <ns>` | The specifications' root namespace, which should be the spec project's name; `{namespace}.Specs` by default |
| `--app-project <csproj>` | The application's `.csproj`, which the spec project references; the one `.csproj` in `--out` by default |
| `--store marten\|polecat\|fisher\|wolverine` | The application's event store, which decides how the generated test host runs its async daemon. `wolverine` <Badge type="tip" text="7.2" /> is for an application whose projections Wolverine runs (`UseWolverineManagedEventSubscriptionDistribution = true`): the test host then calls `RunWolverineInSoloMode()` and registers no store-side daemon, which Wolverine would refuse at start |
| `--wolverine-version <v>`, `--bobcat-version <v>` | The package versions for a spec project this writes; the ones this package was built with by default |
| `--single-definition` | The stubs carry one `EventModelDefinition` for the whole model rather than one per chapter |
| `--strong-typed-ids` | The stubs give each aggregate a strong-typed identifier, so the specifications use those types |
| `--aggregate Slice=Type ...` | The aggregate a slice decides against, overriding the inference; the same overrides the import was given |
| `--starts-stream Slice=Type ...` | The aggregate whose stream a slice starts, overriding the inference |
| `--chapter A B ...` | Write specifications for only these chapters |
| `--json` | Write the run to standard output as JSON, every callout with its stable code, instead of the text report |
| `-f`, `--force` | Overwrite specification and stub files that already exist, rather than merge into them. The spec project's own files are never overwritten |

`write-specs` doesn't build the application's host. It reads the board and the `EventModelDefinition`s compiled into
the application, so it takes none of the host flags such as `--environment`.

The [Event Modeling tutorial](/tutorials/event-modeling#generated-specifications) walks through the whole loop. This
section is about what each example on the board becomes, which the command reads from Bobcat's scenario model of the
example rather than from the kind of element it names.

### Which act a command gets: `--acts`

A board rarely says whether a command arrives over HTTP or as a message, and the specification has to agree with the
skeleton `scaffold` writes for the same slice. `--acts` settles it:

| `--acts` | What a command example's act becomes |
| --- | --- |
| `board` (the default) | The board's `apiEndpoint` when the command has one (`POST /orders/{orderId}` becomes `WhenPosted(command, HttpRoutes.Fill("/orders/{orderId}", theOrder))`). Otherwise the trigger decides: a command a screen triggers is an HTTP endpoint at the route `scaffold` writes for it (`/api/confirm-appointment`), and the specification says in a comment that the board's `apiEndpoint` field would have settled it; a command an automation triggers, or nothing on the board triggers, is `WhenReceived` |
| `http` | Every command is an HTTP endpoint: the board's `apiEndpoint`, else the route `scaffold` writes |
| `message` | Every command is `WhenReceived`, whatever the board says. This is what `write-specs` wrote before 7.0 |

A slice whose act is an HTTP request or a query gets a feature class over `WolverineHttpSpec`, the second base class
`TestSupport.cs` declares, so the spec project references `WolverineFx.Bobcat.Http` as well as `WolverineFx.Bobcat`.

### What each part of an example becomes

| On the board | In the specification |
| --- | --- |
| A given event | `GivenEvents<Aggregate>(id, ...)` on the stream the model declares or the import inferred, `GivenEventsOn` for a second stream, and `.Tagged(...)` for the tag values a DCB event carries. When the slice names its aggregates, its own stream is arranged first and is the act's, and a stream of any other aggregate is one it only reads: `GivenContext<Aggregate>(id, ...)` <Badge type="tip" text="7.2" />. Each event on an aggregate's stream comes from the aggregate's [Given vocabulary](#one-given-vocabulary-per-aggregate), `Created(theCart).With(x => x.Name, "Groceries")`, which `write-specs` writes in `Givens/` as `scaffold --pending-specs` does, keyed by the identity the model marks, and extends on a re-run <Badge type="tip" text="7.2" /> |
| A `context` read model (the state the command decides against) | `GivenReadModel<T>(...)`, one per document or row |
| A clock the source states | `GivenTheTimeIs(...)` or `GivenTheDateIs(...)` |
| A tenant the source states | Every store step runs through `ForTenant("...")` |
| A message received or published | `WhenReceived(...)` or `WhenPublished(...)` |
| The stream a command decides against | The command is addressed to the stream the example arranges: its conventional `Id`, or, when its identity is a member of its own, that member. The member is the one the application's definition marks `.Identity()`, else the one the board marks, else the stream's `{Aggregate}Id` or `AggregateId` (`PlaceDogInFoster.FosterApplicationId`). A value the example gives the member is kept |
| A test of a command the chapter writes as several steps | The import folds the steps into one slice. The act takes the props of the step whose following events hold what the test expects, where the act gives none of its own: the props that set that step apart (`status: Adopted` on the blocked path). A value every step shares, or one written as alternatives (`A \| B`), is not carried |
| An HTTP request | `WhenPosted` / `WhenPut` / `WhenPatched` / `WhenDeleted` with the body and the route, `WhenPostedTo` and its siblings when the route takes no body, `WhenReading<T>` for a GET |
| An inline `QUERY` of a read model | `WhenReading<T>` at the route `scaffold` writes for the query, one route value per parameter |
| Time advancing | `WhenTimePasses(TimeSpan...)` for a duration; a named timer fires as `WhenScheduledMessagesAreExecuted()` |
| A foreign event entering a translation slice | `WhenPublished(...)` |
| An automation slice's example | The trigger event is received, `ThenMessageSent(command)` checks the command it issued, and the events are checked with `ThenCaused(...)` since the cascade appended them. An example whose only outcomes are a refusal or nothing recorded is the command's own decision, so the command is the act, `WhenReceived(...)` <Badge type="tip" text="7.2" /> |
| An emitted event | `ThenEvents(...)`, `ThenEventsOn<Aggregate>` per stream when the command decides against several, `ThenStreamIsStartedWithEvents` when the act starts the stream; `.Tagged(...)` for its tags; a `generated` field is left out of the partial and the comment says so |
| A read model as one document | `ThenReadModel<T>(id, ...)` on the identity the example names, else on the key of the stream the test arranged or started (the one a single-stream view is keyed by, strong-typed or not); `ThenSingleReadModel<T>` only when the test has neither |
| A list read model's `examples` rows | `ThenDocuments<T>(Expect.InAnyOrder(...))`: the rows are the whole answer, in any order; a source that marks them as a subset gets `Expect.Containing` |
| `expectEmptyList` | `ThenNoReadModel<T>()` |
| A refusal | `ThenRefusedWith(reason, ...)` naming the values the reason mentions; a validation refusal is `ThenValidationFails`; under an HTTP act a refusal naming nothing is `ThenRefusedWith(reason)` too, found in the 4xx `ProblemDetails`' detail or `errors`, unless the source says it is a `ProblemDetails` answer, which is `ThenRefusedWithProblem(...)` on its detail <Badge type="tip" text="7.2" />; a not-found is `ThenNotFound()` |
| A caused message | `ThenMessageSent(...)` or `ThenMessageScheduled(...)` |
| An accepted command that appends nothing | `ThenTheActSucceeded()` and `ThenNoEvents()` |
| A consistency boundary the source states | `ThenTheConsistencyBoundaryIs(EventTagQuery.For(...))`, with `ThenAConcurrentEventWouldConflict` and `ThenAConcurrentEventWouldNotConflict` for the events it names |
| A `Blocked` or `Informational` slice | `[BobcatSpec(Pending = true)]` instead of `[Fact]`, so the specification is reported skipped rather than failing |
| An example no implementation can pass | `[BobcatSpec(Pending = true)]`, with a `// Pending:` comment per gap and the body as the example gives it, and a `⚠` line in the report. The gaps: a command that appends to a stream (it decides against an aggregate and starts none) with an event expected and nothing arranged; a read model expected with nothing arranged and no act; an event, refusal or message expected with no act; and an example the import attached to no slice, written into `{Chapter}Unattached.cs`. Give the example what it lacks, then make it a `[Fact]` |
| A `contextNote`, a slice description, an actor | Comments on the specification |

A kind the writer has no form for is reported in the run's output, never guessed. The optional rule name a dcb.events
or ESDM example carries is read but not yet written (JasperFx/bobcat#575).

A chapter may share its name with one of its types, the chapter `Cart` beside the aggregate `Cart`
<Badge type="tip" text="7.2" />. Its specifications go in `MyApp.Specs.Cart` and its stubs in `MyApp.Cart`, where a
bare `Cart` would mean the namespace and not compile (CS0118). So, as [`scaffold`](#scaffolding-declared-slices)
does, `write-specs` writes that type `global::`-qualified wherever a bare name would bind to the namespace: in every
specification (`GivenEvents<global::MyApp.Cart.Cart>(...)`) and in another chapter's stubs and definition
(`.Against<global::MyApp.Cart.Cart>()` in `MyApp.Checkout`). Inside `MyApp.Cart` itself a bare `Cart` is the type, so
that chapter's own stubs and definition are unchanged, as is everything written for a board where no chapter collides.
Statements a re-run merges into a definition that already exists are written by Bobcat and are not qualified.

### Guesses the compiled model still marks <Badge type="tip" text="7.0" />

`write-specs` reads the board, but it runs inside the application, so it also reads the `EventModelDefinition`s the
application was compiled with, without building its host. For every slice it writes specifications for, each hint
those definitions still mark `.Inferred()` is a `⚠` line in the report and a callout in `--json`, under the same codes
as [`scaffold`](#inferred-hints) (`inferred-against`, `stream-start-unknown`, `inferred-stream-start`,
`several-streams`, `inferred-pattern`, `inferred-trigger`). A guess the run already called out from the board, the same
code on the same slice, is said once. The specifications are written either way: they arrange the slice as the
definition declares it, so they are only as good as the guess until somebody decides it.

Two declarations in those definitions also change what is written. A member a shape marks `.Identity()` is the one
the act binds to the arranged stream. A slice declared `.Against<T>()` with no `.StartsStream<T>()` appends to `T`,
whatever the import inferred, so its given-less example is written pending. From Bobcat 1.2.5, `--aggregate` alone
says the same thing on the board side: the slice decides against that aggregate and starts nothing
(JasperFx/bobcat#889, the `stream-start-overridden` callout), so its given-less example is written pending without the
definition's declaration too.

The command is additive: a specification file is written only when it does not exist, a second run adds a `[Fact]`
for each new example to the class bound to its feature and changes nothing already there, and `--force` overwrites.

### What a re-run adds to the stubs <Badge type="tip" text="7.0" />

A stub that already exists gains a member on a re-run only when a specification names it (GH-6086): one the run
writes, or one already in the spec project. A member the review deleted from a stub, such as a board prop that
duplicates the aggregate's identity, stays deleted when no specification names it. Each member left out is a `⚠` line
in the report and a callout in `--json`:

| Code | When |
| --- | --- |
| `field-removed-in-code` | The board gives the type the member, and neither the stub, the definition's `model.Shape<T>()` nor any specification names it |
| `field-differs-from-board` | The definition's `model.Shape<T>()` still declares the member, but the stub does not and no specification names it |

Nothing is added in either case. A member new on the board looks the same as one removed by hand, so it is reported
the same way: add it to the type by hand if the board is right. A type with behaviour of its own (anything beyond a
record's positional parameters or a class's auto-properties) gains no member either way, and `--force` overwrites the
stubs as before.
