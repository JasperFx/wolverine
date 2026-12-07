# MissingPreBuiltTypesException

`Wolverine.Runtime.Handlers.MissingPreBuiltTypesException` in the `WolverineFx` package.

Wolverine is running with `TypeLoadMode.Static`, which loads pre-generated code instead of compiling it at runtime, and one or more of the generated types it expects are not in the application assembly. Wolverine checks this at startup and fails, naming every missing handler, HTTP endpoint or gRPC service type, rather than failing on the first message of each one.

Since Wolverine 7.0, an application in the Production profile (any environment other than Development) uses `TypeLoadMode.Static` by default, so this is the error an upgraded application usually meets on its first production deploy. The usual causes:

- **The code was never generated**, or not compiled into the application.
- **The generated code is stale.** A handler signature or middleware changed after `codegen write` ran.
- **The generated code is in a different assembly** than `WolverineOptions.ApplicationAssembly`. The message says so when it finds the generated types elsewhere.

## What to do

Generate the code as part of your build and compile it into the application assembly:

```bash
dotnet run -- codegen write
```

If the message says the types are in another assembly: when `ApplicationAssembly` was only set so Wolverine would find handlers in another assembly, use `opts.Discovery.IncludeAssembly(...)` for that and leave `ApplicationAssembly` alone. Otherwise point the generated output at the right project with `opts.CodeGeneration.GeneratedCodeOutputPath`.

To compile at runtime in production instead, as Wolverine 6.x did, reference `WolverineFx.RuntimeCompilation` and either restore the 6.x defaults:

```cs
builder.UseWolverine(opts => opts.RestoreV6Defaults());
```

or choose the Production profile's mode explicitly:

```cs
builder.Services.CritterStackDefaults(x => x.Production.GeneratedCodeMode = TypeLoadMode.Auto);
```

## Related

- [Working with code generation](/guide/codegen)
- [Deploying 7.0 to production](/guide/migration#deploying-7-0-to-production)

<AiSkillCallout covers="Wolverine.Runtime.Handlers.MissingPreBuiltTypesException" />
