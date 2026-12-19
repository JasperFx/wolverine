# Event Sourcing and CQRS with Polecat

[Polecat](https://github.com/JasperFx/polecat) is the "Critter Stack" event store and document database for SQL Server. If you already know Marten, almost everything here will look familiar. The
[Marten version of this guide](/tutorials/cqrs-with-marten) goes deeper into what Wolverine does behind the scenes, and that applies here too.

::: tip
This guide assumes some familiarity with Event Sourcing nomenclature. For a complete working example, see the [PolecatIncidentService sample](https://github.com/JasperFx/wolverine/tree/main/src/Persistence/Polecat/PolecatIncidentService) in the Wolverine repository. All of the code below comes from that sample and its tests.
:::

Let's get the entire Wolverine + [Polecat](https://github.com/JasperFx/polecat) combination assembled and build a system using CQRS with Event Sourcing!

We're going to start with a simple, headless ASP.Net Core project:

```bash
dotnet new webapi
```

Next, add the `WolverineFx.Http.Polecat` Nuget to get Polecat, Wolverine itself, and the full Wolverine + Polecat integration
including the HTTP integration. Inside the bootstrapping in the `Program` file:

```csharp
builder.Services.AddPolecat(opts =>
{
    var connectionString = builder.Configuration.GetConnectionString("Polecat");
    opts.ConnectionString = connectionString;
    opts.DatabaseSchemaName = "incidents";
})
.IntegrateWithWolverine();
```

For Wolverine itself:

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.Policies.AutoApplyTransactions();
});

builder.Services.AddWolverineHttp();
```

Next, add support for Wolverine.HTTP endpoints:

```csharp
app.MapWolverineEndpoints();
```

And lastly, add the extended command line support through JasperFx:

```csharp
return await app.RunJasperFxCommands(args);
```

For local development, any SQL Server in a container will do:

```bash
docker run -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD='P@55w0rd' -p 1433:1433 -d mcr.microsoft.com/mssql/server:2025-latest
```

::: warning
In the `Production` environment, Wolverine and Polecat expect [pre-generated code](/guide/codegen). Run `dotnet run -- codegen write` as part of your build, or the
application stops at startup with a `MissingPreBuiltTypesException`.
:::

## Event Types and a Projected Aggregate

In Polecat, a "Projection" is the mechanism of taking raw events and "projecting" them
into some kind of view, which could be a .NET object persisted to the database as JSON.

<!-- snippet: sample_polecat_incident_aggregate -->
<a id='snippet-sample_polecat_incident_aggregate'></a>
```cs
public class Incident
{
    public Guid Id { get; set; }

    // Polecat will set this itself for optimistic concurrency
    public int Version { get; set; }
    public IncidentStatus Status { get; set; } = IncidentStatus.Pending;
    public IncidentCategory? Category { get; set; }
    public bool HasOutstandingResponseToCustomer { get; set; } = false;

    public Incident()
    {
    }

    public void Apply(IncidentLogged _) { }
    public void Apply(IncidentCategorised e) => Category = e.Category;
    public void Apply(AgentRespondedToIncident _) => HasOutstandingResponseToCustomer = false;

    public void Apply(CustomerRespondedToIncident _) => HasOutstandingResponseToCustomer = true;

    public void Apply(IncidentResolved _) => Status = IncidentStatus.Resolved;

    public void Apply(ResolutionAcknowledgedByCustomer _) => Status = IncidentStatus.ResolutionAcknowledgedByCustomer;

    public void Apply(IncidentClosed _) => Status = IncidentStatus.Closed;

    public bool ShouldDelete(Archived @event) => true;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService/Incident.cs#L73-L103' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_incident_aggregate' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And some event types:

<!-- snippet: sample_polecat_incident_events -->
<a id='snippet-sample_polecat_incident_events'></a>
```cs
public record IncidentLogged(
    Guid CustomerId,
    Contact Contact,
    string Description,
    Guid LoggedBy
);

public record IncidentCategorised(
    Guid IncidentId,
    IncidentCategory Category,
    Guid CategorisedBy
);

public record IncidentPrioritised(
    Guid IncidentId,
    IncidentPriority Priority,
    Guid PrioritisedBy,
    DateTimeOffset PrioritisedAt
);

public record IncidentClosed(
    Guid ClosedBy
);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService/Incident.cs#L5-L30' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_incident_events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Start a New Stream

Here's the HTTP endpoint that will log a new incident by starting a new event stream:

<!-- snippet: sample_polecat_logincident -->
<a id='snippet-sample_polecat_logincident'></a>
```cs
public record LogIncident(
    Guid CustomerId,
    Contact Contact,
    string Description,
    Guid LoggedBy
);

public static class LogIncidentEndpoint
{
    [WolverinePost("/api/incidents")]
    public static (CreationResponse<Guid>, IStartStream) Post(LogIncident command)
    {
        var (customerId, contact, description, loggedBy) = command;

        var logged = new IncidentLogged(customerId, contact, description, loggedBy);
        var start = PolecatOps.StartStream<Incident>(logged);

        var response = new CreationResponse<Guid>("/api/incidents/" + start.StreamId, start.StreamId);

        return (response, start);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService/LogIncident.cs#L6-L30' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_logincident' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `IStartStream` interface is a [Polecat specific "side effect"](/guide/durability/polecat/operations) type. `PolecatOps.StartStream()` assigns a new sequential `Guid` value for the new incident.

One of the biggest advantages of Wolverine is that it allows you to use pure functions for many handlers, and the unit test becomes just:

<!-- snippet: sample_polecat_unit_test_log_incident -->
<a id='snippet-sample_polecat_unit_test_log_incident'></a>
```cs
[Fact]
public void unit_test()
{
    var contact = new Contact(ContactChannel.Email);
    var command = new LogIncident(Guid.NewGuid(), contact, "It's broken", Guid.NewGuid());

    // Pure function FTW!
    var (response, startStream) = LogIncidentEndpoint.Post(command);

    // Should only have the one event
    startStream.Events.ShouldBe([
        new IncidentLogged(command.CustomerId, command.Contact, command.Description, command.LoggedBy)
    ]);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService.Tests/when_logging_an_incident.cs#L16-L31' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_unit_test_log_incident' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Integration Testing

You also want to know that it works against a real database. This harness uses [Alba](https://jasperfx.github.io/alba) to run the actual application
in memory, shares it between all the tests, and starts every test with an empty event store:

<!-- snippet: sample_polecat_incident_test_harness -->
<a id='snippet-sample_polecat_incident_test_harness'></a>
```cs
public class AppFixture : IAsyncLifetime
{
    public IAlbaHost? Host { get; private set; }

    public async ValueTask InitializeAsync()
    {
        Host = await AlbaHost.For<Program>(x =>
        {
            x.ConfigureServices(services =>
            {
                services.DisableAllExternalWolverineTransports();
                services.RunWolverineInSoloMode();
            });
        });
    }

    public async ValueTask DisposeAsync()
    {
        await Host!.StopAsync();
        Host.Dispose();
    }
}

[CollectionDefinition("integration")]
public class IntegrationCollection : ICollectionFixture<AppFixture>;

[Collection("integration")]
public abstract class IntegrationContext : IAsyncLifetime
{
    private readonly AppFixture _fixture;

    protected IntegrationContext(AppFixture fixture)
    {
        _fixture = fixture;
        Runtime = (WolverineRuntime)fixture.Host!.Services.GetRequiredService<IWolverineRuntime>();
    }

    public WolverineRuntime Runtime { get; }

    public IAlbaHost Host => _fixture.Host!;
    public IDocumentStore Store => _fixture.Host!.Services.GetRequiredService<IDocumentStore>();

    async ValueTask IAsyncLifetime.InitializeAsync()
    {
        await Host.ResetAllPolecatDataAsync();
    }

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }

    public Task<IScenarioResult> Scenario(Action<Scenario> configure)
    {
        return Host.Scenario(configure);
    }

    // This method sends an HTTP request, and waits until all the messages it caused are handled too
    protected async Task<(ITrackedSession, IScenarioResult)> TrackedHttpCall(Action<Scenario> configuration)
    {
        IScenarioResult result = null!;

        var tracked = await Host.ExecuteAndWaitAsync(async () =>
        {
            result = await Host.Scenario(configuration);
        });

        return (tracked, result);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService.Tests/IntegrationContext.cs#L12-L84' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_incident_test_harness' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With that in place, here's an end to end test:

<!-- snippet: sample_polecat_end_to_end_on_log_incident -->
<a id='snippet-sample_polecat_end_to_end_on_log_incident'></a>
```cs
[Fact]
public async Task happy_path_end_to_end()
{
    var contact = new Contact(ContactChannel.Email);
    var command = new LogIncident(Guid.NewGuid(), contact, "It's broken", Guid.NewGuid());

    // Log a new incident first
    var initial = await Scenario(x =>
    {
        x.Post.Json(command).ToUrl("/api/incidents");
        x.StatusCodeShouldBe(201);
    });

    // Read the response body by deserialization
    var response = await initial.ReadAsJsonAsync<CreationResponse<Guid>>();

    // Reaching into Polecat to build the current state of the new Incident
    await using var session = Store.LightweightSession();
    var incident = await session.Events.FetchLatest<Incident>(response.Value, TestContext.Current.CancellationToken);

    incident!.Status.ShouldBe(IncidentStatus.Pending);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService.Tests/when_logging_an_incident.cs#L33-L56' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_end_to_end_on_log_incident' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Appending Events to an Existing Stream

Let's write an HTTP endpoint to accept a `CategoriseIncident` command using the [aggregate handler workflow](/guide/durability/polecat/event-sourcing):

<!-- snippet: sample_polecat_categoriseincident -->
<a id='snippet-sample_polecat_categoriseincident'></a>
```cs
public record CategoriseIncident(
    IncidentCategory Category,
    Guid CategorisedBy,
    int Version
);

public static class CategoriseIncidentEndpoint
{
    public static ProblemDetails Validate(Incident incident)
    {
        return incident.Status == IncidentStatus.Closed
            ? new ProblemDetails { Detail = "Incident is already closed", Status = 400 }
            : WolverineContinue.NoProblems;
    }

    [EmptyResponse]
    [WolverinePost("/api/incidents/{incidentId:guid}/category")]
    public static IncidentCategorised Post(
        CategoriseIncident command,
        [Aggregate("incidentId")] Incident incident)
    {
        return new IncidentCategorised(incident.Id, command.Category, command.CategorisedBy);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService/CategoriseIncident.cs#L7-L33' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_categoriseincident' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Behind the scenes, Wolverine is using Polecat's `FetchForWriting` API to load the current `Incident`, and:

* The `Version` in the command is the version of the incident that the user was looking at. If the stream has moved on since, the response is a
  `409 Conflict`. See [Dealing with Concurrency](/tutorials/concurrency)
* `Validate()` runs first, with the same `Incident`, and can stop the request with a `ProblemDetails`. This is Wolverine's kind of [railway programming](/tutorials/railway-programming)
* An unknown incident is a 404
* The returned `IncidentCategorised` event is appended to the stream, and the transaction is committed

A command can also do several things at once. Closing an incident appends an event, schedules a message to archive the incident later, and responds with the
new state of the `Incident`:

<!-- snippet: sample_polecat_closeincident -->
<a id='snippet-sample_polecat_closeincident'></a>
```cs
public record CloseIncident(
    Guid ClosedBy,
    int Version
);

public static class CloseIncidentEndpoint
{
    [WolverinePost("/api/incidents/close/{id}")]
    public static (UpdatedAggregate, Events, OutgoingMessages) Handle(
        CloseIncident command,
        [Aggregate]
        Incident incident)
    {
        if (incident.Status == IncidentStatus.Closed)
        {
            return (new UpdatedAggregate(), [], []);
        }

        return (
            new UpdatedAggregate(),
            [new IncidentClosed(command.ClosedBy)],
            [new ArchiveIncident(incident.Id).DelayedFor(3.Days())]);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService/CloseIncident.cs#L9-L35' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_closeincident' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Snapshots and Reading the Current State

By default, Polecat builds the `Incident` from its events every time it's needed. For longer streams, you can store a snapshot that is updated in the same transaction as the events:

```csharp
builder.Services.AddPolecat(opts =>
{
    // the same configuration as before, and...
    opts.Projections.Snapshot<Incident>(SnapshotLifecycle.Inline);
})
.IntegrateWithWolverine();
```

`FetchLatest()` gives you the current state either way, so it's a good choice for a `GET` endpoint:

<!-- snippet: sample_polecat_get_incident -->
<a id='snippet-sample_polecat_get_incident'></a>
```cs
public static class GetIncidentEndpoint
{
    [WolverineGet("/api/incidents/{id}")]
    public static async Task<Incident?> Get(
        Guid id,
        IDocumentSession session,
        CancellationToken token)
    {
        return await session.Events.FetchLatest<Incident>(id, token);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService/GetIncidentEndpoint.cs#L6-L19' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_get_incident' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

You can also use the [`[ReadAggregate]` attribute](/guide/durability/polecat/event-sourcing), or stream the stored JSON straight
to the response with [`StreamAggregate<T>`](/guide/http/polecat).

## Publishing or Handling Events

The Wolverine + Polecat combination comes with two main ways to process events:

[Event Forwarding](/guide/durability/polecat/event-forwarding) is a lightweight way to immediately publish events through Wolverine's messaging infrastructure. Note that event forwarding comes with **no ordering guarantees**.

[Event Subscriptions](/guide/durability/polecat/subscriptions) utilizes a **strictly ordered mechanism** to read in and process event data from the Polecat event store. Wolverine supports three modes:

1. Executing each event with a Wolverine message handler in strict order
2. Publishing the events as messages through Wolverine in strict order
3. User defined operations on a batch of events at a time

## Scaling Polecat Projections

Wolverine has the ability to distribute the asynchronous projections and subscriptions to Polecat events evenly across
an application cluster for better scalability. See [Projection/Subscription Distribution](/guide/durability/polecat/distribution) for more information.

## Observability

Both Polecat and Wolverine have strong support for OpenTelemetry tracing as well as emitting performance
metrics. See [Wolverine's Otel and Metrics](/guide/logging#open-telemetry) support for more information.

## Next Steps

* [Aggregate Handlers and Event Sourcing with Polecat](/guide/durability/polecat/event-sourcing) is the full reference
* [Event Modeling](/tutorials/event-modeling) goes from a workshop board to specifications and code
* [Multi-Tenancy](/tutorials/multi-tenancy)
