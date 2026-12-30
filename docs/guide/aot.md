# AOT Publishing

::: info
The per-file annotation pass in [the AOT-pillar tracking issue](https://github.com/JasperFx/wolverine/issues/2746) is done, and core `WolverineFx` and most of the packages around it (Wolverine.HTTP, the message stores, Marten, Polecat, Fisher, EF Core, gRPC, actors and the main transports among them) are built with `IsAotCompatible=true`. CI publishes real Native AOT binaries for plain messaging, Wolverine.HTTP, a SQLite-backed saga, Marten, Polecat and Fisher and runs them on every change; see [the native AOT lanes](#the-native-aot-lanes). <!-- Jeremy to review -->
:::

Wolverine 6.0 introduces first-class support for publishing applications with [Native AOT](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/) (`dotnet publish /p:PublishAot=true`) and aggressive trimming. The story is two-part:

1. **At build time** -- pre-generate handler dispatch code via `dotnet run -- codegen write`, then ship that pre-generated code as ordinary, statically-analyzable C# inside your app's `Internal/Generated/` folder.
2. **At runtime** -- configure Wolverine in `TypeLoadMode.Static` so the host loads the pre-generated types instead of compiling them at boot. With Static mode in effect, Wolverine's Roslyn-based `AssemblyGenerator` is never invoked, and the AOT compiler / trimmer have everything they need statically.

For the background, see [How the Critter Stack Got to AOT Compliance](https://jasperfx.net/news/how-the-critter-stack-got-to-aot-compliance).

## Why this matters

Wolverine's default `TypeLoadMode.Dynamic` (and `Auto`) configurations compile handler dispatch via [JasperFx.RuntimeCompiler](https://github.com/JasperFx/jasperfx/tree/main/src/JasperFx.RuntimeCompiler) on host startup. That path:

- Loads `Microsoft.CodeAnalysis.CSharp` (~6 MB Roslyn binaries) into your process
- Emits and JIT-compiles new types at runtime -- fundamentally incompatible with Native AOT
- Reflects over handler / saga / middleware types in ways the trimmer can't follow statically

`TypeLoadMode.Static` shifts all of that to build time. Production binaries published with `Static` mode + pre-generated code do **not** carry Roslyn at all and start faster. The publish itself is not warning-free: Marten, Weasel, JasperFx and their own dependencies report trim and AOT warnings for code paths the trimmer cannot prove safe, and `IL2026` / `IL3050` are among them. See [what the warnings mean](#the-trim-and-aot-warnings-of-a-publish) for where they come from, how to list them, and the part Wolverine guarantees.

## Walkthrough

### 1. Pre-generate handler code

In your project root, run:

```bash
dotnet run -- codegen write
```

This invokes the JasperFx command-line surface that Wolverine extends. The command discovers handlers / sagas / middleware in the configured assemblies, runs the same code-generation passes the host would run at startup, and writes the resulting C# into `Internal/Generated/` (or wherever `opts.CodeGeneration.GeneratedCodeOutputPath` points). The files are normal C# -- check them in, run them through the trimmer, set breakpoints in them.

::: tip
`codegen write` is the same command that's been available in earlier Wolverine versions for dev-time inspection. The 6.0 difference is that the **output is byte-stable and round-trips into `TypeLoadMode.Static`** -- i.e. you can rely on the pre-generated files being the authoritative dispatch code, not just a debugging aid.
:::

### 2. Configure `TypeLoadMode.Static`

Since Wolverine 7.0 the `Production` profile (any environment other than `Development`) already defaults to <!-- Jeremy to review -->
`TypeLoadMode.Static` with `AssertAllPreGeneratedTypesExist`, so a published application running in Production needs
nothing more; see [Working with Code Generation](/guide/codegen). To set it explicitly, or for every environment, in
your application's `Program.cs`:

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
    // … the rest of your configuration
});
```

`TypeLoadMode.Static` tells Wolverine "the pre-generated handler types are in this assembly; load them by name and skip the runtime compile step entirely." If a handler is missing pre-generated code, host startup fails with a clear error pointing at the missing file -- so the failure mode is "loud and at startup" rather than "silent fallback to Roslyn."

### 3. Publish AOT

Set `PublishAot` for the configuration you publish, **not unconditionally**:

```xml
<PropertyGroup>
  <!-- The trim and AOT analyzers over your own code, in every configuration -->
  <IsAotCompatible>true</IsAotCompatible>
</PropertyGroup>

<!-- Native AOT only for the configuration that is published -->
<PropertyGroup Condition="'$(Configuration)' == 'Release'">
  <PublishAot>true</PublishAot>
</PropertyGroup>
```

```bash
dotnet publish -c Release
```

::: warning
Set unconditionally, `PublishAot` also writes `IsDynamicCodeSupported=false` into the runtimeconfig that `dotnet run`
uses, so the JIT process believes it is a native image. JasperFx then refuses to compile code at runtime
(`PlatformNotSupportedException` from its type loader), which breaks `TypeLoadMode.Dynamic` in development and
`dotnet run -- codegen write`, the very command that produces the code the native binary needs. The JasperFx
[AOT guide](https://shared-libs.jasperfx.net/codegen/aot) recommends the same Release-only setting. Keep
`WolverineFx.RuntimeCompilation` (Roslyn) out of the published binary the same way, with a Debug-only reference.
:::

### The trim and AOT warnings of a publish <Badge type="tip" text="7.2" />

A Native AOT publish of a Wolverine application is **not** warning-free, and a clean publish is not the proof that it
works; running the binary is (see [the native AOT lanes](#the-native-aot-lanes)). By default ILC rolls each assembly's
warnings into one `IL2104` ("Assembly 'X' produced trim warnings"), so a Wolverine.HTTP and Marten application reports a
few dozen. To see every warning with the member it comes from, publish with `TrimmerSingleWarn` off:

```bash
dotnet publish -c Release -p:TrimmerSingleWarn=false
```

For the Marten-backed native lane in Wolverine's own CI that is about 280 distinct warnings (`IL2026`, `IL3050`,
`IL2070`, `IL2075`, `IL2111`, `IL3000` and others), every one of them from a dependency: Marten, Weasel, JasperFx,
FastExpressionCompiler or the .NET runtime's own libraries. They mark code paths the trimmer
cannot prove safe, not paths the application reaches.

What Wolverine guarantees is narrower and enforced: **no trim or AOT warning originates in Wolverine's own source or in
the `Internal.Generated` code `codegen write` adds to your application.** Since 7.2 a strict `CIAotSmoke` lane publishes
the Marten lane with `TrimmerSingleWarn=false` and fails on any such warning, listing the dependencies' warnings without
failing on them. Before it, the generated `HttpAotRoots` raised `IL2111` once per endpoint in every Wolverine.HTTP
publish ([#6567](https://github.com/JasperFx/wolverine/issues/6567)).

So do not turn trim warnings into errors for the whole publish; the dependencies' warnings would fail it. Turn the
analyzers on for your own code with `IsAotCompatible`, and suppress the JasperFx command line's two on an explicit
`Main`, as [below](#the-command-line-in-an-aot-binary).

## JSON in a Native AOT application <Badge type="tip" text="7.2" />

A Native AOT publish turns reflection-based System.Text.Json off (`JsonSerializerIsReflectionEnabledByDefault` is
`false`), so every type that crosses a JSON boundary needs source generated metadata, usually one
`JsonSerializerContext` handed to each serializer that reads or writes it:

```csharp
[JsonSerializable(typeof(PlaceOrder))]           // a request body
[JsonSerializable(typeof(Order))]                // a response body, and a Marten document or snapshot
[JsonSerializable(typeof(OrderPlaced))]          // a Marten event
[JsonSerializable(typeof(NotifyCustomer))]       // a message that is sent, persisted or received
internal partial class OrdersJsonContext : JsonSerializerContext;

// Wolverine.HTTP request and response bodies
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.TypeInfoResolverChain.Insert(0, OrdersJsonContext.Default));

// Marten documents and events
opts.UseSystemTextJsonForSerialization(configure: o => o.TypeInfoResolverChain.Insert(0, OrdersJsonContext.Default));

// Wolverine message bodies: the durable inbox and outbox, and every transport
opts.UseSystemTextJsonForSerialization(OrdersJsonContext.Default);
```

For the HTTP JSON options that means every request body an endpoint reads, and every resource it writes as JSON,
`CreationResponse<T>` and `AcceptResponse` included. Wolverine.HTTP also writes some shapes of its own: the
`ProblemDetails` of a malformed body's 422 (with a `long` line number and byte position in its extensions), and the
`ProblemDetails` of a `Validate` method (with a `string[]` of errors for an `IEnumerable<string>` one).

Your context does not have to name those. `AddWolverineHttp()` appends an internal source generated context to the
**end** of the HTTP JSON options' resolver chain, after your own, so your context still answers first for any type both
know. It covers the `ProblemDetails` shapes Wolverine.HTTP writes (`ProblemDetails`, `ValidationProblemDetails`,
`HttpValidationProblemDetails`, and the `long`, `int`, `string`, `string[]` values in their extensions), `AcceptResponse`,
and `CreationResponse<T>` over `Guid`, `int`, `long` and `string`. Before 7.2, a malformed, empty or wrong-typed body
answered 500 with an empty body in a native image, because writing its 400 needed metadata for `System.Int64`. From 7.2
it answers 422 ProblemDetails, as it does under the JIT; see [unreadable request bodies](/guide/http/json#unreadable-request-bodies).
<Badge type="tip" text="7.2" />

An application with [actors](/guide/durability/actors) lists every message its actors handle, the messages of their
[reminders](/guide/durability/actors#reminders) included, whether a handler schedules the reminder or `[ActorReminder]`
declares it. In a native image a reminder is written to and read from the reminder table with the metadata of the context
you gave `UseSystemTextJsonForSerialization()`. Only the metadata is taken from there: the stored JSON is the same as in
an application that uses reflection, whatever naming policy or converters you set, so nodes of both kinds, and of
earlier versions, can deliver each other's reminders. The one exception: with `UseStringEnumConverter` on the context, an
enum type that one message has both as a value and as the key of a dictionary is stored by name, which a node that uses
reflection can't read. <Badge type="tip" text="7.5" />

You don't list the messages Wolverine sends to actors itself, like `StopActor` or `ControlActorReminder`. `UseActors()`
puts a context of its own for them at the **end** of that resolver chain, as Wolverine.HTTP does for its shapes. An
application that already lists them can leave them in. <Badge type="tip" text="7.5" />

A type missing from a context used to fail at runtime, on the first request or message that needed it -- in the
native binary only, since the JIT can fall back to reflection. **Since 7.2, an application in `TypeLoadMode.Static` with
reflection-based System.Text.Json off refuses to start instead** (`MissingJsonTypeInfoException`), and the error lists
every missing type, which serializer was asked for it and where it is used:

```text
Wolverine is loading pre-generated code (TypeLoadMode.Static) with reflection-based System.Text.Json turned off, ...

  The HTTP JSON options (ConfigureHttpJsonOptions):
    - NativeAotOrders.Orders.PlaceOrder: the request body of POST /orders

  Wolverine's System.Text.Json message serializer:
    - NativeAotOrders.Orders.NotifyCustomer: sent to local://notifycustomer/
```

The check asks each serializer's resolver chain exactly as System.Text.Json will, so any context in that chain counts,
including one Wolverine.HTTP adds there itself. It covers HTTP request and response bodies and the `ProblemDetails`
shapes above, and the message types Wolverine sends, persists in a durable local queue, or receives on one of the
application's own external listeners with its System.Text.Json serializer. Messages handled only in memory need no
metadata and are not checked, nor are Wolverine's own message types. It does nothing in any other mode, so a JIT
process in development is unaffected. To start anyway:

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.AssertAllJsonTypeInfoExists = false;
});
```

## The command line in an AOT binary

An application that ends in `return await app.RunJasperFxCommands(args);` goes through the JasperFx command line on every start,
because `run` is the default command. Before JasperFx 2.101.0 that failed in a native binary, `run` included, because commands
were found and created through reflection the trimmer removes. Since 2.101.0, `JasperFx.SourceGenerator` registers every command,
its input and its `[InjectService]` properties as ordinary code, so in the native binary:

- `run` (the default), `help`, `describe`, `check-env`, `resources` and Wolverine's own commands (`storage`, `capabilities`,
  `clear-handled`, `wolverine-diagnostics`) are found, parsed and created without reflection. What each command then does
  is held to the same rules as the rest of the application; see [what isn't AOT-clean](#surfaces-that-intentionally-aren-t-aot-clean).
- `codegen write` still needs Roslyn and stays a dev-time step under `dotnet run`, as in [step 1](#_1-pre-generate-handler-code).
  The same goes for `wolverine-diagnostics codegen-preview`, which generates handler code to show it.
- **Every assembly that contributes commands must be built with the generator.** Wolverine references it with
  `PrivateAssets="none"`, so it flows to your project and covers your own commands. A command from an assembly built without it
  is missing from `help` in the native binary.
- Weasel's `db-*` commands, used with database-backed message storage, are available natively in the Weasel 10 line that
  Wolverine 7 references (Weasel 9.50.0 was the first release built with the generator).

`ApplyJasperFxExtensions` and `RunJasperFxCommands` keep their trimming warnings for assemblies built without the generator.
Suppress them on an explicit `Main`, because a top-level `Program.cs` has nowhere to put the attributes:

```csharp
public static class Program
{
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "JasperFx.SourceGenerator registers the commands, their factories and their input parsers.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
        Justification = "Every command input has a source-generated parser.")]
    public static async Task<int> Main(string[] args)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        builder.Host.UseWolverine(opts =>
        {
            opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
        });

        var app = builder.Build();
        return await app.RunJasperFxCommands(args);
    }
}
```

The full reference is [Native AOT](https://shared-libs.jasperfx.net/cli/#native-aot) in the JasperFx command line documentation
and [Running the command line in an AOT binary](https://shared-libs.jasperfx.net/codegen/aot#running-the-command-line-in-an-aot-binary)
in the JasperFx AOT guide. JasperFx's CI publishes a slim-builder app with Native AOT and runs its commands from the binary on every
pull request.

## What `Wolverine.AotSmoke` already guarantees

The [`Wolverine.AotSmoke`](https://github.com/JasperFx/wolverine/tree/main/src/Testing/Wolverine.AotSmoke) project in the Wolverine repo sets `IsAotCompatible=true`, `TrimMode=full`, and promotes the `IL2026/IL2046/IL2055/IL2065/IL2067/IL2070/IL2072/IL2075/IL2090/IL2091/IL2111/IL3050/IL3051` warning codes to errors. CI runs it as the `CIAotSmoke` job of the [`tests` workflow](https://github.com/JasperFx/wolverine/blob/main/.github/workflows/tests.yml).

Currently exercised AOT-clean surface (will fail the smoke build if any of these APIs gains a `[RequiresDynamicCode]` / `[RequiresUnreferencedCode]` annotation):

- `Envelope` construction + value-shape (`Id`, `Headers`, `CorrelationId`, `MessageType`, …)
- `Envelope.TryGetHeader` fast path
- `Envelope.SetMessageType<T>` closed-generic
- `Envelope.SetMetricsTag`
- Envelope scheduling helpers (`ScheduleAt`, `ScheduleDelayed`, `IsScheduledForLater`, `IsExpired`)
- `DeliveryOptions` construction
- `WolverineOptions` construction
- `WolverineOptions.DetermineSerializer` (dictionary lookup)

As the per-file annotation pass in #2746 progresses, the smoke project expands to exercise the newly-annotated entry points -- tightening the regression guard incrementally.

### The native AOT lanes <Badge type="tip" text="7.0" />

`Wolverine.AotSmoke` only builds under the analyzers. The `CIAotSmoke` job also publishes these projects as real <!-- Jeremy to review -->
Native AOT binaries and runs them, because a startup crash in a native image never shows up under the JIT:

| Project | What the native binary proves |
| --- | --- |
| `Wolverine.AotSmoke.Publish` | A host boots through the ordinary `UseWolverine()` path with pre-generated code and dispatches a message to its handler |
| `Wolverine.AotSmoke.Http` | Wolverine.HTTP boots under `CreateSlimBuilder` through `MapWolverineEndpoints()` and serves a request, and a malformed, empty or wrong-typed JSON body answers a 422 ProblemDetails, not a 500 <Badge type="tip" text="7.2" /> |
| `Wolverine.AotSmoke.Saga` | A SQLite-backed host drives a saga, so a persistence-composed chain runs in a native image; and an actor on SQLite slots whose `OnActivated` and `OnPassivating` methods run each time it comes into memory and leaves it, and that handles a reminder it scheduled <Badge type="tip" text="7.5" /> |
| `Wolverine.AotSmoke.Marten` | A Marten-backed Wolverine.HTTP host starts a stream through `IStartStream` and returns `Results<Ok<T>, ProblemHttpResult>`; since 7.2 also `[WriteAggregate]` and `[ReadAggregate]` over an inline snapshot, `Validate` returning `ProblemDetails` or `IEnumerable<string>`, malformed, empty and wrong-typed bodies answering 422, `[Entity]`, `CreationResponse<T>` and `AcceptResponse`, and a cascade through a durable local queue with a source generated serializer |
| Strict warnings <Badge type="tip" text="7.2" /> | The Marten lane's publish, made with `TrimmerSingleWarn=false`, has no trim or AOT warning whose origin is Wolverine's own source or its `Internal.Generated` code. Warnings from dependencies are listed, not failed on |
| `Wolverine.AotSmoke.Fisher` | The same endpoint and handler shapes against Fisher |
| `Wolverine.AotSmoke.Polecat` <Badge type="tip" text="7.1" /> | The same endpoint and handler shapes against Polecat and SQL Server |

The Polecat lane is the one not built with `InvariantGlobalization`: Microsoft.Data.SqlClient refuses to open a
connection in globalization-invariant mode, so a SQL Server application can't turn it on.

### `Wolverine.AI.AotSmoke`

There's a sister project under the same settings that guards `WolverineFx.AI`'s [LLM callout](/guide/ai#trimming-and-aot) path, covering type resolution, schema generation, and deserialization. It exercises the real `LlmResponseBinder` that `LlmCalloutExecutor` delegates to, rather than a copy of it.

Note that CI *runs* this one as well as building it, which is a bit unusual for a smoke project. That's because the failure it's guarding against is silent -- when schema generation can't see a type it answers with an empty schema instead of throwing, so a build-only check would sail right past the exact regression the project exists to catch.

## Surfaces that intentionally aren't AOT-clean

A handful of Wolverine APIs **require** runtime codegen by design. They carry `[RequiresDynamicCode]` / `[RequiresUnreferencedCode]` annotations so the trimmer surfaces a clear warning if your AOT-published app reaches them:

- `HandlerGraph.Compile` and its callees -- runtime Roslyn codegen of handler dispatch. Static-mode apps don't reach this.
- Reflective handler / saga / transport discovery (`HandlerDiscovery.IncludeAssembly` type-scan, the saga-type-descriptor `StartingMessages` reflection, transport `IMessageRoutingConvention` reflection). Static-mode + a pre-generated handler manifest avoid these.
- `MakeGenericType` / `Activator.CreateInstance` driven factories -- the few that still exist in core.
- The `WolverineFx.Newtonsoft` companion package (Newtonsoft.Json itself isn't AOT-friendly; if you need Newtonsoft, you're not on the AOT path).
- The default System.Text.Json message serializer reads message types by reflection. Pass a source generated `JsonSerializerContext` with `opts.UseSystemTextJsonForSerialization(MyMessagesContext.Default)` and it uses the AOT-safe `JsonTypeInfo` path instead; see [source generated System.Text.Json](/guide/messages#source-generated-system-text-json-trimming-and-native-aot).
- `Where` and `OrderBy` text in saga and EF Core document queries (`DocumentQueryOptions`, as CritterWatch's explorers send them) is translated by dynamic LINQ, which needs runtime code generation and the opt-in `JasperFx.DynamicLinq` package. WolverineFx does not reference that package (7.2), so System.Linq.Dynamic.Core is not in your native image, and such a query is refused with a `DocumentCriteriaNotSupportedException`. Saga listings, counts, idle queries and the retention sweep order by identity without it; see [Filtering and Ordering Saga Queries](/guide/durability/sagas#filtering-and-ordering-saga-queries).
- `LlmCallout.Ask(prompt, context)` in `WolverineFx.AI` -- serializing an arbitrary context object means reflecting over its shape, and there's no way around that. Use `.WithContext(context, typeInfo)` instead, which the annotation's message tells you right at the call site.

If you publish AOT in `Dynamic` mode (the default in `Development`), expect warnings from these surfaces -- they tell you what to migrate before you can ship a working AOT binary.

### Middleware types <Badge type="tip" text="7.0" />

Wolverine finds a middleware class's `Before` / `After` / `Finally` / `OnException` methods by reflection, and the
trimmer keeps only the members something roots. Every `AddMiddleware<T>()` / `AddMiddleware(typeof(T))` overload
(on `opts.Policies`, `ForMessagesOfType<T>()`, `WolverineHttpOptions` and `WolverineGrpcOptions`) annotates the type
with `[DynamicallyAccessedMembers]`, so middleware registered that way, including the built-in 7.0 conflict and
unknown-tenant mappings, survives a native publish without anything on your side. The exception is the
`[Middleware(typeof(T))]` attribute: a `Type[]` argument cannot be annotated, so in a Native AOT application
root each attribute-applied middleware type's public methods yourself, on any method the application compiles
(the attribute goes on a constructor, field or method, not on the assembly):

```csharp
[DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods, typeof(MyMiddleware))]
public static void RootMiddleware() { }
```

## Checking your own native image <Badge type="tip" text="7.1" />

`codegen write` roots the generated code for the trimmer: next to `GeneratedHandlerRegistry` and Wolverine.HTTP's
`GeneratedHttpEndpointRegistry` it writes an `AotRoots` / `HttpAotRoots` class whose `[DynamicDependency]` attributes
keep the handlers, endpoint classes, message types and the closed generic types Wolverine builds at startup. Each
registry also lists those types in `RootedTypes()`, and `AotRootVerification.Verify()` checks, from inside the running
native image, that each one really survived ILC. That matters because the failure it looks for produces no warning at
publish: a `[DynamicDependency]` over a value-type instantiation is accepted and simply generates no code, and the first
sign used to be a production crash.

Wolverine's native lanes run this check; an application can run the same self-check, for example from a smoke test of
its published binary or a hidden diagnostics command:

```csharp
var rooted = new Internal.Generated.WolverineHandlers.GeneratedHandlerRegistry().RootedTypes()
    .Concat(new Internal.Generated.WolverineHandlers.GeneratedHttpEndpointRegistry().RootedTypes())
    .ToArray();

var unrooted = Wolverine.Configuration.AotRootVerification.Verify(rooted);
if (unrooted.Count > 0)
{
    Console.Error.WriteLine($"{unrooted.Count} rooted types did not survive ILC:");
    foreach (var problem in unrooted) Console.Error.WriteLine("  " + problem);
    return 1;
}
```

Name the generated registries directly, as above. The rooting class itself is invisible to reflection in a native
image, and calling `RootedTypes()` by name is what keeps the list alive without reflection. An empty list means the
check would pass vacuously, usually because `codegen write` has not been run. `Verify()` is meant for smoke tests and
self-checks, not for a production request path.

## Cold-start side benefit

Even without publishing AOT, `TypeLoadMode.Static` produces meaningful cold-start improvements: the host doesn't pay the per-handler Roslyn compile cost on first message. The [`CritterStackScalability`](https://github.com/JasperFx/CritterStackScalability) `coldstart wolverine` harness measures this against the V5.39.0 baseline.

## Pre-generated static registries

`codegen write` also emits a `GeneratedHandlerRegistry` (under `Internal/Generated/WolverineHandlers/`) that captures the discovered handler types as a compile-time `typeof(...)` array. In `TypeLoadMode.Static`, Wolverine consumes this registry at startup and **skips conventional handler discovery's assembly scan** entirely -- there's no `Assembly.ExportedTypes` walk and no convention filtering across your assemblies. Handler-method selection still runs over exactly the registry's types, so behavior is identical to a full scan.

The JasperFx side of pre-generated code, including how the generated types are rooted for trimming, is in
[Publishing AOT](https://shared-libs.jasperfx.net/codegen/aot).

This is on by default in `TypeLoadMode.Static`. Dynamic-mode apps that still want to skip the scan can opt in explicitly:

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.UseStaticRegistries();
    // … the rest of your configuration
});
```

The fallback is safe rather than loud: if no `GeneratedHandlerRegistry` is present (you forgot to run `codegen write`, or the file wasn't committed), Wolverine logs a single warning and falls back to the runtime assembly scan instead of throwing. Re-run `dotnet run -- codegen write` and commit the regenerated files to eliminate the scan.

::: tip
Regenerating during `codegen write` always performs a fresh scan, so the registry can never perpetuate a stale handler set -- add the regeneration step to CI alongside the rest of your pre-generated code.
:::

## Validation and AOT

There is **no pre-generated `ValidatorRegistry`** to build for AOT -- but the picture has two distinct paths, only one of which scans assemblies. See #2855 for the full investigation.

**Middleware application is scan-free (AOT-clean).** `FluentValidationPolicy` decides whether to apply validation to a handler chain by *querying the IoC container* per message type (`container.RegistrationsFor(typeof(IValidator<>))`), not by walking `Assembly.ExportedTypes`. The codegen-time policy and the runtime `Execute*` calls carry leaf trim/AOT annotations (see [AOT-pillar tracking](https://github.com/JasperFx/wolverine/issues/2746)), so this path is trim-safe. Likewise `DataAnnotationsValidationExecutor` reflects only over the handler-rooted message type's `[Validation*]` attribute graph (leaf-annotated, no scan).

**Validator *discovery* at bootstrap is the one non-AOT seam.** `opts.UseFluentValidation()` defaults to `RegistrationBehavior.DiscoverAndRegisterValidators`, which runs FluentValidation's `AssemblyScanner` over your `ApplicationAssembly` to find and register `IValidator<T>` implementations. That scan is fundamentally trim-hostile (it walks exported types and constructs open generics reflectively). For trim/AOT publishing, opt out of the scan and register validators explicitly:

```csharp
opts.UseFluentValidation(RegistrationBehavior.ExplicitRegistration);

// then register each validator yourself (trim-safe):
opts.Services.AddScoped<IValidator<CreateCustomer>, CreateCustomerValidator>();
```

With `ExplicitRegistration`, Wolverine performs no assembly scan; the middleware-application path was already scan-free, so the whole FluentValidation surface is then AOT-clean. (If you instead rely on FluentValidation's own `AddValidatorsFromAssembly*` outside Wolverine, that scan has the same trim-hostility -- register explicitly there too, and see [FluentValidation's AOT guidance](https://docs.fluentvalidation.net/).)

## Migration checklist

If you're moving an existing Wolverine app to AOT:

1. Upgrade to the current Wolverine (see the [migration guide](/guide/migration.html)) <!-- Jeremy to review -->
2. Run `dotnet run -- codegen write` locally; verify the `Internal/Generated/` folder gets populated and the files compile
3. Add `opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;` to your `UseWolverine` configuration
4. Run your existing test suite -- same behavior, just no runtime codegen
5. Set `PublishAot` for Release only, add every type that crosses a JSON boundary to a source generated context (the startup check names any you miss), publish with `-c Release`, run the native binary against every endpoint and message, and ship. Read the trim warnings with `TrimmerSingleWarn=false`, but expect the dependencies' warnings to remain

If a handler type changes between releases, re-run `codegen write` and commit the regenerated files. Add the regeneration step to your CI pipeline (or pre-commit hook) so the pre-generated code never drifts from the source handlers.

## Related

- [Code Generation](/guide/codegen.html) -- full reference for `TypeLoadMode`, `codegen write`, and the underlying JasperFx runtime-compilation surface
- [Command Line Integration](/guide/command-line.html) and the [JasperFx command line documentation](https://shared-libs.jasperfx.net/cli/), including its [Native AOT](https://shared-libs.jasperfx.net/cli/#native-aot) section
- [`Wolverine.AotSmoke`](https://github.com/JasperFx/wolverine/tree/main/src/Testing/Wolverine.AotSmoke) -- the regression-guard project this guide references
- [AOT-pillar tracking](https://github.com/JasperFx/wolverine/issues/2746) -- what's annotated, what's left
- [Publishing AOT](https://shared-libs.jasperfx.net/codegen/aot) in the JasperFx documentation -- the foundation Wolverine builds on
