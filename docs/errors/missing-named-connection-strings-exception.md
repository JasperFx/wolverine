# MissingNamedConnectionStringsException

`Wolverine.Configuration.MissingNamedConnectionStringsException` in the `WolverineFx` package.

Your Wolverine configuration asked for one or more connection strings by name, through methods like `UseRabbitMqUsingNamedConnection("rabbitmq")` or `PersistMessagesWithPostgresqlUsingNamedConnection("wolverinedb")`, and configuration has no value for them. Wolverine checks every named connection string at the top of startup and fails once, listing every missing name, what needs it, and the names that are configured. It never prints connection string values.

The usual causes:

- **Under .NET Aspire, the AppHost does not pass the resource to this project.** The resource was never added, or it was added but the project does not reference it with `.WithReference(...)`.
- **The name does not match.** The code asks for `wolverinedb` and configuration has `postgres`.
- **Outside Aspire, the value is not in configuration** for this environment.

## What to do

- Under Aspire, add the resource in the AppHost and reference it from this project. The exception message spells out the `builder.Add...` call for each missing name:

```cs
var db = builder.AddPostgres("postgres").AddDatabase("wolverinedb");

builder.AddProject<Projects.MyService>("service")
    .WithReference(db)
    .WaitFor(db);
```

- Otherwise add `ConnectionStrings:<name>` to `appsettings.json`, user secrets or the environment.
- Run `dotnet run -- describe` to see every named connection string, what needs it, and whether it resolves.

This type derives from `InvalidOperationException`, so existing `catch (InvalidOperationException)` blocks still catch it.

## Related

- [Wolverine with .NET Aspire](/guide/aspire)

<AiSkillCallout covers="Wolverine.Configuration.MissingNamedConnectionStringsException" />
