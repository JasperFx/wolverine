# Long-Running Operations and Status Endpoints <Badge type="tip" text="7.1" />

Some requests start work that takes longer than one HTTP request should. The usual answer over HTTP is the
asynchronous request-reply pattern, as in Azure's async request-reply and Google's long-running operations:

1. The endpoint accepts the request and answers `202 Accepted`, with a `Location` header for a status resource.
2. The client polls that resource until it reports a result or a failure.

Wolverine builds the second half for you when the work is a [saga](/guide/durability/sagas) or an
[actor](/guide/durability/actors), since both already keep their state somewhere durable. Return
`AcceptedOperation<TOperation>` from the endpoint that starts one. Wolverine then maps a status endpoint that reads the
saga or actor from its storage and reports where it stands.

## Reporting the Status

The saga says how its state maps to the answers of the status endpoint by implementing `IOperationStatus<TResult>`.
Wolverine never infers this from the saga's methods: what the interface reports is what the endpoint answers.

<!-- snippet: sample_operation_status_saga -->
<a id='snippet-sample_operation_status_saga'></a>
```cs
public record StartReport(string ReportId, int Pages);

public record FinishReport(string Id);

public record FailReport(string Id, string Reason);

public record ReportResult(int Pages);

// The saga says how its state maps to the answers of its status endpoint
public class ReportJob : Saga, IOperationStatus<ReportResult>
{
    public string Id { get; set; } = null!;
    public int Pages { get; set; }

    public OperationState Status { get; set; } = OperationState.Running;
    public ReportResult? Result { get; set; }
    public ProblemDetails? Problem { get; set; }

    public void Handle(FinishReport _)
    {
        Status = OperationState.Completed;
        Result = new ReportResult(Pages);

        // Not MarkCompleted(): these sagas are kept in memory, which cannot keep a completed saga for its status
        // endpoint. With durable saga storage, call MarkCompleted() and the saga is still kept for a while
    }

    public void Handle(FailReport message)
    {
        Status = OperationState.Failed;
        Problem = new ProblemDetails
        {
            Status = 422,
            Title = "The report could not be built",
            Detail = message.Reason
        };
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Compat.Tests/OperationStatusEndpoints6284.cs#L14-L53' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_operation_status_saga' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

| `Status`    | The status endpoint answers                                                                          |
|-------------|------------------------------------------------------------------------------------------------------|
| `Running`   | `200` with `{ "status": "Running", "result": ... }` and a `Retry-After` header                       |
| `Completed` | `200` with `{ "status": "Completed", "result": ... }`, the result inline                              |
| `Failed`    | the saga's `Problem` as `application/problem+json`, with its own `Status`, or `500` when that is not set |
| unknown id  | `404`, also once a completed saga is deleted after [the retention period](#reading-the-result-after-the-operation-completes) |

`Result` is written in every state, so a saga can report partial progress there while it runs.

### Reading the Result After the Operation Completes

The status endpoint reads the saga from its storage, and a saga normally disappears as soon as it calls
`MarkCompleted()`. So that a polling client sees "running, running, completed with the result" rather than
"running, running, `404`", a saga type that backs a status endpoint keeps its completed instances for **one day** by
default. Wolverine uses the same [saga retention](/guide/durability/sagas#keeping-completed-sagas) that
`[RetainWhenCompleted]` turns on: the completed saga is saved with `Saga.CompletedAt` set, and a node agent deletes it
once the period has passed. There is no extra table or row, and you don't need to put anything on the saga:

<!-- snippet: sample_operation_status_with_implied_retention -->
<a id='snippet-sample_operation_status_with_implied_retention'></a>
```cs
// No [RetainWhenCompleted]: because ImportEndpoint returns AcceptedOperation<ImportJob>, a completed ImportJob is kept
// for WolverineHttpOptions.OperationStatusRetention (one day by default) so its status endpoint can report the result
public class ImportJob : Saga, IOperationStatus<ImportResult>
{
    public Guid Id { get; set; }
    public string File { get; set; } = null!;

    public OperationState Status { get; set; } = OperationState.Running;
    public ImportResult? Result { get; set; }
    public ProblemDetails? Problem { get; set; }

    public void Handle(ImportFinished message)
    {
        Status = OperationState.Completed;
        Result = new ImportResult(File, message.Rows);
        MarkCompleted();
    }

    public void Handle(ImportFailed message)
    {
        Status = OperationState.Failed;
        Problem = new ProblemDetails { Title = "The import failed", Detail = message.Reason, Status = 422 };
        MarkCompleted();
    }

    public void Handle(ImportAbandoned message)
    {
        // Status is left as it was: the status endpoint still reports a completed saga as completed
        MarkCompleted();
    }

    // A message for an import that already completed comes here, never to Handle()
    public static void NotFound(ImportFinished message)
    {
        ImportJobLog.LateFinishes.Enqueue(message.Id);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/operation_status_retention_6483.cs#L385-L423' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_operation_status_with_implied_retention' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Until the saga is deleted, its status endpoint answers with its final `Completed` result or `Failed` problem. A saga
with `CompletedAt` set is reported as `Completed`, without a `Retry-After` header, even if its own `Status` still says
`Running`, so a client never polls a finished operation until the period runs out. Once the saga is deleted, the status
endpoint answers `404`, as it does for an id it never knew.

Change the period, or turn the implied retention off, when you map the endpoints:

```cs
app.MapWolverineEndpoints(opts =>
{
    // Keep completed operations for a week
    opts.OperationStatusRetention = TimeSpan.FromDays(7);

    // Or delete a completed saga right away, as Wolverine 7.0 did
    // opts.OperationStatusRetention = null;
});
```

A saga type's own retention always wins over this: `[RetainWhenCompleted]` on the saga type, or
`opts.Policies.RetainCompletedSagas()` for every saga type. Here the export is kept for a day by its own attribute,
whatever `OperationStatusRetention` says:

<!-- snippet: sample_operation_status_with_retained_saga -->
<a id='snippet-sample_operation_status_with_retained_saga'></a>
```cs
// Retained for a day after it completes, so its status endpoint can still report the result
[RetainWhenCompleted(Days = 1)]
public class ExportJob : Saga, IOperationStatus<ExportResult>
{
    public Guid Id { get; set; }
    public string File { get; set; } = null!;

    public OperationState Status { get; set; } = OperationState.Running;
    public ExportResult? Result { get; set; }
    public ProblemDetails? Problem { get; set; }

    public void Handle(ExportWritten message)
    {
        Status = OperationState.Completed;
        Result = new ExportResult(File, message.Rows);
        MarkCompleted();
    }

    public void Handle(ExportFailed message)
    {
        Status = OperationState.Failed;
        Problem = new ProblemDetails { Title = "The export failed", Detail = message.Reason };
        MarkCompleted();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/operation_status_saga_storage_6284.cs#L152-L178' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_operation_status_with_retained_saga' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A completed saga that is still kept is treated as a saga that no longer exists, exactly as with any retained saga:

* A later message for it goes to the saga's `NotFound` method for that message type, never to `Handle`, so a late or
  duplicate message cannot change the result the status endpoint reports. Without a `NotFound` method, the message
  fails with `UnknownSagaException`, as it would for a deleted saga.
* A message that would start the saga with the id of a completed one is logged and not handled.
* Starting a new operation over HTTP with the id of a completed one that is still kept fails, because the saga is
  inserted and that id is taken. Give every operation a new id, such as a new `Guid`, and this never comes up.

::: warning
Retention needs a saga storage that can keep completed sagas: the lightweight database tables, Marten, Polecat, Fisher,
EF Core, RavenDB or CosmosDB. A saga kept in memory is still deleted when it completes, so its status endpoint answers
`404` from then on. Wolverine logs a warning at startup for every status endpoint whose saga is stored that way.
:::

## Starting the Operation

Return `AcceptedOperation<TOperation>` with the identity of the saga or actor, as the response or the first item of a
tuple. The endpoint still starts the saga itself, here by returning the new saga as well:

<!-- snippet: sample_accepted_operation_endpoint -->
<a id='snippet-sample_accepted_operation_endpoint'></a>
```cs
public static class ReportEndpoints
{
    // 202 Accepted, Location: /reports/{id}/status
    [WolverinePost("/reports")]
    public static (AcceptedOperation<ReportJob>, ReportJob) Post(StartReport command)
    {
        var job = new ReportJob { Id = command.ReportId, Pages = command.Pages };
        return (new AcceptedOperation<ReportJob>(job.Id), job);
    }

    // The status endpoint's route, and the Retry-After while the report runs, chosen by the endpoint
    [WolverinePost("/customers/{customerId}/reports")]
    [OperationStatusEndpoint("/customers/{customerId}/report-status/{id}", RetryAfterSeconds = 30)]
    public static (AcceptedOperation<ReportJob>, ReportJob) PostForCustomer(string customerId, StartReport command)
    {
        var job = new ReportJob { Id = command.ReportId, Pages = command.Pages };
        return (new AcceptedOperation<ReportJob>(job.Id), job);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Compat.Tests/OperationStatusEndpoints6284.cs#L55-L75' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_accepted_operation_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`POST /reports` answers:

```http
HTTP/1.1 202 Accepted
Location: /reports/a1b2c3/status

{ "url": "/reports/a1b2c3/status", "id": "a1b2c3" }
```

`AcceptedOperation<T>` is an `AcceptResponse`. Wolverine finds it in the endpoint's declared response type, so return
it directly or as the first item of a tuple, not as one case of a union response. A strong-typed identity is written
into the route as its `Value`.

## The Status Route

By default, the status endpoint is `GET {starting route}/{id}/status`. Use `[OperationStatusEndpoint]` to change:

* the route, which must have an `{id}` parameter. Any other parameter must also be in the starting route, and is
  filled from the starting request. A [route prefix](/guide/http/routing) that applies to the starting endpoint
  applies to this route too.
* `RetryAfterSeconds`, the `Retry-After` header while the operation runs. It is 5 by default.
* `InheritAuthorization`, described below.

The second endpoint in the sample above answers with `Location: /customers/c-42/report-status/{id}`.

Wolverine refuses at startup:

* a type that is not a saga or an actor;
* a saga that does not implement `IOperationStatus<TResult>`;
* a status route without `{id}`;
* a default route that would have `{id}` twice;
* a status route that is already mapped.

The status endpoint is an ordinary Wolverine endpoint. It gets the application's middleware and policies, including
tenant detection, and it loads the saga the way `[Entity]` does, through the saga's own storage: Marten, Polecat,
Fisher, EF Core, the lightweight RDBMS saga tables, RavenDB, CosmosDB or the in-memory storage.

## Actors

An [actor](/guide/durability/actors) that does not implement `IOperationStatus<TResult>` gets a default status from
the progress of its [long-running step](/guide/durability/actors#long-running-work): the `ActorProgress` that
`IActorRegistry.ProgressAsync()` reports, asked of the node that owns the actor's slot.

| Latest step progress                               | Status                                 |
|----------------------------------------------------|----------------------------------------|
| none yet, `Started`, `Progressed` or `Interrupted` | `Running`                              |
| `Completed`                                        | `Completed`                            |
| `Failed` or `Cancelled`                            | `Failed`, as a 500 problem             |

The latest `ActorProgress` is the `result` in every state. To report something else, the actor implements
`IOperationStatus<TResult>` itself, exactly as a saga does.

<!-- snippet: sample_actor_operation_status_endpoint -->
<a id='snippet-sample_actor_operation_status_endpoint'></a>
```cs
public static class ActorOperationEndpoints
{
    // The cascaded starting message starts the actor in its own slot
    [WolverinePost("/imports")]
    public static (AcceptedOperation<ImportJobActor>, StartImportJob) StartImport(StartImportJob command) =>
        (new AcceptedOperation<ImportJobActor>(command.Id), command);

    [WolverinePost("/shipments")]
    public static (AcceptedOperation<ShipmentActor>, StartShipment) StartShipment(StartShipment command) =>
        (new AcceptedOperation<ShipmentActor>(command.Id), command);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Marten/actor_operation_status_6284.cs#L179-L192' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_operation_status_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Authorization

The status endpoint takes the authorization of the endpoint that starts the operation. Wolverine copies its
`[Authorize]` and `[AllowAnonymous]` data, its authorization policies and its requirements, whether they come from
attributes, conventions or policies. Set `InheritAuthorization = false` on `[OperationStatusEndpoint]` to authorize
the status endpoint some other way, for example with an `IHttpPolicy` that finds it through
`HttpChain.OperationStatusOf`.

## OpenAPI

Both endpoints describe themselves:

* The starting endpoint is a `202` with an `AcceptedOperation<T>` body.
* The status endpoint is a `200` with `OperationStatusResponse<TResult>`, a `404`, and a `500` `ProblemDetails`.

With [Microsoft.AspNetCore.OpenApi](/guide/http/metadata) on .NET 11, the `202` response also has an OpenAPI link
named `status` to the status operation. The link takes `id` from the `id` of the `202` body, and any other route
parameter from the starting request's path:

```json
"202": {
  "links": {
    "status": {
      "operationId": "GetStatusOfReportJob",
      "parameters": { "id": "$response.body#/id" }
    }
  }
}
```

Swashbuckle and NSwag describe both endpoints but not the link.

## Testing

The status endpoint is an ordinary endpoint, so test it with [Alba](/guide/http/integration-testing). Start the
operation, move the saga along with a message, and read the status again:

```cs
var start = await host.Scenario(x =>
{
    x.Post.Json(new StartReport(id, 12)).ToUrl("/reports");
    x.StatusCodeShouldBe(202);
});

var location = start.Context.Response.Headers.Location.ToString();

await host.InvokeMessageAndWaitAsync(new FinishReport(id));

var status = await host.Scenario(x => x.Get.Url(location));
```
