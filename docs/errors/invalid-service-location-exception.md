# InvalidServiceLocationException

`Wolverine.Configuration.InvalidServiceLocationException` in the `WolverineFx` package.

Wolverine could not generate plain constructor calls for one or more services a message handler or HTTP endpoint depends on, so the generated code would have to resolve them from the container at runtime (service location). `ServiceLocationPolicy.NotAllowed` is the default since Wolverine 6.0, so that is an error at startup. The message names the handler or endpoint, each service, and the reason. The usual causes:

- **An opaque lambda registration** with a `Scoped` or `Transient` lifetime, such as `AddScoped<IService>(sp => new Service(...))`. Wolverine cannot see what the lambda builds.
- **A `Scoped` or `Transient` service that is an `internal` type.**
- **A mixed-lifetime `IEnumerable<T>`** or a similar registration Wolverine cannot reproduce in generated code.

## What to do

1. Preferred: change the registration to a form Wolverine can see through, for example `AddScoped<IService, Service>()` instead of a lambda.
2. Or allow service location for just that type, so the rest of the generated code still uses constructors:

```cs
builder.UseWolverine(opts =>
{
    opts.CodeGeneration.AlwaysUseServiceLocationFor<IServiceGatewayUsingRefit>();
});
```

3. Or relax the policy for the whole application. `AllowedButWarn` logs each use of service location, and `AlwaysAllowed` is silent:

```cs
opts.ServiceLocationPolicy = ServiceLocationPolicy.AllowedButWarn;
```

## Related

- [Wolverine code generation and IoC](/guide/codegen)

<AiSkillCallout covers="Wolverine.Configuration.InvalidServiceLocationException" />
