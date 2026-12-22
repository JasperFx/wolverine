# Event Sourcing and CQRS with Polecat

[Polecat](https://github.com/JasperFx/polecat) is the "Critter Stack" event store and document database for SQL Server. If you already know Marten, almost everything here will look familiar. The
[Marten version of this guide](/tutorials/cqrs-with-marten) goes deeper into what Wolverine does behind the scenes, and that applies here too.

::: tip
This guide assumes some familiarity with Event Sourcing nomenclature. For a complete working example, see the [PolecatIncidentService sample](https://github.com/JasperFx/wolverine/tree/main/src/Persistence/Polecat/PolecatIncidentService) in the Wolverine repository. All of the code below comes from that sample and its tests.
:::

::: tip Not every rule fits in one stream
This tutorial is all about the classic style of event sourcing, where every command works against one event stream and its aggregate.
When a business rule needs the state of more than one stream at once, like a capacity limit or uniqueness across streams, look at the
Dynamic Consistency Boundary (DCB) instead. See the [Event Sourcing with Dynamic Consistency Boundaries](https://jasperfx.net/news/event-sourcing-with-dynamic-consistency-boundaries)
tutorial, which covers Polecat as well as Marten and uses the same Wolverine programming model you're about to see here.
:::

Let's get the entire Wolverine + [Polecat](https://github.com/JasperFx/polecat) combination assembled and build a system using CQRS with Event Sourcing!

We're going to start with a simple, headless ASP.Net Core project:

```bash
dotnet new webapi
```

Next, add the `WolverineFx.Http.Polecat` Nuget to get Polecat, Wolverine itself, and the full Wolverine + Polecat integration
including the HTTP integration. Inside the bootstrapping in the `Program` file, we'll start with this to bootstrap Polecat. We'll come back to the `Snapshot` line [later](#snapshots-and-reading-the-current-state):

<!-- snippet: sample_polecat_incident_service_polecat -->
<a id='snippet-sample_polecat_incident_service_polecat'></a>
```cs
var connectionString = builder.Configuration.GetConnectionString("SqlServer") ?? localSqlServer;

builder.Services.AddPolecat(opts =>
    {
        opts.ConnectionString = connectionString;
        opts.DatabaseSchemaName = "incidents";

        // Keep the Incident document up to date in the same transaction that appends its events,
        // so a read straight out of the database is always consistent with the stream
        opts.Projections.Snapshot<Incident>(SnapshotLifecycle.Inline);
    })

    // This adds configuration with Wolverine's transactional outbox and
    // Polecat middleware support to Wolverine, and lets Wolverine spread
    // Polecat's asynchronous projections and subscriptions over the running nodes
    .IntegrateWithWolverine(x => x.UseWolverineManagedEventSubscriptionDistribution = true);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService/Program.cs#L18-L35' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_incident_service_polecat' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For Wolverine itself:

<!-- snippet: sample_polecat_incident_service_wolverine -->
<a id='snippet-sample_polecat_incident_service_wolverine'></a>
```cs
builder.Host.UseWolverine(opts =>
{
    // This is almost an automatic default to have
    // Wolverine apply transactional middleware to any
    // endpoint or handler that uses persistence services
    opts.Policies.AutoApplyTransactions();
});

// To add Wolverine.HTTP services to the IoC container
builder.Services.AddWolverineHttp();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService/Program.cs#L37-L48' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_incident_service_wolverine' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Next, add support for Wolverine.HTTP endpoints:

<!-- snippet: sample_polecat_incident_service_endpoints -->
<a id='snippet-sample_polecat_incident_service_endpoints'></a>
```cs
app.MapWolverineEndpoints();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService/Program.cs#L57-L59' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_incident_service_endpoints' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And lastly, add the extended command line support through JasperFx:

<!-- snippet: sample_polecat_incident_service_run -->
<a id='snippet-sample_polecat_incident_service_run'></a>
```cs
// Using the expanded command line options for the Critter Stack
// that are helpful for code generation, database migrations, and diagnostics
return await app.RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService/Program.cs#L61-L65' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_incident_service_run' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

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
in memory, shares it between all the tests, and starts every test with an empty event store. I'm using [xUnit.Net](https://xunit.net/) here, but
the Critter Stack supports [TUnit](https://github.com/thomhurst/TUnit) now too. The [Testing a Critter Stack Application](https://jasperfx.net/tutorials/testing/)
tutorial goes much deeper, including host pooling with Alba and testing asynchronous projections:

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
        [WriteAggregate("incidentId")] Incident incident)
    {
        return new IncidentCategorised(incident.Id, command.Category, command.CategorisedBy);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService/CategoriseIncident.cs#L8-L34' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_categoriseincident' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `[WriteAggregate]` attribute tells Wolverine to source the `Incident` from the `incidentId` route argument. Behind the scenes, Wolverine is using Polecat's `FetchForWriting` API to load the current `Incident`, and:

* The `Version` in the command is the version of the incident that the user was looking at. If the stream has moved on since, the response is a
  `409 Conflict`. See [Dealing with Concurrency](/tutorials/concurrency)
* `Validate()` runs first, with the same `Incident`, and can stop the request with a `ProblemDetails`. This is Wolverine's kind of [railway programming](/tutorials/railway-programming)
* An unknown incident is a 404
* The returned `IncidentCategorised` event is appended to the stream, and the transaction is committed

::: tip
`[WriteAggregate]` works the same way in message handlers, HTTP endpoints and gRPC services, so we recommend it everywhere. You
may also see `[Aggregate]` in older Wolverine.HTTP code. That's an HTTP only attribute from the `WolverineFx.Http.Polecat` package that does
the same thing.
:::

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
        [WriteAggregate] Incident incident)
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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService/CloseIncident.cs#L9-L34' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_closeincident' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It's still a pure function, so you can unit test all of those decisions without a database:

<!-- snippet: sample_polecat_unit_test_close_incident -->
<a id='snippet-sample_polecat_unit_test_close_incident'></a>
```cs
[Fact]
public void closing_an_incident()
{
    var incident = new Incident { Id = Guid.NewGuid() };
    var command = new CloseIncident(Guid.NewGuid(), 1);

    var (_, events, messages) = CloseIncidentEndpoint.Handle(command, incident);

    // One event for the stream
    events.Single().ShouldBe(new IncidentClosed(command.ClosedBy));

    // And one message, scheduled for three days from now
    var archive = messages.Single().ShouldBeOfType<DeliveryMessage<ArchiveIncident>>();
    archive.Message.IncidentId.ShouldBe(incident.Id);
    archive.Options.ScheduleDelay.ShouldBe(3.Days());
}

[Fact]
public void closing_an_incident_that_is_already_closed()
{
    var incident = new Incident { Id = Guid.NewGuid(), Status = IncidentStatus.Closed };

    var (_, events, messages) = CloseIncidentEndpoint.Handle(new CloseIncident(Guid.NewGuid(), 1), incident);

    events.ShouldBeEmpty();
    messages.ShouldBeEmpty();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService.Tests/when_closing_an_incident.cs#L17-L45' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_unit_test_close_incident' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Snapshots and Reading the Current State

By default, Polecat builds the `Incident` from its events every time it's needed. For longer streams, you can store a snapshot that is updated in the same transaction as the events:

```csharp
// Keep the Incident document up to date in the same transaction that appends its events,
// so a read straight out of the database is always consistent with the stream
opts.Projections.Snapshot<Incident>(SnapshotLifecycle.Inline);
```

That's the line you already saw in the `Program` file above.

### Streaming JSON Straight from Polecat

Here's the `GET` endpoint whose Url the `LogIncident` endpoint returned in its `Location` header:

<!-- snippet: sample_polecat_get_incident -->
<a id='snippet-sample_polecat_get_incident'></a>
```cs
public static class GetIncidentEndpoint
{
    [WolverineGet("/api/incidents/{id}")]
    public static StreamAggregate<Incident> Get(Guid id, IDocumentSession session)
        => new(session, id);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService/GetIncidentEndpoint.cs#L8-L16' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_get_incident' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`StreamAggregate<T>` comes from the `Polecat.AspNetCore` Nuget. See [Streaming JSON Responses](/guide/http/polecat#streaming-json-responses) for more:

* It writes the JSON stored in SQL Server right down to the HTTP response. Nothing is deserialized to the `Incident`
  .NET type just to immediately serialize it again
* An unknown incident is a 404
* The response carries the stream version as an `ETag`, and a request with a matching `If-None-Match` gets a `304`
* The endpoint's OpenAPI metadata comes from the `T`

### Reading the Aggregate as an Object

If you need the actual `Incident` object, for example to return something else made from it, use the [`[ReadAggregate]` attribute](/guide/durability/polecat/event-sourcing):

<!-- snippet: sample_polecat_get_incident_read_aggregate -->
<a id='snippet-sample_polecat_get_incident_read_aggregate'></a>
```cs
public record IncidentSummary(Guid Id, IncidentStatus Status, bool WaitingOnAgent);

public static class GetIncidentSummaryEndpoint
{
    [WolverineGet("/api/incidents/{id}/summary")]
    public static IncidentSummary Get([ReadAggregate] Incident incident)
        => new(incident.Id, incident.Status, incident.HasOutstandingResponseToCustomer);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Polecat/PolecatIncidentService/GetIncidentEndpoint.cs#L18-L28' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polecat_get_incident_read_aggregate' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

An unknown incident is a 404 here too.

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
* [The Critter Stack on .NET Aspire](https://jasperfx.net/tutorials/aspire/) runs the Marten version of this IncidentService from an Aspire AppHost
* [Event Modeling](/tutorials/event-modeling) goes from a workshop board to specifications and code
* [Multi-Tenancy](/tutorials/multi-tenancy)
