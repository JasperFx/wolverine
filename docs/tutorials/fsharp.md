# Using Wolverine with F#

Wolverine works with F#, not just C#. You can author message handlers as F# functions/methods, use the
EF Core, Marten, CosmosDB, and FluentValidation integrations, and (the focus of this tutorial) ship an
F# application that runs entirely on **pre-generated F# code** with no runtime code generation.

::: tip
All of the F# in this tutorial comes from runnable samples under
[`src/Samples`](https://github.com/JasperFx/wolverine/tree/main/src/Samples) (the `Wolverine*FSharpSample`
projects) and the behavioural test under
[`src/Testing/Wolverine.Behavioural.FSharp*`](https://github.com/JasperFx/wolverine/tree/main/src/Testing).
:::

## How Wolverine Code Generation Works with F#

For every message handler, Wolverine generates a small adapter class (a `MessageHandler`) that pulls the
message off the envelope, resolves dependencies, runs your handler, applies middleware (transactions,
validation, the outbox, OpenTelemetry tagging, cascading messages…), and saves changes. During
development, that adapter is generated and compiled **at startup** with Roslyn (`TypeLoadMode.Dynamic`). Wolverine can also
emit that adapter as **F#** and load it from your already-compiled assembly at runtime
(`TypeLoadMode.Static`), so an F# app can ship with zero runtime compilation.

There are therefore two ways to run an F# Wolverine app:

1. **Dynamic code generation**: quickest to get going; needs the Roslyn runtime compiler.
2. **Pre-generated (static) code**: commit the generated F# and load it under `TypeLoadMode.Static`.

::: warning
In the `Production` environment, `TypeLoadMode.Static` has been the default since Wolverine 7.0. Either ship the pre-generated code as shown below, or
opt back into dynamic code generation. See [deploying 7.0 to production](/guide/migration#deploying-7-0-to-production).
:::

## Writing a Handler in F#

A handler is just a type with a `Handle`/`Consume` method. Here is an EF Core transactional handler. It
takes the command and an injected `DbContext`, writes an entity, and returns an event that Wolverine
cascades as an outgoing message:

<!-- snippet: sample_fsharp_efcore_handler -->
<a id='snippet-sample_fsharp_efcore_handler'></a>
```fs
type CreateItemHandler =
    [<Transactional>]
    static member Handle(command: CreateItemCommand, db: ItemsDbContext) : ItemCreated =
        let item = { Id = Guid.NewGuid(); Name = command.Name }
        db.Items.Add(item) |> ignore
        { Id = item.Id }
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineFSharpSample/Handlers.fs#L11-L18' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_efcore_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Records work well for messages and events, and `[<CLIMutable>]` gives EF Core / Marten / CosmosDB the
parameterless constructor and settable properties they need for entities and documents.

Bootstrapping looks just like C#, through the `UseWolverine` lambda:

<!-- snippet: sample_fsharp_efcore_bootstrap -->
<a id='snippet-sample_fsharp_efcore_bootstrap'></a>
```fs
let host =
    Host
        .CreateDefaultBuilder(args)
        .UseWolverine(fun opts ->
            // Register the DbContext with Wolverine's EF Core outbox integration.
            opts.Services.AddDbContextWithWolverineIntegration<ItemsDbContext>(fun o ->
                o.UseNpgsql(connectionString) |> ignore)
            |> ignore

            // Durable message store backing the transactional outbox.
            opts.PersistMessagesWithPostgresql(connectionString) |> ignore

            opts.UseEntityFrameworkCoreTransactions() |> ignore
            opts.Policies.AutoApplyTransactions() |> ignore
            opts.Discovery.IncludeType<CreateItemHandler>() |> ignore

            // Core Wolverine dropped the in-box Roslyn compiler (GH-2876); enable it so this demo
            // runs via dynamic codegen. (The static F# story is proven by the compile-gate test.)
            opts.UseRuntimeCompilation() |> ignore)
        // Provision the Wolverine message-store tables on startup.
        .UseResourceSetupOnStartup()
        .Build()
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineFSharpSample/Program.fs#L23-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_efcore_bootstrap' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning Dynamic code generation needs the runtime compiler
Core Wolverine does not include the Roslyn compiler.
To run via **dynamic** code generation, reference the `WolverineFx.RuntimeCompilation` package and call
`opts.UseRuntimeCompilation()` as shown above. Apps that run on pre-generated code (below) do not need it.
:::

## What Wolverine Generates as F#

Take this minimal F# handler:

<!-- snippet: sample_fsharp_behavioural_handler -->
<a id='snippet-sample_fsharp_behavioural_handler'></a>
```fs
type BehaviouralPingHandler =
    static member Handle(ping: BehaviouralPing) = BehaviouralSink.record ping.Value
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpApp/Domain.fs#L25-L28' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_behavioural_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wolverine emits the following F# adapter for it. Notice the idiomatic F#: the message downcast with `:?>`,
the OpenTelemetry guard written with `isNull` (F# has no `?.`), `|> ignore` on the calls whose results aren't used, and the trailing
`Task.CompletedTask`. A handler that awaits anything is wrapped in a `task { }` computation expression instead:

```fsharp
// <auto-generated/>

namespace Internal.Generated.WolverineHandlers

open System
open System.Threading
open System.Threading.Tasks
open Wolverine.Runtime
open Wolverine.Runtime.Handlers

[<System.CodeDom.Compiler.GeneratedCode("JasperFx", "1.0.0")>]
type BehaviouralPingHandler1244766258() =
    inherit Wolverine.Runtime.Handlers.MessageHandler()
    override this.HandleAsync(context: Wolverine.Runtime.MessageContext, _cancellation: System.Threading.CancellationToken) : System.Threading.Tasks.Task =
        // The actual message body
        let behaviouralPing = context.Envelope.Message :?> WolverineBehaviouralFSharpApp.BehaviouralPing

        if not (isNull (Wolverine.Runtime.WolverineTracing.MessageActivity(context.Envelope))) then
            (Wolverine.Runtime.WolverineTracing.MessageActivity(context.Envelope)).SetTag("message.handler", "WolverineBehaviouralFSharpApp.BehaviouralPingHandler") |> ignore
            (Wolverine.Runtime.WolverineTracing.MessageActivity(context.Envelope)).SetTag("handler.type", "WolverineBehaviouralFSharpApp.BehaviouralPingHandler") |> ignore

        // The actual message execution
        WolverineBehaviouralFSharpApp.BehaviouralPingHandler.Handle(behaviouralPing)

        System.Threading.Tasks.Task.CompletedTask
```
<sup>From <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpApp/Generated.fs'>Generated.fs</a>, which a test keeps in step with what Wolverine generates</sup>

To see the F# for your own handlers without writing any files, run `dotnet run -- codegen preview --language fsharp`.

## Generating the F# Code from the Command Line

Wolverine apps answer the JasperFx command line (the final `RunJasperFxCommands(args)` in your
`Program`). The `codegen` command takes a `--language` flag, so you can write the
pre-generated code out as **F#** instead of C#:

```bash
dotnet run -- codegen write --language fsharp
```

This emits one `.fs` file per generated type into your code-generation output directory
(`Internal/Generated/…` by default): the handler adapters plus Wolverine's static
`GeneratedHandlerRegistry`. Because F# requires explicit, ordered compilation, add the generated files
to your `.fsproj` `<Compile>` list. The registry and adapters depend on your handler and message types, so
list them after those, and before the file with your entry point, which F# wants last:

```xml
<ItemGroup>
  <Compile Include="Domain.fs" />
  <!-- generated by: dotnet run -- codegen write --language fsharp -->
  <Compile Include="Internal/Generated/WolverineHandlers/GeneratedHandlerRegistry.fs" />
  <Compile Include="Internal/Generated/WolverineHandlers/MyMessageHandlerNNNNN.fs" />
  <Compile Include="Program.fs" />
</ItemGroup>
```

Re-run the command (and commit the regenerated files) whenever your handler graph changes; the generated
type names are deterministic for a given handler graph.

## Running on Pre-Generated F# Code

To ship an F# app that runs on pre-generated code rather than compiling at startup:

1. Generate the F# adapters with `codegen write --language fsharp` (above) and commit them into your
   application, compiled into the app assembly. The generated type names are deterministic for a given
   handler graph.
2. Boot the host in `TypeLoadMode.Static` and point Wolverine's `ApplicationAssembly` at the assembly that
   contains the pre-generated F#. Wolverine then loads each handler adapter **by name** out of that
   assembly's exported types, with no Roslyn at runtime:

<!-- snippet: sample_fsharp_static_host -->
<a id='snippet-sample_fsharp_static_host'></a>
```cs
var appAssembly = typeof(BehaviouralPingHandler).Assembly;

using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Shared with the generation step so the generated type-name hash matches:
        // DisableConventionalDiscovery() + IncludeType<BehaviouralPingHandler>().
        BehaviouralCodegen.Configure(opts);

        // Load the pre-generated F# handler adapter out of the app assembly instead of
        // compiling at runtime. Setting ApplicationAssembly (which cascades to
        // CodeGeneration.ApplicationAssembly) pins the assembly Wolverine scans for pre-built
        // types to the F# app, and TypeLoadMode.Static means no Roslyn at runtime.
        opts.ApplicationAssembly = appAssembly;
        opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
    })
    .StartAsync(cancellationToken: TestContext.Current.CancellationToken);

// The pre-generated F# MessageHandler is loaded by name and executed — no runtime compilation.
var bus = host.MessageBus();
await bus.InvokeAsync(new BehaviouralPing(42), TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpTests/BehaviouralRunStep.cs#L32-L54' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_static_host' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
Setting `opts.ApplicationAssembly` cascades to `opts.CodeGeneration.ApplicationAssembly` and pins the
assembly Wolverine scans for pre-built types. If the committed F# drifts from the configured handler graph
the generated type name won't match and the host throws a
[`MissingPreBuiltTypesException`](/errors/missing-pre-built-types-exception) at startup, naming every missing type --
a loud, useful signal to regenerate.
:::

## Persistence Integrations in F#

The same handler authoring style works across Wolverine's integrations. Each of these is exercised by a
runnable sample and a code-generation compile gate.

### Marten Documents

A `[<Transactional>]` handler that stores a document through an injected `IDocumentSession`:

<!-- snippet: sample_fsharp_marten_document_handler -->
<a id='snippet-sample_fsharp_marten_document_handler'></a>
```fs
type CreateProductHandler =
    [<Transactional>]
    static member Handle(command: CreateProductCommand, session: IDocumentSession) : ProductCreated =
        let product = { Id = Guid.NewGuid(); Name = command.Name }
        session.Store<Product>(product)
        { Id = product.Id }
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineMartenFSharpSample/Handlers.fs#L13-L20' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_marten_document_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Marten Event Sourcing {#marten-event-sourcing}

An `[<AggregateHandler>]` receives the loaded aggregate (via `FetchForWriting`) plus the command and returns
the event(s) to append:

<!-- snippet: sample_fsharp_aggregate_handler -->
<a id='snippet-sample_fsharp_aggregate_handler'></a>
```fs
type IncrementHandler =
    [<AggregateHandler>]
    static member Handle(command: IncrementCounter, counter: Counter) : Incremented =
        { By = command.By }
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineMartenAggregateFSharpSample/Handlers.fs#L9-L14' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_aggregate_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning F# aggregates: override `Evolve`
Marten's convention-based aggregation (`Create`/`Apply` methods) is dispatched by the **C#-only**
`JasperFx.Events` source generator, which does not run for F# assemblies. For an F# aggregate, override
`Evolve` directly (an explicit per-event fold) instead of using convention methods:
:::

<!-- snippet: sample_fsharp_aggregate_projection -->
<a id='snippet-sample_fsharp_aggregate_projection'></a>
```fs
type CounterProjection() =
    inherit SingleStreamProjection<Counter, Guid>()

    override _.Evolve(snapshot: Counter, _id: Guid, e: IEvent) : Counter =
        match e.Data with
        | :? CounterStarted as started -> { Id = started.Id; Count = 0 }
        | :? Incremented as inc -> { snapshot with Count = snapshot.Count + inc.By }
        | _ -> snapshot
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineMartenAggregateFSharpSample/Domain.fs#L19-L28' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_aggregate_projection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### FluentValidation

Register `opts.UseFluentValidation()` and a validator; the validation middleware runs before the handler.
F# automatically converts the property-selector lambdas (`fun x -> x.Name`) into the LINQ expression trees
`RuleFor` expects, so an F# `AbstractValidator` reads naturally:

<!-- snippet: sample_fsharp_fluentvalidation_validator -->
<a id='snippet-sample_fsharp_fluentvalidation_validator'></a>
```fs
type CreateThingValidator() as self =
    inherit AbstractValidator<CreateThing>()

    do
        self.RuleFor(fun x -> x.Id).NotEmpty() |> ignore
        self.RuleFor(fun x -> x.Name).NotEmpty() |> ignore
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineCosmosFSharpSample/Domain.fs#L18-L25' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_fluentvalidation_validator' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### CosmosDB

A `[<Transactional>]` handler that returns an `ICosmosDbOp` side effect; Wolverine applies it inside the
CosmosDB outbox transaction:

<!-- snippet: sample_fsharp_cosmos_handler -->
<a id='snippet-sample_fsharp_cosmos_handler'></a>
```fs
type CreateThingHandler =
    [<Transactional>]
    static member Handle(command: CreateThing) : ICosmosDbOp =
        CosmosDbOps.Store<Thing>({ id = command.Id; Name = command.Name })
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineCosmosFSharpSample/Handlers.fs#L10-L15' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_cosmos_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## What Wolverine Can Generate as F# <Badge type="tip" text="7.0" />

Not every code generation frame in Wolverine has an F# rendering yet. When a handler uses something that doesn't,
generating its F# code fails with a `NotSupportedException` that names the frame or read, rather than writing F#
that won't compile. To see exactly which frames render F# in your application, run:

```bash
dotnet run -- wolverine-diagnostics fsharp-coverage
```

Wolverine 7.0 fills in the reads and middleware that F# handlers reach for most often, on Marten,
Polecat and Fisher alike:

* **Batched reads.** A handler with two or more batchable reads, like an aggregate load plus an `[All]` read, shares
  one batched query in F# just as it does in C#. That covers aggregate loads by stream id or natural key (at a version
  or exclusively), `[ReadAggregate]` (including a key that can be null), and `[StreamState]` / `[StreamEvents]`
* **`[All]`, query specifications and data requirements**, alone or inside a batch. Query plans returned from a `Load`
  method and `[FromQuerySpecification]` render F# too
* **Saga document loads**, including the expected revision of an `IRevisioned` saga and an actor's in-memory copy
* **`[Deduplicated]`**, the whole chain: the claim, the duplicate check, releasing the claim when the handler fails,
  and the HTTP 400/409 responses for `[Deduplicated]` endpoints
* **Required loads**: the guard behind a required `[Entity]`, `[WriteAggregate]` or `[ReadAggregate]` parameter (the
  default), which stops a message handler, throws `RequiredDataMissingException` under `OnMissing.ThrowException`, or
  answers an HTTP endpoint with a 404, with or without a `ProblemDetails` body. Before this, F# handlers had to mark
  those loads `Required = false` and check for a missing aggregate themselves

Here's an F# handler with two `[All]` reads, which Wolverine loads with one batched query:

<!-- snippet: sample_fsharp_batched_all_reads -->
<a id='snippet-sample_fsharp_batched_all_reads'></a>
```fs
type CountCatalogHandler =
    static member Handle(_command: CountCatalog, [<All>] products: IReadOnlyList<Product>,
                         [<All>] suppliers: IReadOnlyList<Supplier>) : unit =
        ignore products
        ignore suppliers
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineMartenFSharpSample/Reads.fs#L47-L53' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_batched_all_reads' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And a `[Deduplicated]` F# handler whose claim rides the Marten transaction:

<!-- snippet: sample_fsharp_deduplicated_handler -->
<a id='snippet-sample_fsharp_deduplicated_handler'></a>
```fs
type ReserveSeatHandler =
    [<Deduplicated(ValueSource.InputMember, "RequestId", WindowInSeconds = 600)>]
    static member Handle(command: ReserveSeat, session: IDocumentSession) : unit =
        session.Store<Product>({ Product.Id = Guid.NewGuid(); Name = command.Seat })
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineMartenFSharpSample/Deduplication.fs#L25-L30' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_deduplicated_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Middleware and Persistence in F# <Badge type="tip" text="7.3" />

Wolverine 7.3 renders the rest of the middleware and persistence usages this documentation shows as F#, and each one
was checked by running an F# port of the C# sample on its pre-generated F# under `TypeLoadMode.Static`:

* **Middleware that stops a message or request**: a `Before`, `Validate`, `Load` or `Authorize` method returning
  `ProblemDetails`, `IResult`, `IEnumerable<string>` or `RequirementResult`, on message handlers and HTTP endpoints
  alike, plus `HandlerContinuation` and the tuples that carry one
* **`OnException` methods** on handlers and endpoints, including one that returns `ProblemDetails` or `OutgoingMessages`,
  with or without a `Finally`
* **HTTP responses**: `CreationResponse` and `AcceptResponse`, an `int` status code return, middleware that returns the
  request type to replace it, `[FromClaim]`, and a `TenantId` argument
* **Middleware classes** written as `type Middleware = static member Before(...)`. Before 7.3 these were refused as
  invalid middleware, because an F# type with only static members is a class with no constructor rather than a C# static
  class
* **Persistence**: `[DcbModel]` on Marten, Polecat and Fisher, `IEnumerable<IMartenOp>` (and the Polecat and Fisher
  equivalents), `UnitOfWork<T>`, EF Core sagas and `[Transactional(Mode = TransactionMiddlewareMode.Lightweight)]`
* **Event-sourced sagas**: the handlers of an `EventSourcedSaga`, its undo replies and its child saga links. The saga
  itself is folded by a projection that overrides `Evolve` (see the table below and
  [Writing the saga in F#](/guide/durability/event-sourced-sagas#writing-the-saga-in-f))
* **RavenDB**: every RavenDB frame. That covers the `[Transactional]` session, enlisted in the outbox, and `IRavenDbOp`
  returns. It also covers `[Entity]`, `[All]`, `[FirstOrDefault]` and `[Queryable]` reads, and sagas. The incoming
  envelope is marked as handled in the same `SaveChangesAsync()` as the handler's work, as it is in C#
* **HTTP values parsed from the query string, a header or the route** under the 7.0 defaults: a present value that
  doesn't parse answers 400 with a ProblemDetails (404 for a route value), as it does in C#. That includes nullable,
  optional and enum values. Before 7.3 an F# application had to set `RejectUnparseableQueryValues` and
  `RejectUnparseableHeaderValues` to `false`
* **`[AsParameters]`**, and a `[<CLIMutable>]` record as an `[AsParameters]` or `[FromQuery]` type. The record binds
  through its own record constructor, and a `[<FromQuery>]`, `[<FromHeader>]` or `[<FromRoute>]` attribute on a record
  field counts for that field. A class with settable properties binds each property in place

::: warning Upgrade any F# endpoint that stops a request
Before 7.3, the F# that Wolverine wrote for an endpoint whose `Before` method returned an `IResult` (and for the
tenant id, paging and `validateOnly` checks) compiled cleanly but did not stop the request. F# has no early `return`:
a `return ()` inside a `task { }` does not leave it. The response was written, and the endpoint still ran. Regenerate
your F# code with `codegen write --language fsharp` after upgrading.
:::

Here's an F# endpoint whose middleware stops the request:

<!-- snippet: sample_fsharp_before_returning_iresult -->
<a id='snippet-sample_fsharp_before_returning_iresult'></a>
```fs
type GateEndpoint =
    // Anything but WolverineContinue.Result() stops the request
    static member Before(request: GateRequest) : IResult =
        if request.Open then WolverineContinue.Result() else Results.Unauthorized()

    [<WolverinePost("/fsharp/gate")>]
    static member Post(request: GateRequest) =
        HttpSink.record "gate"
        "passed"
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpHttpApp/Endpoints.fs#L20-L30' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_before_returning_iresult' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And one whose `Validate` method answers with a `ProblemDetails`:

<!-- snippet: sample_fsharp_validate_returning_problem_details -->
<a id='snippet-sample_fsharp_validate_returning_problem_details'></a>
```fs
type ProblemDetailsEndpoint =
    static member Validate(request: NumberRequest) : ProblemDetails =
        if request.Number > 5 then
            ProblemDetails(Status = 400, Detail = "Number is bigger than 5")
        else
            WolverineContinue.NoProblems

    [<WolverinePost("/fsharp/problems")>]
    static member Post(request: NumberRequest) =
        HttpSink.record "problems"
        "accepted"
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpHttpApp/Endpoints.fs#L34-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_validate_returning_problem_details' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

An endpoint that binds parsed values from the route, the query string and a header. `?page=abc` or `x-count: abc`
answers 400, and a missing value binds the default (or null, for the nullable `size`):

<!-- snippet: sample_fsharp_parsed_query_and_header_values -->
<a id='snippet-sample_fsharp_parsed_query_and_header_values'></a>
```fs
type ParsedValuesEndpoint =
    [<WolverineGet("/fsharp/parsed/{id}")>]
    static member Get(id: Guid, [<FromQuery>] page: int, [<FromQuery>] size: Nullable<int>,
                      [<FromQuery>] shade: Shade, [<FromHeader(Name = "x-count")>] count: int) =
        HttpSink.record "parsed"
        let size = if size.HasValue then string size.Value else "none"
        $"{id}|{page}|{size}|{shade}|{count}"
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpHttpApp/Endpoints.fs#L79-L87' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_parsed_query_and_header_values' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And a `[<CLIMutable>]` record bound with `[AsParameters]`:

<!-- snippet: sample_fsharp_climutable_as_parameters -->
<a id='snippet-sample_fsharp_climutable_as_parameters'></a>
```fs
[<CLIMutable>]
type SearchQuery =
    { [<FromQuery>] Term: string
      [<FromQuery>] Page: int
      [<FromHeader(Name = "x-region")>] Region: string }

type SearchEndpoint =
    [<WolverineGet("/fsharp/search")>]
    static member Get([<AsParameters>] query: SearchQuery) =
        HttpSink.record "search"
        $"{query.Term}|{query.Page}|{query.Region}"
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpHttpApp/Endpoints.fs#L95-L107' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_climutable_as_parameters' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### More Persistence and Middleware in F# <Badge type="tip" text="7.4" />

Wolverine 7.4 renders the rest of the persistence and middleware usages in this documentation as F#:

* **Sagas on the lightweight saga tables** of a relational message store (PostgreSQL, SQL Server, MySQL, SQLite and
  Oracle), including a resequencer saga. The generated F# disposes the saga storage with `use!`
* **EF Core reads and side effects**: `[All]`, `[FirstOrDefault]` and `[Queryable]` on a `DbContext`,
  `[FromEfCore]` with `AsNoTracking` or `Include`, an `EfCoreOp` return such as `EfCoreOps.ExecuteDelete<T>()`, and
  query plans returned from a `Load` method, run alone or batched into one round trip when there are two or more
* **EF Core transactions on a `DbContext` whose database Wolverine picks per tenant**
  (`AddDbContextWithWolverineManagedMultiTenancy()`)
* **`[Queryable]` and the event store's write API** (`IEventStoreOperations` on Marten, `IEventOperations` on Polecat
  and `EventOperations` on Fisher) injected into a handler, and `[Queryable]` on CosmosDB
* **Middleware**: `[AlwaysPublishResponse]`, `[WolverineLogging(MessageStartingLevel = ...)]`, a Result type
  registered with `UseResultType<T>()` returned from a `Before` method or a handler, and `[ResponseCache]` on an HTTP
  endpoint

Here are two EF Core query plans written in F#, returned from a `Load` method so Wolverine runs them in one batched
query before the handler:

<!-- snippet: sample_fsharp_efcore_query_plans -->
<a id='snippet-sample_fsharp_efcore_query_plans'></a>
```fs
/// A query plan for one item
type ItemNamed(name: string) =
    inherit QueryPlan<ItemsDbContext, Item>()
    override this.Query(db: ItemsDbContext) = db.Items.Where(fun item -> item.Name = name)

/// A query plan for a list of items
type ItemsNamed(name: string) =
    inherit QueryListPlan<ItemsDbContext, Item>()
    override this.Query(db: ItemsDbContext) = db.Items.Where(fun item -> item.Name = name)

type CompareItems = { First: string; Second: string }

/// Two batch-capable query plans returned from a Load method, which Wolverine runs in one batched query
type CompareItemsHandler =
    static member Load(command: CompareItems) = ItemNamed(command.First), ItemsNamed(command.Second)

    [<Transactional>]
    static member Handle(command: CompareItems, first: Item, second: IReadOnlyList<Item>) : unit =
        ignore command
        ignore first
        ignore second
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineFSharpSample/Reads.fs#L41-L63' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_efcore_query_plans' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Streams, gRPC, Compiled Queries and Projection Side Effects in F# <Badge type="tip" text="7.4" />

Wolverine 7.4 also renders these as F#, and each one runs on its pre-generated F# under `TypeLoadMode.Static` in
Wolverine's own CI (the Marten ones against PostgreSQL):

* **`IAsyncEnumerable<T>` from handlers and endpoints**: a handler answering `IMessageBus.StreamAsync<T>()`, one taking
  a whole stream from `IMessageBus.StreamAsync<TRequest, TResponse>()`, one whose `IAsyncEnumerable<obj>` cascades
  every message it yields, `[StreamResponse]` endpoints written as NDJSON, a JSON array or Server-Sent Events, and an
  aggregate handler returning its events as an `IAsyncEnumerable<obj>`
* **Code-first gRPC services**: a `[ServiceContract]` interface written in F#, whose implementation Wolverine generates
  as F#, with unary, server streaming and client streaming methods and a `Validate` hook returning `Status?`. Proto-first
  and hand-written services work too, see [below](#proto-first-and-hand-written-grpc-services-in-f)
* **Marten compiled queries** written in F# and returned from an HTTP endpoint, which streams their JSON straight to
  the response (`UseMartenCompiledQueryResultPolicy()`)
* **`RaiseSideEffects`** overridden in an F# projection to publish messages through Wolverine
* **`[Entity(MaybeSoftDeleted = false)]`** on Marten

F# has no `IAsyncEnumerable` builder of its own. `AsyncEnumerable.ToAsyncEnumerable()` in the .NET 10 base library
turns a `seq` into one, and [FSharp.Control.TaskSeq](https://github.com/fsprojects/FSharp.Control.TaskSeq)'s
`taskSeq { }` can await between items. F#'s `task { }` has no `for` loop over an `IAsyncEnumerable` either, so the F#
Wolverine generates walks the enumerator itself. Here are message handlers that stream, take a stream and cascade:

<!-- snippet: sample_fsharp_async_enumerable_handlers -->
<a id='snippet-sample_fsharp_async_enumerable_handlers'></a>
```fs
/// Streams its answer back to IMessageBus.StreamAsync<int>
type CountToHandler =
    static member Handle(command: CountTo) : IAsyncEnumerable<int> =
        AsyncEnumerable.ToAsyncEnumerable(seq { 1 .. command.Limit })

/// Cascades every message it yields
type StartCountdownHandler =
    static member Handle(command: StartCountdown) : IAsyncEnumerable<obj> =
        AsyncEnumerable.ToAsyncEnumerable(seq { for i in command.From .. -1 .. 1 -> box { Remaining = i } })

/// Takes a whole stream of readings from IMessageBus.StreamAsync<Reading, ReadingSummary>
type ReadingSummaryHandler =
    static member Handle(readings: IAsyncEnumerable<Reading>, cancellation: CancellationToken) : Task<ReadingSummary> =
        task {
            let! all = AsyncEnumerable.ToListAsync(readings, cancellation)
            return { Count = all.Count; Last = (if all.Count = 0 then 0 else all[all.Count - 1].Sequence) }
        }
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpHttpApp/Streams.fs#L52-L70' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_async_enumerable_handlers' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And endpoints that stream their response:

<!-- snippet: sample_fsharp_stream_response -->
<a id='snippet-sample_fsharp_stream_response'></a>
```fs
type ReadingsEndpoint =
    /// Newline-delimited JSON, one line per reading, written as each one is read
    [<WolverineGet("/fsharp/readings/ndjson"); StreamResponse>]
    static member NdJson() : IAsyncEnumerable<Reading> = Readings.take 3

    /// One JSON array, streamed
    [<WolverineGet("/fsharp/readings/array"); StreamResponse(StreamFormat.JsonArray)>]
    static member Array() : IAsyncEnumerable<Reading> = Readings.take 3

    /// Server-Sent Events, one event per reading
    [<WolverineGet("/fsharp/readings/sse"); StreamResponse(StreamFormat.ServerSentEvents)>]
    static member Sse() : IAsyncEnumerable<Reading> = Readings.take 3
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpHttpApp/Streams.fs#L21-L34' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_stream_response' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

An aggregate handler can return its events as an `IAsyncEnumerable<obj>`:

<!-- snippet: sample_fsharp_aggregate_handler_async_enumerable -->
<a id='snippet-sample_fsharp_aggregate_handler_async_enumerable'></a>
```fs
type IncrementInStepsHandler =
    [<AggregateHandler>]
    static member Handle(command: IncrementInSteps, counter: Counter) : IAsyncEnumerable<obj> =
        AsyncEnumerable.ToAsyncEnumerable(seq { for _ in 1 .. command.Steps -> box { By = 1 } })
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineMartenAggregateFSharpSample/Streaming.fs#L14-L19' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_aggregate_handler_async_enumerable' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A code-first gRPC contract and its messages in F#. `[<CLIMutable>]` gives protobuf-net the parameterless constructor and
settable properties it needs:

<!-- snippet: sample_fsharp_code_first_grpc_contract -->
<a id='snippet-sample_fsharp_code_first_grpc_contract'></a>
```fs
[<CLIMutable; ProtoContract>]
type GreetRequest = { [<ProtoMember(1)>] Name: string }

[<CLIMutable; ProtoContract>]
type GreetManyRequest =
    { [<ProtoMember(1)>] Name: string
      [<ProtoMember(2)>] Count: int }

[<CLIMutable; ProtoContract>]
type GreetReply = { [<ProtoMember(1)>] Message: string }

[<CLIMutable; ProtoContract>]
type GreetingSummary =
    { [<ProtoMember(1)>] Count: int
      [<ProtoMember(2)>] Names: string }

/// GH-6893: asks the service which tenant the call was made for
[<CLIMutable; ProtoContract>]
type WhoAmIRequest = { [<ProtoMember(1)>] Caller: string }

[<CLIMutable; ProtoContract>]
type WhoAmIReply = { [<ProtoMember(1)>] Tenant: string }

/// GH-6893: a call guarded by [Deduplicated], claimed on the idempotency-key request metadata
[<CLIMutable; ProtoContract>]
type ReserveSeatRequest = { [<ProtoMember(1)>] Seat: string }

[<CLIMutable; ProtoContract>]
type ReserveSeatReply = { [<ProtoMember(1)>] Seat: string }

[<ServiceContract; WolverineGrpcService>]
type IGreeterService =
    /// Unary: forwarded to IMessageBus.InvokeAsync<GreetReply>
    abstract Greet: request: GreetRequest * context: CallContext -> Task<GreetReply>

    /// Server streaming: forwarded to IMessageBus.StreamAsync<GreetReply>
    abstract GreetMany: request: GreetManyRequest * context: CallContext -> IAsyncEnumerable<GreetReply>

    /// Client streaming: forwarded to IMessageBus.StreamAsync<GreetRequest, GreetingSummary>
    abstract CollectGreetings: requests: IAsyncEnumerable<GreetRequest> * context: CallContext -> Task<GreetingSummary>

    /// GH-6893: the tenant Wolverine detected from the call's metadata, which it puts on the message it invokes
    abstract WhoAmI: request: WhoAmIRequest * context: CallContext -> Task<WhoAmIReply>

    /// GH-6893: a second call with the same idempotency-key is refused with AlreadyExists
    [<Wolverine.Attributes.Deduplicated>]
    abstract ReserveSeat: request: ReserveSeatRequest * context: CallContext -> Task<ReserveSeatReply>
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpHttpApp/Grpc.fs#L18-L66' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_code_first_grpc_contract' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The handlers behind it are ordinary Wolverine handlers:

<!-- snippet: sample_fsharp_grpc_handlers -->
<a id='snippet-sample_fsharp_grpc_handlers'></a>
```fs
type GreetHandler =
    /// Refuses the call with this status before the handler runs; a null Status? lets it through
    static member Validate(request: GreetRequest) : Nullable<Status> =
        if String.IsNullOrWhiteSpace request.Name then
            Nullable(Status(StatusCode.InvalidArgument, "A name is required"))
        else
            Nullable()

    static member Handle(request: GreetRequest) : GreetReply = { Message = $"Hello, {request.Name}" }

type GreetManyHandler =
    static member Handle(request: GreetManyRequest) : IAsyncEnumerable<GreetReply> =
        AsyncEnumerable.ToAsyncEnumerable(seq { for i in 1 .. request.Count -> { Message = $"Hello {i}, {request.Name}" } })

type CollectGreetingsHandler =
    static member Handle(requests: IAsyncEnumerable<GreetRequest>, cancellation: CancellationToken) : Task<GreetingSummary> =
        task {
            let! all = AsyncEnumerable.ToListAsync(requests, cancellation)
            return { Count = all.Count; Names = all |> Seq.map (fun x -> x.Name) |> String.concat "," }
        }
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpHttpApp/Grpc.fs#L68-L89' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_grpc_handlers' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A Marten compiled query's `QueryIs()` returns an expression tree, and F# only turns a lambda into one where a method
parameter asks for an `Expression<...>`, so the query hands its lambda to a small helper. The helper does one more
thing. F# writes a lambda nested inside the tree, like the predicate handed to `Where()`, as a call to
`LeafExpressionConverter.QuotationToLambdaExpression` rather than as the lambda itself, and Marten's LINQ parser refuses
that with a `NotSupportedException`. The helper puts the lambda in its place, leaving the tree C# would have written:

<!-- snippet: sample_fsharp_compiled_query_endpoints -->
<a id='snippet-sample_fsharp_compiled_query_endpoints'></a>
```fs
/// F# writes a lambda nested inside an expression tree, like the predicate handed to Where(), as a call that converts an
/// F# quotation when it runs, where C# writes the lambda itself. Marten's LINQ parser only reads the lambda, so this puts
/// the lambda each of those calls builds in its place, and drops the cast F# adds to upcast the query's result
type private CSharpShapedExpression() =
    inherit ExpressionVisitor()

    override this.VisitMethodCall(node: MethodCallExpression) =
        if node.Method.DeclaringType.FullName = "Microsoft.FSharp.Linq.RuntimeHelpers.LeafExpressionConverter"
           && node.Method.Name = "QuotationToLambdaExpression" then
            let lambda = Expression.Lambda(node).Compile().DynamicInvoke() :?> Expression
            Expression.Quote(this.Visit lambda) :> Expression
        else
            base.VisitMethodCall node

    override this.VisitUnary(node: UnaryExpression) =
        if node.NodeType = ExpressionType.Convert && not node.Type.IsValueType
           && node.Type.IsAssignableFrom node.Operand.Type then
            this.Visit node.Operand
        else
            base.VisitUnary node

/// F# turns a lambda into a LINQ expression tree only where a method parameter asks for one, and QueryIs() returns
/// the tree, so a compiled query hands its lambda to this
type CompiledQueries =
    static member Of<'TDoc, 'TOut>(query: Expression<Func<IMartenQueryable<'TDoc>, 'TOut>>) =
        CSharpShapedExpression().Visit query :?> Expression<Func<IMartenQueryable<'TDoc>, 'TOut>>

/// Every product with this name
type ProductsNamedQuery() =
    member val Name = "" with get, set

    interface ICompiledListQuery<Product> with
        member this.QueryIs() =
            CompiledQueries.Of(fun (q: IMartenQueryable<Product>) ->
                q.Where(fun p -> p.Name = this.Name) :> IEnumerable<Product>)

/// The product with this id, or nothing
type ProductByIdQuery() =
    member val Id = Guid.Empty with get, set

    interface ICompiledQuery<Product, Product> with
        member this.QueryIs() =
            CompiledQueries.Of(fun (q: IMartenQueryable<Product>) -> q.FirstOrDefault(fun p -> p.Id = this.Id))

/// How many products there are
type ProductCountQuery() =
    interface ICompiledQuery<Product, int> with
        member this.QueryIs() = CompiledQueries.Of(fun (q: IMartenQueryable<Product>) -> q.Count())

type ProductQueryEndpoints =
    /// A JSON array, streamed from the database
    [<WolverineGet("/fsharp/products/named/{name}")>]
    static member Named(name: string) = ProductsNamedQuery(Name = name)

    /// One JSON document, or a 404 when there is none
    [<WolverineGet("/fsharp/products/{id}")>]
    static member ById(id: Guid) = ProductByIdQuery(Id = id)

    /// A number, written as text
    [<WolverineGet("/fsharp/products/count")>]
    static member Count() = ProductCountQuery()
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineMartenFSharpSample/CompiledQueries.fs#L14-L76' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_compiled_query_endpoints' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

An F# projection overriding `RaiseSideEffects`, which publishes a message with the same commit when the events take a
tally over ten:

<!-- snippet: sample_fsharp_raise_side_effects -->
<a id='snippet-sample_fsharp_raise_side_effects'></a>
```fs
type TallyProjection() =
    inherit SingleStreamProjection<Tally, Guid>()

    override _.Evolve(snapshot: Tally, _id: Guid, e: IEvent) : Tally =
        match e.Data with
        | :? TallyStarted as started -> { Id = started.Id; Total = 0 }
        | :? Tallied as tallied -> { snapshot with Total = snapshot.Total + tallied.Amount }
        | _ -> snapshot

    /// Runs after the slice's events are folded. Inline, the message goes out with the same commit
    override _.RaiseSideEffects(_operations: IDocumentOperations, slice: IEventSlice<Tally>) : ValueTask =
        let tally = slice.Snapshot
        let added = slice.Events() |> Seq.sumBy (fun e -> match e.Data with :? Tallied as t -> t.Amount | _ -> 0)

        // Only the commit that takes the tally over the line publishes
        if not (isNull (box tally)) && tally.Total >= 10 && tally.Total - added < 10 then
            slice.PublishMessage({ TallyId = tally.Id; Total = tally.Total })

        ValueTask.CompletedTask
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineMartenAggregateFSharpSample/SideEffects.fs#L22-L42' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_raise_side_effects' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Proto-First and Hand-Written gRPC Services in F# <Badge type="tip" text="7.4" />

`Grpc.Tools` writes the service base classes and messages of a `.proto` file as C# only. So a proto-first service in an
F# application keeps its `.proto` in a small C# project, and the F# application references that project:

```xml
<!-- Inventory.Protos.csproj, the only C# in the application -->
<ItemGroup>
    <PackageReference Include="Google.Protobuf" />
    <PackageReference Include="Grpc.Core.Api" />
    <PackageReference Include="Grpc.Tools" PrivateAssets="all" />
</ItemGroup>

<ItemGroup>
    <Protobuf Include="Protos\inventory.proto" GrpcServices="Both" />
</ItemGroup>
```

Everything else is F#: the abstract `[<WolverineGrpcService>]` stub over the generated base class, and ordinary
Wolverine handlers for the proto messages. Wolverine generates the subclass that overrides each RPC and forwards it to
the message bus, and `codegen write --language fsharp` writes it as F#. All four RPC shapes work: unary, server
streaming, client streaming and bidirectional streaming:

<!-- snippet: sample_fsharp_proto_first_grpc_service -->
<a id='snippet-sample_fsharp_proto_first_grpc_service'></a>
```fs
/// The proto-first stub: abstract, over the base class Grpc.Tools generated in the C# project. Wolverine generates the
/// subclass that overrides each RPC and forwards it to the message bus
[<AbstractClass; WolverineGrpcService>]
type InventoryGrpcStub() =
    inherit Inventory.InventoryBase()

/// Unary: IMessageBus.InvokeAsync<StockReply>. The reply carries the tenant detected from the call's metadata
type CheckStockHandler =
    static member Handle(request: StockRequest, envelope: Envelope) : StockReply =
        StockReply(Sku = request.Sku, OnHand = 7, Tenant = (if isNull envelope.TenantId then "none" else envelope.TenantId))

/// Server streaming: IMessageBus.StreamAsync<StockReply>, written to the response stream
type WatchStockHandler =
    static member Handle(request: WatchRequest) : IAsyncEnumerable<StockReply> =
        AsyncEnumerable.ToAsyncEnumerable(seq { for i in 1 .. request.Count -> StockReply(Sku = request.Sku, OnHand = i) })

/// Client streaming: the request stream as an IAsyncEnumerable<ItemRequest>, IMessageBus.StreamAsync<ItemRequest, CountReply>
type CountItemsHandler =
    static member Handle(requests: IAsyncEnumerable<ItemRequest>, cancellation: CancellationToken) : Task<CountReply> =
        task {
            let! all = AsyncEnumerable.ToListAsync(requests, cancellation)
            return CountReply(Count = all.Count, Skus = (all |> Seq.map (fun x -> x.Sku) |> String.concat ","))
        }

/// Bidirectional streaming: each request in turn through IMessageBus.StreamAsync<StockReply>
type ExchangeHandler =
    static member Handle(request: ExchangeRequest) : IAsyncEnumerable<StockReply> =
        AsyncEnumerable.ToAsyncEnumerable(
            seq {
                StockReply(Sku = $"{request.Sku}-in", OnHand = 1)
                StockReply(Sku = $"{request.Sku}-out", OnHand = 0)
            })
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpHttpApp/ProtoFirstGrpc.fs#L22-L55' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_proto_first_grpc_service' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A hand-written service is an F# class implementing a `[ServiceContract]` interface that does not carry
`[WolverineGrpcService]`, named `...GrpcService` or attributed itself. Wolverine generates a wrapper, as F#, that runs
the class's `Validate` hook and the tenant detection, then delegates each call to the class, resolved from the request's
services:

<!-- snippet: sample_fsharp_hand_written_grpc_service -->
<a id='snippet-sample_fsharp_hand_written_grpc_service'></a>
```fs
[<CLIMutable; ProtoContract>]
type QuoteRequest = { [<ProtoMember(1)>] Item: string }

[<CLIMutable; ProtoContract>]
type QuoteManyRequest =
    { [<ProtoMember(1)>] Item: string
      [<ProtoMember(2)>] Count: int }

[<CLIMutable; ProtoContract>]
type QuoteReply =
    { [<ProtoMember(1)>] Item: string
      [<ProtoMember(2)>] Price: int
      [<ProtoMember(3)>] Tenant: string }

[<CLIMutable; ProtoContract>]
type OrderRequest = { [<ProtoMember(1)>] Item: string }

[<CLIMutable; ProtoContract>]
type OrderReply = { [<ProtoMember(1)>] Item: string }

/// A [ServiceContract] with no [WolverineGrpcService] of its own: the class below implements it by hand
[<ServiceContract>]
type IPricingService =
    abstract Quote: request: QuoteRequest * context: CallContext -> Task<QuoteReply>

    abstract QuoteMany: request: QuoteManyRequest * context: CallContext -> IAsyncEnumerable<QuoteReply>

    /// A second call with the same idempotency-key is refused with AlreadyExists
    [<Deduplicated>]
    abstract Order: request: OrderRequest * context: CallContext -> Task<OrderReply>

/// The hand-written service. Wolverine generates a wrapper that implements the same contract, runs the Validate hook
/// and the tenant detection, and delegates each call to this class, resolved from the request's services
type PricingGrpcService(messageContext: IMessageContext) =
    /// Refuses a Quote before the service runs; a null Status? lets it through
    static member Validate(request: QuoteRequest) : Nullable<Status> =
        if String.IsNullOrWhiteSpace request.Item then
            Nullable(Status(StatusCode.InvalidArgument, "An item is required"))
        else
            Nullable()

    interface IPricingService with
        member _.Quote(request, _context) =
            let tenant = if isNull messageContext.TenantId then "none" else messageContext.TenantId
            Task.FromResult { Item = request.Item; Price = 42; Tenant = tenant }

        member _.QuoteMany(request, _context) =
            AsyncEnumerable.ToAsyncEnumerable(
                seq { for i in 1 .. request.Count -> { Item = request.Item; Price = i; Tenant = "" } })

        member _.Order(request, _context) =
            HttpSink.record $"ordered {request.Item}"
            Task.FromResult { OrderReply.Item = request.Item }
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpHttpApp/ProtoFirstGrpc.fs#L67-L121' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_hand_written_grpc_service' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Tenant detection and `[<Deduplicated>]` work on both, as they do on a code-first service: on a proto-first service
`[<Deduplicated>]` goes on the stub, and on a hand-written one on the contract's method. Wolverine's own CI runs both
services on their pre-generated F# under `TypeLoadMode.Static`, through a gRPC client.

An F# class implements an interface explicitly, so the generated wrapper calls a hand-written service through its
contract. Before 7.4 the C# wrapper called the method on the class itself, which failed to compile against an F#
service class, or a C# one that implements its contract explicitly.

### EF Core on Pre-Generated F#, and the Rest of the Frames <Badge type="tip" text="7.4" />

Wolverine 7.4 renders these as F# too, each one exercised by an F# sample or test in Wolverine's own CI:

* **The F# EF Core sample runs on its pre-generated F#** under `TypeLoadMode.Static`, with Npgsql for the `DbContext`
  and PostgreSQL message persistence behind the EF Core outbox: a transactional handler cascading a message, a
  `[Deduplicated]` handler, query plans, `[All]`, `[FirstOrDefault]`, `[Queryable]` and an `EfCoreOp` side effect
* **A handler taking an abstraction its `DbContext` implements**, registered with
  `UseEntityFrameworkCoreTransactions().WithDbContextAbstraction<IItemStore, ItemsDbContext>()`. The generated F#
  casts the abstraction back to the `DbContext` and runs the EF Core transaction around it:

<!-- snippet: sample_fsharp_efcore_item_store -->
<a id='snippet-sample_fsharp_efcore_item_store'></a>
```fs
/// GH-6893: an abstraction the DbContext implements, registered with WithDbContextAbstraction, so a handler can take
/// it in place of the DbContext and still get Wolverine's EF Core transaction
type IItemStore =
    abstract AddItem: item: Item -> unit
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineFSharpSample/Domain.fs#L20-L25' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_efcore_item_store' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`ItemsDbContext` implements it with `interface IItemStore with member this.AddItem(item) = ...`, and the handler takes
the abstraction:

<!-- snippet: sample_fsharp_efcore_dbcontext_abstraction -->
<a id='snippet-sample_fsharp_efcore_dbcontext_abstraction'></a>
```fs
/// GH-6893: a transactional handler taking IItemStore, which ItemsDbContext implements. Wolverine resolves the
/// abstraction, casts it to the DbContext, and runs the EF Core transaction around that
type StoreItemHandler =
    [<Transactional>]
    static member Handle(command: StoreItemCommand, store: IItemStore) : unit =
        store.AddItem({ Id = Guid.NewGuid(); Name = command.Name })
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineFSharpSample/Handlers.fs#L34-L41' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_efcore_dbcontext_abstraction' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* **HTTP form and file binding**: `[<FromForm>]` on a `[<CLIMutable>]` record, which binds through its record
  constructor, or on a class with settable properties, with scalar, array, list, `IFormFile` and `IFormFileCollection`
  members, and `IFormFile` or `IFormFileCollection` endpoint arguments:

<!-- snippet: sample_fsharp_from_form_record -->
<a id='snippet-sample_fsharp_from_form_record'></a>
```fs
/// A [<CLIMutable>] record binds from the form through its record constructor
[<CLIMutable>]
type SignupForm =
    { Name: string
      Age: int
      Tags: string[]
      Scores: int[]
      Lucky: List<int>
      Badge: IFormFile }

type SignupEndpoint =
    [<WolverinePost("/fsharp/forms/signup")>]
    static member Post([<FromForm>] form: SignupForm) =
        let badge = if isNull form.Badge then "none" else $"{form.Badge.FileName}:{form.Badge.Length}"
        $"{form.Name}|{form.Age}|{String.Join(',', form.Tags)}|{String.Join(',', form.Scores)}|{String.Join(',', form.Lucky)}|{badge}"
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpHttpApp/Forms.fs#L16-L32' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_from_form_record' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_fsharp_form_files -->
<a id='snippet-sample_fsharp_form_files'></a>
```fs
type FileEndpoints =
    /// One named file
    [<WolverinePost("/fsharp/files/one")>]
    static member PostOne(document: IFormFile) = $"{document.FileName}:{document.Length}"

    /// Every file of the request
    [<WolverinePost("/fsharp/files/many")>]
    static member PostMany(files: IFormFileCollection) =
        String.Join(",", files |> Seq.map (fun file -> file.FileName))
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpHttpApp/Forms.fs#L50-L60' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_form_files' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* **Content negotiation**: `[<Writes>]` response writers chosen by the `Accept` header, including
  `[<NegotiateMediaTypes>]` and `[<StrictConneg>]`. A writer may return `Task`, `ValueTask` or nothing:

<!-- snippet: sample_fsharp_content_negotiation -->
<a id='snippet-sample_fsharp_content_negotiation'></a>
```fs
/// [Writes] methods picked by the Accept header, falling back to JSON when none matches
type ShipmentEndpoint =
    [<WolverineGet("/fsharp/conneg/shipment")>]
    static member Get() : Shipment = { Id = 7; Carrier = "UPS" }

    [<Writes("text/plain")>]
    static member WriteText(context: HttpContext, shipment: Shipment) : Task =
        context.Response.WriteAsync($"{shipment.Carrier} #{shipment.Id}")

    [<Writes("text/csv")>]
    static member WriteCsv(context: HttpContext, shipment: Shipment) : ValueTask =
        ValueTask(context.Response.WriteAsync($"Id,Carrier\n{shipment.Id},{shipment.Carrier}"))
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpHttpApp/Forms.fs#L64-L77' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_content_negotiation' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* **A service sourced from `HttpContext.RequestServices`** with `SourceServiceFromHttpContext<T>()`, and Wolverine's
  `WriteContentType` and `WriteContentLength` frames added by a `ModifyHttpChainAttribute` written in F#

* **Message batching**: a batch handler taking the array of messages and `IBatchContext`, configured with
  `opts.BatchMessagesOf<T>()`:

<!-- snippet: sample_fsharp_batch_handler -->
<a id='snippet-sample_fsharp_batch_handler'></a>
```fs
/// Handles Tally messages in batches, configured with opts.BatchMessagesOf<Tally>()
type TallyBatchHandler =
    static member Handle(tallies: Tally[], batch: IBatchContext) =
        let names = tallies |> Array.map (fun t -> t.Name) |> Array.sort
        HttpSink.record $"""batch {String.Join(",", names)} of {batch.Members.Count} ({batch.BatchId <> Guid.Empty})"""
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpHttpApp/Messaging.fs#L13-L19' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_batch_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* **The MassTransit shim**: an `IConsumer<T>` taking `ConsumeContext<T>`. F# implements an interface explicitly, so
  give the class a public `Consume` method for Wolverine to find and have the interface call it:

<!-- snippet: sample_fsharp_masstransit_consumer -->
<a id='snippet-sample_fsharp_masstransit_consumer'></a>
```fs
/// Wolverine finds the public Consume method. F# implements interfaces explicitly, so the class exposes one and the
/// interface implementation calls it
type PlaceOrderConsumer() =
    member this.Consume(context: ConsumeContext<PlaceOrder>) : Task =
        HttpSink.record $"consumed {context.Message.OrderId}"
        context.Publish({ OrderPlaced.OrderId = context.Message.OrderId })

    interface IConsumer<PlaceOrder> with
        member this.Consume(context) = this.Consume(context)
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Behavioural.FSharpHttpApp/Messaging.fs#L24-L34' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_masstransit_consumer' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* **Dynamic Consistency Boundary (DCB) handlers**: a `[<DcbModel>]` boundary model loaded from the `EventTagQuery` a
  `Load` method returns, deciding with one event returned, a `seq<obj>`, an `IAsyncEnumerable<obj>`, or by taking
  `IEventBoundary<T>` itself. The JasperFx.Events source generator, which infers a boundary model and writes its
  evolver, is C# only, so in F# mark the model `[<BoundaryAggregate>]` and fold its events in a projection that
  overrides `Evolve`, registered `Live`. Registering the projection asks Marten for an identity matching the stream
  identity, so the model carries an `Id` it never uses:

<!-- snippet: sample_fsharp_dcb_boundary_model -->
<a id='snippet-sample_fsharp_dcb_boundary_model'></a>
```fs
/// The boundary model the handlers decide on. The JasperFx.Events source generator, which would infer it a boundary
/// aggregate from its [DcbModel] use and write its evolver, is C# only, so F# marks it [<BoundaryAggregate>] and folds
/// the events in a projection that overrides Evolve, registered Live. Registering the projection asks Marten for an
/// identity matching the store's stream identity, so the model carries a Guid Id it never uses: a boundary's events
/// come from many streams
[<BoundaryAggregate>]
[<CLIMutable>]
type GarageSpaces = { Id: Guid; Spaces: int; Taken: int }

type GarageSpacesProjection() =
    inherit SingleStreamProjection<GarageSpaces, Guid>()

    override _.Evolve(snapshot: GarageSpaces, id: Guid, e: IEvent) : GarageSpaces =
        let current = if isNull (box snapshot) then { Id = id; Spaces = 0; Taken = 0 } else snapshot
        match e.Data with
        | :? GarageOpened as opened -> { current with Spaces = opened.Spaces }
        | :? SpaceTaken -> { current with Taken = current.Taken + 1 }
        | _ -> current
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineMartenAggregateFSharpSample/Dcb.fs#L21-L40' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_dcb_boundary_model' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_fsharp_dcb_handler -->
<a id='snippet-sample_fsharp_dcb_handler'></a>
```fs
/// The boundary's events come from the EventTagQuery Load returns. The one event returned is appended to the boundary
type TakeSpaceHandler =
    static member Load(command: TakeSpace) = GarageRules.query command.Garage

    static member Handle(command: TakeSpace, [<DcbModel>] garage: GarageSpaces) : SpaceTaken =
        GarageRules.assertFree garage 1
        { SpaceTaken.Garage = command.Garage; Driver = command.Driver }
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineMartenAggregateFSharpSample/Dcb.fs#L52-L60' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_dcb_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_fsharp_dcb_async_enumerable -->
<a id='snippet-sample_fsharp_dcb_async_enumerable'></a>
```fs
/// Events returned as an IAsyncEnumerable<obj>, each one appended to the boundary as it is read
type TakeSpacesInTurnHandler =
    static member Load(command: TakeSpacesInTurn) = GarageRules.query command.Garage

    static member Handle(command: TakeSpacesInTurn, [<DcbModel>] garage: GarageSpaces) : IAsyncEnumerable<obj> =
        GarageRules.assertFree garage command.Drivers.Length
        AsyncEnumerable.ToAsyncEnumerable(seq { for driver in command.Drivers -> box { SpaceTaken.Garage = command.Garage; Driver = driver } })
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineMartenAggregateFSharpSample/Dcb.fs#L75-L83' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_dcb_async_enumerable' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

  Name the record type when you box an event (`box { SpaceTaken.Garage = ...; Driver = ... }`): F# infers a record
  expression's type from its field names, and a command with the same fields as the event declared after it wins

* **Wolverine's in-memory prototyping store** (`UseInMemoryStoreForPrototyping()`): the store-agnostic session
  contracts, `[Entity]`, storage actions, `[All]` / `[FirstOrDefault]` / `[Queryable]`, sagas, and the aggregate handler
  workflow with `[WriteModel]` and `[ReadModel]`, whose F# aggregate folds its events in a projection that overrides
  `Evolve` (registered with `ConfigureProjections()`). These run on their pre-generated F# in Wolverine's CI:

<!-- snippet: sample_fsharp_in_memory_store -->
<a id='snippet-sample_fsharp_in_memory_store'></a>
```fs
/// The store-agnostic session contract, opened on the in-memory store and committed after the handler
type AddMemoryNoteHandler =
    static member Handle(command: AddMemoryNote, session: IDocumentSessionOperations) : unit =
        session.Store({ MemoryNote.Id = command.NoteId; Text = command.Text })

type RenameMemoryNote = { NoteId: Guid; Text: string }

/// An [Entity] loaded from the store, and a storage action returned
type RenameMemoryNoteHandler =
    static member Handle(command: RenameMemoryNote, [<Entity("NoteId")>] note: MemoryNote) : IStorageAction<MemoryNote> =
        Storage.Store({ note with Text = command.Text }) :> IStorageAction<_>
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/Wolverine.Core.FSharpFixture/Storage.fs#L31-L43' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_in_memory_store' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- Jeremy to review -->
F# reports warning `FS3536` on a handler that returns `IStorageAction<T>`, because the interface carries a static member
that Wolverine's code generation uses. The warning is harmless here. Turn it off for the project with
`<NoWarn>$(NoWarn);FS3536</NoWarn>`, or for one file with `#nowarn "3536"`.

* **Redis, Amazon S3 and Azure Blob Storage document persistence**: `[Entity]` loads, storage actions and (on Redis)
  sagas. Wolverine's CI runs them on their pre-generated F# under `TypeLoadMode.Static`, against Redis, LocalStack and
  Azurite
* **Tenant detection and `[Deduplicated]` on a code-first gRPC service** written in F#: the tenant detected from the
  call's metadata is set on the bus, and a repeated idempotency key is refused with `AlreadyExists`

## What F# Can't Write, and What to Write Instead <Badge type="tip" text="7.3" />

Some of what the C# samples show depends on C# language features or a C# source generator. Wolverine supports every one
of these from F#, but you spell them differently:

| What the C# samples write | What to write in F# |
|---------------------------|---------------------|
| A generic attribute: `[DocumentExists<User>]`, `[DocumentDoesNotExist<User>]`, `[WaitForProjection<PointsView>]`. F# refuses these with `FS0010: Unexpected type application in attribute list` | The non-generic form (7.3): `[<DocumentExists(typeof<User>)>]`, `[<DocumentDoesNotExist(typeof<User>, "Email")>]`, `[<WaitForProjection(typeof<PointsView>)>]` |
| `[WriteAggregate<Sku>]`, `[ReadAggregate<Sku>]`, `[Aggregate<Sku>]`, `[WriteModel<Sku>]`, `[ReadModel<Sku>]` | `NaturalKey = typeof<Sku>`: `[<WriteAggregate(NaturalKey = typeof<Sku>)>]` |
| `[MappedNaturalKey<Product>]` | `[<NaturalKey(SourceProjection = typeof<Product>)>]` |
| `[FromQuerySpecification<Spec>]` | `[<FromQuerySpecification(typeof<Spec>)>]` |
| `[ProducesResponseType<ProblemDetails>(409)]` | `[<ProducesResponseType(typeof<ProblemDetails>, 409)>]` |
| `Create`, `Apply` and `ShouldDelete` methods on an aggregate or a snapshot, which the C#-only JasperFx.Events source generator dispatches | A projection class that overrides `Evolve`, registered explicitly (see [Marten event sourcing](#marten-event-sourcing)) |
| `record OrderTimeout(Guid Id) : TimeoutMessage(1.Minutes())` | An F# record can't inherit, and `TimeoutMessage` is an abstract C# record, so a class that inherits it also implements its clone method: `override this.``<Clone>$``() = OrderTimeout(id) :> TimeoutMessage` |
| `session.Insert(document)` or `session.Update(document)` on a Marten `IDocumentSession` | `session.Insert<Todo>([\| document \|])`, or `session.Store(document)`. F# binds the single-document `Insert<T>(T)` of JasperFx's store-agnostic interface, which Marten doesn't implement, so it compiles and then throws `NotSupportedException` |
| An `EventSourcedSaga` with `Apply` methods, which the same C#-only source generator dispatches | A projection that overrides `Evolve` and hands each event to `ApplyWolverineEvent` first (7.3, JasperFx.Events 3.34.0 or later), registered `Inline` or `Live`. See [Writing the saga in F#](/guide/durability/event-sourced-sagas#writing-the-saga-in-f) |
| A nullable annotation such as `[Entity] Todo? todo` to make a load optional | `[<Entity(Required = false)>] todo: Todo`, then check `isNull (box todo)` |

A few other things to know:

* Tuples work either way. A middleware method or handler can return F#'s own `HandlerContinuation * Account` or a
  struct tuple `struct (HandlerContinuation.Continue, account)`; Wolverine reads both as separate values
* `[<SagaIdentity>]` on an F# record field works as it does on a C# property
* The usual handler naming conventions apply: a handler type's name ends in `Handler` or `Consumer`
* A custom `Frame` you write yourself (like the `StopwatchFrame` in [middleware](/guide/handlers/middleware)) has to
  override `GenerateFSharpCode` to be used in an F# application

Two more of the non-generic forms, from the F# Marten sample:

<!-- snippet: sample_fsharp_document_exists -->
<a id='snippet-sample_fsharp_document_exists'></a>
```fs
type RenameProductHandler =
    [<DocumentExists(typeof<Product>)>]
    static member Handle(command: RenameProductCommand, session: IDocumentSession) : unit =
        session.Store<Product>({ Id = command.ProductId; Name = command.Name })
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineMartenFSharpSample/Handlers.fs#L24-L29' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_document_exists' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_fsharp_unit_of_work -->
<a id='snippet-sample_fsharp_unit_of_work'></a>
```fs
type ImportProductsHandler =
    static member Handle(command: ImportProducts) : UnitOfWork<Product> =
        let work = UnitOfWork<Product>()
        for name in command.Names do
            work.Insert({ Id = Guid.NewGuid(); Name = name }) |> ignore
        work
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/WolverineMartenFSharpSample/Handlers.fs#L32-L39' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fsharp_unit_of_work' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## What F# Can't Do Yet

These still have no F# code generation, so an F# application can't use them on pre-generated code:

* **C# `union` response types**: an F# discriminated union is not a C# union, so there is nothing for an F# handler to
  return. Not tried in F#
* **A `.proto` file** <Badge type="tip" text="7.4" />. `Grpc.Tools` writes C# only, so its stubs live in a C# project
  the F# application references. Everything Wolverine generates around them is F# (see
  [proto-first gRPC services in F#](#proto-first-and-hand-written-grpc-services-in-f))

As of 7.4, every frame in Wolverine's packages renders F# or says why it can't. `wolverine-diagnostics fsharp-coverage`
lists any frame without an F# rendering under "Remaining", including those of your own extensions.

## F# Gotchas, Summarized

- **Dynamic codegen** needs `WolverineFx.RuntimeCompilation` + `opts.UseRuntimeCompilation()`.
  Pre-generated/static apps don't.
- **Entities & documents**: use `[<CLIMutable>]` records so the persistence tooling can construct/populate them.
- **Marten aggregates**: override `Evolve` rather than using convention `Create`/`Apply` (the source
  generator is C#-only).
- **FluentValidation**: F# auto-quotes `RuleFor` lambdas to expression trees, so no special handling is needed.
- **Static loading**: set `opts.ApplicationAssembly` to the assembly carrying the committed F# adapters.
- **Generic attributes**: use the non-generic form, as in `[<DocumentExists(typeof<User>)>]` (see the table above).
- **Saga timeouts**: a `TimeoutMessage` subclass is a class that overrides ``<Clone>$``.
- **Marten `Insert` / `Update` from F#**: `session.Insert<T>([| doc |])`, never `session.Insert(doc)`.
- **`IAsyncEnumerable<T>`**: build one with `AsyncEnumerable.ToAsyncEnumerable()` or FSharp.Control.TaskSeq.
- **Compiled queries**: hand `QueryIs()`'s lambda to a method taking an `Expression<...>` so F# builds the tree.
- **DCB boundary models**: `[<BoundaryAggregate>]` plus a `Live` projection overriding `Evolve` (7.4).
- **Boxed record events**: name the record type (`{ SpaceTaken.Garage = ... }`) when two records share field names.
- **Regenerate after changing policies**: the generated F# carries the middleware your policies added, and a stale
  adapter keeps its old middleware under `TypeLoadMode.Static` without complaint.

## Next Steps

- [Code Generation](/guide/codegen)
- [Vertical Slice Architecture](/tutorials/vertical-slice-architecture): pure functions are just as natural a fit here as they are in C#
- [Railway Programming](/tutorials/railway-programming), and how it differs from what you may be used to in F#
