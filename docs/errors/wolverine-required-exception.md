# WolverineRequiredException

`Wolverine.Http.WolverineRequiredException` in the `WolverineFx.Http` package.

Wolverine.HTTP could not get the Wolverine runtime from the application's container. `MapWolverineEndpoints()` and the `MapPostToWolverine<T>()` family of methods all need it. The message reads "Wolverine is either not added to this application through IHostBuilder.UseWolverine() or is invalid", and the inner exception is the container's own failure. The usual causes:

- **`UseWolverine()` was never called** on the host builder of this application.
- **`UseWolverine()` was called on a different builder** than the one that built this `WebApplication`, for example in a test harness that replaces the host.
- **Wolverine's own registration failed.** Resolving the runtime threw, and the inner exception says why.

## What to do

Add Wolverine to the host, register Wolverine.HTTP, then map the endpoints:

```cs
var builder = WebApplication.CreateBuilder(args);

builder.Host.UseWolverine(opts =>
{
    // your Wolverine configuration
});

builder.Services.AddWolverineHttp();

var app = builder.Build();

app.MapWolverineEndpoints();

await app.RunAsync();
```

If `UseWolverine()` is already there, read the inner exception. It is the real failure from building the Wolverine runtime.

A missing `AddWolverineHttp()` call is a different error: `MapWolverineEndpoints()` throws an `InvalidOperationException` that names it.

## Related

- [Integrating Wolverine.HTTP with ASP.NET Core](/guide/http/integration)
- [Using Wolverine as a mediator from Minimal API](/guide/http/mediator)

<AiSkillCallout covers="Wolverine.Http.WolverineRequiredException" />
