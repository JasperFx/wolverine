# Exception Handling

Wolverine supports an `OnException` / `OnExceptionAsync` naming convention for middleware methods that allows you to handle exceptions thrown during endpoint execution. This is the recommended approach for structured exception handling in Wolverine HTTP endpoints.

## Handler-Level Exception Handling

The simplest approach is to add `OnException` methods directly on your endpoint class. The first parameter must be the exception type to catch:

<!-- snippet: sample_on_exception_handler_level -->
<a id='snippet-sample_on_exception_handler_level'></a>
```cs
/// <summary>
/// Handler-level OnException: the exception handler is a method on the same class
/// as the endpoint handler itself
/// </summary>
public static class OnExceptionEndpoints
{
    [WolverineGet("/on-exception/simple")]
    public static string SimpleEndpointThatThrows()
    {
        throw new CustomHttpException("Something went wrong");
    }

    public static ProblemDetails OnException(CustomHttpException ex)
    {
        return new ProblemDetails
        {
            Status = 500,
            Detail = ex.Message,
            Title = "Custom Error"
        };
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/OnExceptionEndpoints.cs#L22-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_on_exception_handler_level' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Key behaviors:
- The exception is **swallowed** after `OnException` handles it -- no re-throw
- Returning `ProblemDetails` writes a proper `application/problem+json` response
- If no `OnException` method matches the thrown exception type, the exception propagates normally

## Multiple Exception Types

You can define multiple `OnException` methods for different exception types. Wolverine automatically orders catch blocks by specificity -- the most derived exception types are matched first:

<!-- snippet: sample_on_exception_specific -->
<a id='snippet-sample_on_exception_specific'></a>
```cs
/// <summary>
/// Handler with multiple exception handlers, testing specificity ordering
/// </summary>
public static class MultipleExceptionEndpoints
{
    [WolverineGet("/on-exception/specific")]
    public static string EndpointThatThrowsSpecific()
    {
        throw new SpecificHttpException("Specific error", 422);
    }

    [WolverineGet("/on-exception/general")]
    public static string EndpointThatThrowsGeneral()
    {
        throw new CustomHttpException("General error");
    }

    // More specific — should be matched first for SpecificHttpException
    public static ProblemDetails OnException(SpecificHttpException ex)
    {
        return new ProblemDetails
        {
            Status = ex.StatusCode,
            Detail = ex.Message,
            Title = "Specific Error"
        };
    }

    // Less specific — catches CustomHttpException (but not SpecificHttpException)
    public static ProblemDetails OnException(CustomHttpException ex)
    {
        return new ProblemDetails
        {
            Status = 500,
            Detail = ex.Message,
            Title = "General Error"
        };
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/OnExceptionEndpoints.cs#L48-L89' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_on_exception_specific' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Async Exception Handlers

Use `OnExceptionAsync` for async exception handling:

<!-- snippet: sample_on_exception_async -->
<a id='snippet-sample_on_exception_async'></a>
```cs
/// <summary>
/// Async OnException handler
/// </summary>
public static class AsyncExceptionEndpoints
{
    [WolverineGet("/on-exception/async")]
    public static string EndpointThatThrowsForAsync()
    {
        throw new CustomHttpException("Async error");
    }

    public static Task<ProblemDetails> OnExceptionAsync(CustomHttpException ex)
    {
        var problem = new ProblemDetails
        {
            Status = 500,
            Detail = ex.Message,
            Title = "Async Error"
        };
        return Task.FromResult(problem);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/OnExceptionEndpoints.cs#L91-L115' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_on_exception_async' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Combining with Finally

`OnException` works with `Finally` methods. When an exception is thrown and caught by `OnException`, the `Finally` block still runs:

<!-- snippet: sample_on_exception_with_finally -->
<a id='snippet-sample_on_exception_with_finally'></a>
```cs
/// <summary>
/// OnException combined with Finally, testing interaction
/// </summary>
public static class ExceptionWithFinallyEndpoints
{
    public static readonly List<string> Actions = new();

    [WolverineGet("/on-exception/with-finally")]
    public static string EndpointWithFinally()
    {
        Actions.Add("Handler");
        throw new CustomHttpException("Error with finally");
    }

    public static ProblemDetails OnException(CustomHttpException ex)
    {
        Actions.Add("OnException");
        return new ProblemDetails
        {
            Status = 500,
            Detail = ex.Message,
            Title = "Error"
        };
    }

    public static void Finally()
    {
        Actions.Add("Finally");
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/OnExceptionEndpoints.cs#L117-L149' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_on_exception_with_finally' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The execution order is: Handler (throws) -> OnException -> Finally

## Exception Handling as Middleware

You can also apply `OnException` handlers as middleware across multiple endpoints:

<!-- snippet: sample_on_exception_middleware -->
<a id='snippet-sample_on_exception_middleware'></a>
```cs
/// <summary>
/// A middleware class that provides exception handling via the OnException convention.
/// Applied globally via AddMiddleware in Program.cs
/// </summary>
public static class GlobalExceptionMiddleware
{
    public static ProblemDetails OnException(CustomHttpException ex)
    {
        return new ProblemDetails
        {
            Status = 500,
            Detail = ex.Message,
            Title = "Global Error Handler"
        };
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/OnExceptionMiddleware.cs#L6-L24' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_on_exception_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Register it in your application setup:

```csharp
app.MapWolverineEndpoints(opts =>
{
    // Apply to all endpoints
    opts.AddMiddleware(typeof(GlobalExceptionMiddleware));

    // Or apply to specific endpoints
    opts.AddMiddleware(typeof(GlobalExceptionMiddleware),
        chain => chain.Method.HandlerType.Namespace == "MyApp.Api");
});
```

### More than one middleware catching the same exception type <Badge type="tip" text="6.62" />

It's possible to end up with two middleware types that both have an `OnException` method for the same
exception type, for example `MapMartenConcurrencyFailuresToConflict()` next to your own
`ConcurrencyException` middleware. In that case Wolverine puts both `OnException` methods in the same
`catch` block, in the order the middleware was registered. If the first one writes a response, returns a
value that ends the request, or rethrows, the later ones never run, just as a `Before` method that stops the
chain keeps the later middleware from running. The same applies to message handlers.

::: tip
If there is any doubt about which `OnException` method runs first, or how the catch blocks are ordered by
exception type, don't depend on the conventions. Write an explicit `try/catch` in your handler or endpoint
method instead, where the order is right there in your own code. Either way, the generated code is the final
word on what actually happens. Use `dotnet run -- codegen preview` or `codegen write` to look at the
`catch` blocks Wolverine generated for that chain. See [Working with Code Generation](/guide/codegen).
:::

## Concurrency Conflicts as 409 <Badge type="tip" text="6.39" />

An endpoint using `[WriteAggregate]`, `[Aggregate]`, or any chain that commits a session can lose an
optimistic concurrency race -- two clients posting to the same aggregate at the same time. Without a handler
the exception escapes the endpoint as an unhandled **500**, even though nothing went wrong with the data:
optimistic concurrency did its job. **409 Conflict** is the honest status for that.

From Wolverine 7.0 this mapping is **on by default** for the transactional chains: Wolverine.Http applies
`MapConcurrencyFailuresToConflict()` for you unless you configure it yourself. Opt out with
`opts.DoNotMapConcurrencyFailuresToConflict()`, or call `opts.RestoreV6Defaults()` in `UseWolverine` for every 6.x
default. In 6.x it was a one line opt in, and calling it yourself still works -- your call replaces the default,
so its filter and ProblemDetails factory are the ones used:

```csharp
app.MapWolverineEndpoints(opts =>
{
    // Marten. On Polecat or Fisher, MapConcurrencyFailuresToConflict()
    opts.MapMartenConcurrencyFailuresToConflict();
});
```

That single call does everything the hand written recipe below used to: it maps every
`JasperFx.ConcurrencyException` (which includes `StreamLockedException`), `ExistingStreamIdCollisionException`
**and** `DuplicateNaturalKeyException` to a 409 `ProblemDetails`, applies
to the transactional chains, and stamps `ProducesProblem(409)` so your OpenAPI document advertises the
conflict. It takes the same optional predicate `AddMiddleware` does if you want to narrow it further:

```csharp
opts.MapMartenConcurrencyFailuresToConflict(chain => chain.Method.HandlerType == typeof(OrderEndpoints));
```

"Transactional" includes the chains a policy makes transactional, such as an endpoint that takes an
`IDocumentSession` under `opts.Policies.AutoApplyTransactions()`. The mapping is applied after the chain policies
have run, so its filter sees the same settled `chain.IsTransactional` as the OpenAPI metadata. <Badge type="tip" text="7.0" />

The default filter, `ConflictMapping.IsTransactionalOrRelaysToHandlers`, also covers an endpoint that takes
`IMessageBus` or `IMessageContext` and is not a `GET` or `QUERY`. <Badge type="tip" text="7.2" /> Such an endpoint commits
nothing itself, but when it relays to a handler with `bus.InvokeAsync()`, a concurrency failure in that handler's
transaction comes back out of `InvokeAsync()`. Before 7.2 that answered 500; it is now the same 409 ProblemDetails,
and the endpoint's OpenAPI description lists the 409. Pass `ConflictMapping.IsTransactional` as the filter for the
7.0 behaviour. A `GET` or `QUERY` endpoint that only reads is not transactional under `AutoApplyTransactions()` from
7.2, so its OpenAPI description lists no 409; see
[Read-only HTTP Endpoints](/guide/durability/marten/transactional-middleware#read-only-http-endpoints).

```csharp
public static class ClaimEndpoint
{
    // Not transactional itself: the ClaimSlot handler commits, and its ConcurrencyException
    // (or DcbConcurrencyException) comes back out of InvokeAsync() as a 409 ProblemDetails
    [WolverinePost("/slots/claim")]
    public static Task Post(ClaimSlot command, IMessageBus bus) => bus.InvokeAsync(command);
}
```

### A 409 from Any Endpoint <Badge type="tip" text="7.2" />

The filter decides which endpoints handle a conflict in their own generated code and describe the 409 in OpenAPI. From
7.2 a concurrency failure that escapes **any** other endpoint is answered with the same 409 ProblemDetails as well,
rather than a 500: a `GET`, an endpoint that calls `SaveChangesAsync()` on a session it was given without being
transactional, an endpoint calling a service that throws one. Every exception the mapping covers counts, along with:

- `DcbConcurrencyException` and `SagaConcurrencyException`, which are `ConcurrencyException`s
- EF Core's `DbUpdateConcurrencyException`, recognized by name since Wolverine.Http does not reference EF Core
- RavenDB's `Raven.Client.Exceptions.ConcurrencyException` and its subclasses, also recognized by name <Badge type="tip" text="7.3" />
- an `AggregateException` made of nothing but these

The ProblemDetails factory passed to `MapConcurrencyFailuresToConflict(toProblemDetails: ...)` shapes these 409s too.
An endpoint with [error policies](#error-policies-on-http-endpoints) leaves the failure to them first, exactly as an endpoint under the
filter does: a retry runs before the 409, and `Discard()` lets the exception go on up the pipeline. A response that has
already started is left alone.

The OpenAPI description lists the 409 `application/problem+json` on every endpoint that can write to a store
(`ConflictMapping.CanWriteToAStore`), not only on the ones the filter selects. That covers an endpoint that:

- is transactional
- takes `IMessageBus` or `IMessageContext`
- returns cascaded messages, side effects or storage actions
- takes a session, a `DbContext` or another store service, or loads through `[Entity]`, an aggregate, a saga,
  `[WriteModel]` or a DCB boundary

A `GET` or `QUERY` that only reads, which `AutoApplyTransactions()` leaves without a transaction, lists no 409, and a
409 the endpoint declares itself is not listed twice. An endpoint that touches no store, like one that throws a
`ConcurrencyException` from its own code, still answers 409 but doesn't list it.

To confine the 409 and its description to the filtered endpoints, as before 7.2, turn the rest off:

```csharp
app.MapWolverineEndpoints(opts =>
{
    // A concurrency failure outside the filter escapes as a 500 again
    opts.AnswerConcurrencyFailuresOnEveryEndpoint = false;
});
```

`DoNotMapConcurrencyFailuresToConflict()` and `RestoreV6Defaults()` turn the whole mapping off, this included.

### Retrying a Concurrency Failure Before Answering 409

Often the better answer to a lost race is to try again with fresh state. `InvokeAsync()` honors the handler's error
handling policies, so a retry policy on the handler runs the whole handler again -- reloading the aggregate or the
DCB boundary -- before the exception reaches the endpoint. Only when the retries are spent does the endpoint answer
409:

```csharp
builder.Host.UseWolverine(opts =>
{
    // Retry a handler that lost an optimistic concurrency race, with a growing and randomized
    // pause so that competing requests spread out. DcbConcurrencyException derives from
    // ConcurrencyException, so a DCB boundary conflict is retried too
    opts.OnException<ConcurrencyException>()
        .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds())
        .WithFullJitter();
});
```

To retry only some handlers, put the policy on the handler instead, with
`[RetryNow(typeof(ConcurrencyException), 50, 100, 250)]` or in a `static void Configure(HandlerChain chain)` method.
Keep the cooldowns short: the HTTP request is waiting on them.

Since 7.2 an application-wide rule like this one applies to HTTP endpoints as well. Its retries are not applied twice
<Badge type="tip" text="7.4.1" />: when `InvokeAsync()` throws an exception back to the endpoint after the handler's
error policies were done with it, the endpoint skips the application-wide **retries** for that exception, so the request
is not run again and the handler's retries do not start over. One `RetryTimes(2)` runs the handler three times, not
nine. Everything else stays as it was: an application-wide action that ends the request, such as
`RespondWithProblemDetails()` or `Discard()`, still applies to the relayed exception, including one that follows the
retries (`RetryTimes(2).Then.RespondWithProblemDetails(503)` answers 503 once the handler's three runs are spent). Rules
declared on the endpoint itself or in `MapWolverineEndpoints()` still apply in full, retries included, and an exception
the endpoint throws itself still gets the application-wide retries.

::: warning
A filter you pass to `AddMiddleware()` yourself still runs *before* the chain policies, so
`chain => chain.IsTransactional` there misses the chains `AutoApplyTransactions()` makes transactional. To key your
own middleware on that flag, apply it from an `IHttpPolicy`, which runs after the chain policies:

```csharp
public class MyMiddlewareOnTransactionalChains : IHttpPolicy
{
    public void Apply(IReadOnlyList<HttpChain> chains, GenerationRules rules, IServiceContainer container)
    {
        var middleware = new MiddlewarePolicy();
        middleware.AddType(typeof(MyMiddleware));
        middleware.Apply(chains.Where(x => x.IsTransactional).ToArray(), rules, container);
    }
}

// In MapWolverineEndpoints()
opts.AddPolicy<MyMiddlewareOnTransactionalChains>();
```
:::

By default `Detail` is the exception message, which carries stream or document ids and CLR type names. The
`See https://wolverinefx.io/errors/...` line that ends the message of Wolverine's own exceptions is left out of
`Detail` <Badge type="tip" text="7.0" />, as it is for the unknown tenant 404 below. <!-- Jeremy to review -->
Pass a
factory to shape the whole `ProblemDetails` yourself -- `Detail`, `Type`, extension members:

```csharp
opts.MapMartenConcurrencyFailuresToConflict(
    toProblemDetails: ex => new ProblemDetails
    {
        Status = 409,
        Title = "Conflict",
        Detail = "The resource was modified by another request. Fetch the current version and retry."
    });
```

The factory is also accepted by `MapPolecatConcurrencyFailuresToConflict()` and `MapConcurrencyFailuresToConflict()`.
A `null` `Status` is filled in as 409.

::: tip Which call do I want?
| Store | Call |
| --- | --- |
| Marten | `opts.MapMartenConcurrencyFailuresToConflict()` |
| Polecat, Fisher, or no event store | `opts.MapConcurrencyFailuresToConflict()` |

`MapConcurrencyFailuresToConflict()` is one mapping over the shared JasperFx.Events exception types:

* `JasperFx.ConcurrencyException` and everything deriving from it, including
  `JasperFx.Events.StreamLockedException`, which `FetchForExclusiveWriting` throws on a contended stream (a
  `ConcurrencyException` since JasperFx 3.0), and `JasperFx.Events.DcbConcurrencyException`, which a
  [Dynamic Consistency Boundary](/guide/durability/marten/event-sourcing#dynamic-consistency-boundary-dcb) commit throws when another request appended
  an event matching its tag query first. `DcbConcurrencyException` derives from `ConcurrencyException`, so it needs
  nothing of its own
* `JasperFx.Events.ExistingStreamIdCollisionException`, which `StartStream` throws when the stream id is already
  taken <Badge type="tip" text="7.0" />
* `JasperFx.Events.DuplicateNaturalKeyException`, a second stream claiming a natural key that another stream already
  has <Badge type="tip" text="7.0" /> <!-- Jeremy to review -->

Marten 10, Polecat 6 and Fisher 2 all throw those shared types, so the core call covers every store, and the 7.0
default is the core call. `MapMartenConcurrencyFailuresToConflict()` and `MapPolecatConcurrencyFailuresToConflict()`
still work and do the same thing.

Before Marten 10, `Marten.Exceptions.StreamLockedException` derived from `MartenException` instead, so
`MapConcurrencyFailuresToConflict()` alone left Marten's exclusive locking path returning 500s and
`MapMartenConcurrencyFailuresToConflict()` added Marten's type. Wolverine 7.0 removed the
`MartenStreamLockedMiddleware` and `PolecatStreamLockedMiddleware` classes that did that.
:::

A commit that fails more than one version check at once -- two `[UseOptimisticConcurrency]` documents in one
Marten session, say -- throws an `AggregateException` with one `ConcurrencyException` per failed check. The
mapping covers that too, but only when *every* inner exception is a concurrency failure. It does so with an
`OnExceptionFilter` method, which you can use yourself: a `public static bool OnExceptionFilter(TException)`
declared next to an `OnException(TException)` method, on middleware or on a handler type, is generated as a
`catch (TException ex) when (...)` clause. An exception the filter rejects is not swallowed or rethrown from
inside the clause; it falls through to the sibling `OnException` clauses (an `OnException(Exception)`, for
instance), exactly as if the filtered clause were not there.

## Unknown Tenants as 404 <Badge type="tip" text="6.39" />

There are two different tenancy failures on an HTTP request, and only one of them was handled:

| Failure | Meaning | Status |
| --- | --- | --- |
| **Missing** tenant id | "you did not say which tenant" | 400, already handled by `[RequiresTenant]` / `TenantId.AssertExists()` |
| **Unknown** tenant id | "the tenant you named does not exist" | was an unhandled **500** |

An unknown tenant id throws `JasperFx.MultiTenancy.UnknownTenantIdException` from the store or from
Wolverine's own tenant sources. That is a client side error, so from Wolverine 7.0 Wolverine.Http applies this
mapping **by default** (it was opt-in in 6.x, and calling it yourself still works):

```csharp
app.MapWolverineEndpoints(opts =>
{
    opts.MapUnknownTenantToNotFound();
});
```

Opt out with `opts.DoNotMapUnknownTenantToNotFound()`, or call `opts.RestoreV6Defaults()` in `UseWolverine` for
every 6.x default. The mapping maps the exception to a 404 `ProblemDetails` titled `Unknown tenant` (or
`Disabled tenant` for a `DisabledTenantException`, which derives from it), and stamps `ProducesProblem(404)` on the tenanted
chains so your OpenAPI document advertises it. It applies by default to chains declared `[RequiresTenant]` or
`[MaybeTenanted]` -- a chain that resolves no tenant cannot fail to resolve one -- and takes the same optional
predicate the other mappings do.

From Wolverine 7.4, two more cases are covered:

* **An unknown tenant found out when the session is opened.** With a database per tenant in Marten, Polecat or Fisher,
  the store throws `UnknownTenantIdException` as the endpoint's session is opened. That happens before the endpoint's
  own code runs, and it used to escape as a 500 even with the mapping on. It's a 404 now
* **Applications that detect a tenant id for every endpoint.** If you configure `opts.TenantId` (for example
  `opts.TenantId.IsRouteArgumentNamed("tenant")`), every endpoint that isn't marked `[NotTenanted]` resolves a tenant,
  so the default mapping now applies to those endpoints too, with no `[RequiresTenant]` needed

::: tip Why 404 and not 400
404 reads as "the thing you addressed does not exist", which keeps 400 meaning "you did not say which
tenant". Collapsing both onto one status loses the distinction a caller needs to tell a routing bug from a
provisioning one.
:::

For **message handlers** the equivalent guidance is `OnException<UnknownTenantIdException>().MoveToErrorQueue()`
-- never retry it, since it is deterministic.

### Rolling your own

If you want different status codes, a different `ProblemDetails` shape, or extra exception types, the
`OnException` middleware convention is all you need. There are two exception types to cover, and the second
one is easy to miss:

<!-- snippet: sample_marten_concurrency_exception_middleware -->
<a id='snippet-sample_marten_concurrency_exception_middleware'></a>
```cs
/// <summary>
/// Maps Marten's commit time concurrency failures onto a 409 ProblemDetails response
/// instead of letting them escape as an unhandled 500
/// </summary>
public static class MartenConcurrencyExceptionMiddleware
{
    // Every optimistic concurrency failure -- EventStreamUnexpectedMaxEventIdException from the
    // event store, document level concurrency violations, and since JasperFx 3.0 the
    // StreamLockedException that FetchForExclusiveWriting throws on a contended stream -- derives
    // from JasperFx.ConcurrencyException, so one handler covers them
    public static ProblemDetails OnException(ConcurrencyException ex)
    {
        return new ProblemDetails
        {
            Status = 409,
            Title = "Conflict",
            Detail = ex.Message
        };
    }

    // StartStream with an id that is already taken throws ExistingStreamIdCollisionException,
    // which is NOT a ConcurrencyException, so it needs its own handler
    public static ProblemDetails OnException(ExistingStreamIdCollisionException ex)
    {
        return new ProblemDetails
        {
            Status = 409,
            Title = "Conflict",
            Detail = ex.Message
        };
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Marten/ConcurrencyEndpoints.cs#L45-L80' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_concurrency_exception_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning `StreamLockedException` before Marten 10
`EventStreamUnexpectedMaxEventIdException`, document level concurrency violations and, since JasperFx 3.0,
`JasperFx.Events.StreamLockedException` all derive from `JasperFx.ConcurrencyException`, so a single handler
covers them. Before Marten 10, `Marten.Exceptions.StreamLockedException` -- what `FetchForExclusiveWriting` throws
on a contended stream -- derived from `MartenException` instead, and a recipe that caught only
`ConcurrencyException` silently left the exclusive locking path returning 500s. Wolverine 7 requires
Marten 10, so that trap is gone. `ExistingStreamIdCollisionException` is not a `ConcurrencyException` on any
version.
:::

Register it across the endpoints that commit Marten sessions:

```csharp
app.MapWolverineEndpoints(opts =>
{
    opts.AddMiddleware(typeof(MartenConcurrencyExceptionMiddleware),
        chain => chain.IsTransactional);
});
```

If you would rather advertise the conflict in your OpenAPI document -- so generated clients know 409 is a
possible response -- add a small `IHttpPolicy` that stamps the metadata on the same chains:

```csharp
public class ConcurrencyProblemPolicy : IHttpPolicy
{
    public void Apply(IReadOnlyList<HttpChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains.Where(x => x.IsTransactional))
        {
            chain.Metadata.ProducesProblem(409);
        }
    }
}
```

Applications that adopt client supplied `If-Match` preconditions may prefer **412 Precondition Failed** to 409
-- the status is just a number in your own handler, so use whichever dialect your API speaks.

::: tip Give exclusive locking a short timeout
`FetchForExclusiveWriting` waits on a database lock rather than failing immediately, and only surfaces
`StreamLockedException` once the command times out -- **30 seconds** by default, which no HTTP request should
ever spend. Open the session with a short `SessionOptions.Timeout` so a contended stream becomes a prompt 409.
:::

## Return Value Semantics

`OnException` methods support the same return value semantics as `Before` middleware methods:

| Return Type | Behavior |
|------------|----------|
| `void` / `Task` | Exception is swallowed, no response body written |
| `ProblemDetails` | Writes `application/problem+json` response |
| `IResult` | Executes the `IResult` (e.g., `Results.StatusCode(503)`) |
| `HandlerContinuation` | Controls whether processing continues |
| `OutgoingMessages` | Publishes cascading messages |

## How It Works

At code generation time, Wolverine wraps your endpoint handler in a `try/catch/finally` block:

```csharp
// Generated code (simplified)
try
{
    // Before middleware
    // Handler execution
    // After middleware / resource writing
}
catch (SpecificHttpException specificHttpException)
{
    var problemDetails = OnException(specificHttpException);
    await WriteProblems(problemDetails, httpContext);
    return;
}
catch (CustomHttpException customHttpException)
{
    var problemDetails = OnException(customHttpException);
    await WriteProblems(problemDetails, httpContext);
    return;
}
finally
{
    Finally();
}
```

Catch blocks are ordered by inheritance depth, with the most specific exception types first. This is computed at build time -- there is no runtime reflection or if/else branching.

## Using the Attribute

You can also mark methods with the `[WolverineOnException]` attribute instead of relying on the naming convention:

```csharp
public static class MyMiddleware
{
    [WolverineOnException]
    public static ProblemDetails HandleError(CustomHttpException ex)
    {
        return new ProblemDetails
        {
            Status = 500,
            Detail = ex.Message
        };
    }
}
```

## Interaction with Error Handling Policies

The `OnException` convention runs first. If one of your `OnException` methods catches the exception, it is handled,
and the error policies below never see it. Only an exception that escapes the endpoint completely reaches them.

## Error Policies on HTTP Endpoints <Badge type="tip" text="7.2" />

HTTP endpoints use the same `OnException<T>()` [error policy grammar](/guide/handlers/error-handling) as message
handlers. Retrying a request is the main use: an endpoint that loses a Dynamic Consistency Boundary or optimistic
concurrency race can decide again on fresh data instead of answering 409 straight away.

Policies are declared at three levels. They are consulted in this order, so the most specific wins:

1. **The endpoint.** Use the `[RetryNow]` and `[MaximumAttempts]` attributes, `[DeferToMessageOn]`, or the grammar
   in a `Configure(HttpChain)` method or an `IHttpPolicy`.
2. **Every HTTP endpoint.** Declare these in `MapWolverineEndpoints()`.
3. **The whole application.** These are the shared `opts.Policies.OnException()` rules that message handlers use
   too. Turn them off for HTTP with `opts.ApplyGlobalErrorPolicies = false` inside `MapWolverineEndpoints()`.
   `opts.RestoreV6Defaults()` in `UseWolverine()` turns them off too, as 6.x never applied them to an endpoint, and an
   explicit `ApplyGlobalErrorPolicies` setting wins over both.

```csharp
builder.Host.UseWolverine(opts =>
{
    // Applies to message handlers AND to HTTP endpoints
    opts.Policies.OnException<NpgsqlException>().RetryWithCooldown(50.Milliseconds(), 250.Milliseconds());
});

app.MapWolverineEndpoints(opts =>
{
    // Every HTTP endpoint, ahead of the application-wide rules
    opts.OnException<DcbConcurrencyException>().RetryTimes(2);

    // The total time one request may spend on retries. 2 seconds by default
    opts.RetryBudget = 1.Seconds();
});

public static class BookSeatEndpoint
{
    // This endpoint only, ahead of everything above
    [RetryNow(typeof(DcbConcurrencyException), 0, 25, 100)]
    [MaximumAttempts(4)]
    [WolverinePost("/seats/book")]
    public static SeatBooked Post(BookSeat command, [DcbModel] SeatAvailability seats) => /* decide */;
}

public static class CancelSeatEndpoint
{
    public static void Configure(HttpChain chain)
    {
        chain.RetryBudget = 500.Milliseconds();
        chain.OnException<DcbConcurrencyException>()
            .RetryWithCooldown(10.Milliseconds(), 50.Milliseconds())
            .Then.RespondWithProblemDetails(503);
    }

    [WolverinePost("/seats/cancel")]
    public static SeatCancelled Post(CancelSeat command, [DcbModel] SeatAvailability seats) => /* decide */;
}
```

### What each action means for a request

A rule is read the same way `IMessageBus.InvokeAsync()` reads it. The first rule that matches the exception and has
an action for the current attempt decides. A rule that has run out of attempts passes the decision on to the next
rule.

| Action                                                  | On an HTTP endpoint                                                                                                                       |
|---------------------------------------------------------|-------------------------------------------------------------------------------------------------------------------------------------------|
| `RetryOnce()`, `RetryTimes()`, `RetryWithCooldown()`    | Runs the whole request again. See [what a retry runs again](#what-a-retry-runs-again).                                                     |
| `[MaximumAttempts]`                                     | Caps the number of attempts, retries included. When the cap is reached, the action after the retries runs.                               |
| `Discard()`                                             | Lets the exception propagate up the ASP.NET Core pipeline. Nothing in the endpoint answers for it, including the 409 conflict mapping. |
| `RespondWithProblemDetails(status)`                     | Answers with a `ProblemDetails` of that status.                                                                                           |
| `RespondWith(e => TypedResults...)`                     | Answers with a typed result. The result type describes itself to OpenAPI.                                                                 |
| `DeferToMessage()`, `[DeferToMessageOn]`                | Hands the request to a durable local queue as a message and answers 202 Accepted. See [deferring](#deferring-a-request-to-a-message).     |
| `MoveToErrorQueue()`, `[MoveToErrorQueueOn]` <Badge type="tip" text="7.2" /> | Declared for HTTP, on the endpoint or in `MapWolverineEndpoints()`: lets the exception bubble up. It decides, so no later rule runs, not even an application-wide retry. The endpoint answers the way it would with no policy: the 409 [conflict mapping](#concurrency-conflicts-as-409) for a concurrency failure, an `OnCommitFailed` method if it has one. Unlike `Discard()`, the endpoint's own handling still answers. In the shared application-wide rules it is passed over like the actions below. |
| Requeue, scheduled retry, `[ScheduleRetry]`, `[RequeueOn]`, pausing a listener, `DoThenRetry()`, custom actions | Message handlers only. Wherever they are declared, they are logged at Debug level and passed over for a request, and the decision passes to the next rule, as `InvokeAsync()` does. Before 7.2 they were refused at startup when declared for HTTP; now the application starts. |

#### Opting one command out of an application-wide concurrency retry <Badge type="tip" text="7.2" />

The same rule can serve message handlers and endpoints. Retry a lost optimistic concurrency race everywhere, and opt out
the commands that carry the version they expect, because a retry can never succeed for them:

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.Policies.OnException<ConcurrencyException>()
        .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds())
        .Then.ScheduleRetry(5.Seconds())
        .Then.MoveToErrorQueue();
});

public static class RenameCartEndpoint
{
    // The command says which version it expects. Retrying can't help, so answer 409 at once
    [MoveToErrorQueueOn(typeof(ConcurrencyException))]
    [WolverinePost("/carts/{id}/rename")]
    public static CartRenamed Post(RenameCart command, [WriteAggregate] Cart cart) => new(command.Name);
}
```

On a message handler, `[MoveToErrorQueueOn]` moves the message to the error queue at once. On an HTTP endpoint it answers
409 at once, with no retry. Without the attribute, an endpoint runs the cooldown retries first and then answers 409. The
scheduled retry and the error queue are passed over for a request.

An action on its own decides what happens. After `.Then`, it runs once the retries before it are used up. That
happens when their attempts run out, when `[MaximumAttempts]` is reached, or when the retry budget runs out:

```csharp
chain.OnException<DcbConcurrencyException>()
    .RetryWithCooldown(10.Milliseconds(), 50.Milliseconds())
    .Then.DeferToMessage();
```

When no action is left, the endpoint answers as it would without any policy. A concurrency failure is still
[the 409](#concurrency-conflicts-as-409), an [`OnCommitFailed`](#oncommitfailed) method still runs, and any other
exception escapes the endpoint as before.

### What a retry runs again

Each retry is a fresh unit of work. Wolverine runs the endpoint's generated code again from the start:

* A new container scope. Anything scoped to the request is built again, such as a `DbContext`.
* A new Marten, Polecat or Fisher session and a new message context. Anything the failed attempt cascaded or
  published inside its transaction is discarded with its outbox. It is never sent.
* `Load`, `Before`, `Validate` and the endpoint run again, so the decision is made again on current data.
* The request body is buffered and read again from the start.
* The response is reset. Headers and the status code the failed attempt set are removed. Headers set earlier by
  other ASP.NET Core middleware are kept.

::: warning
Without a transaction there is no outbox. A message that a non-transactional endpoint sent before it failed has
already been sent. Retrying such an endpoint sends it again.
:::

A request is not retried when:

* the client has aborted the request. A retry stops even while it waits out a cooldown.
* the failed attempt has already started writing the response, as a streaming endpoint does.
* the retry, or its cooldown, would run past the **retry budget**. The budget is the total time a request may spend
  on its attempts and cooldowns together. It is 2 seconds by default. Set it with `opts.RetryBudget` in
  `MapWolverineEndpoints()`, or per endpoint with `chain.RetryBudget`. When the budget runs out, the retries end
  early and the next action runs.
* <Badge type="tip" text="7.4.1" /> the only rule that would retry it is an application-wide one
  (`opts.Policies.OnException()`), and the exception came back from `IMessageBus.InvokeAsync()` after the handler's own
  error policies, which include that rule, were done with it. The rule's actions after its retries still apply. See
  [Retrying a Concurrency Failure Before Answering 409](#retrying-a-concurrency-failure-before-answering-409).

::: tip The first request to an endpoint, and your tests
With dynamic code generation, the first request to an endpoint also builds the endpoint's code. From Wolverine 7.4
the endpoint's code is built before the budget starts counting, so that build no longer uses up the budget and a
race lost on an endpoint's first request is still retried. Other one-time costs of a first request still count, such
as your store building its own code or its schema on first use. A test that expects a retry on a freshly started host
can give the host a generous budget, such as `opts.RetryBudget = 1.Minutes()`, so a slow build agent doesn't
fail it now and then.
:::

Each retry is logged at Information level and recorded as a `wolverine.http.retry` event on the request's span.

### The endpoint's own exception handling comes first

Error policies only see exceptions that escape the endpoint's generated code. Your own `OnException` methods run
first, and an exception one of them handles never reaches the policies.

Two pieces of the generated code step aside for the policies, because they answer a failure the policies might
still be able to fix:

* the [409 conflict mapping](#concurrency-conflicts-as-409)
* [`OnCommitFailed`](#oncommitfailed) methods

While a policy will retry the request, defer it or answer it in another way, both let the exception escape. Once
the policies are done with it, they answer as usual. `OnCommitFailed` therefore runs once, after the final attempt.

### Deferring a request to a message

An endpoint whose request type is also a message can hand a request it could not finish to a message handler. The
request is sent to a durable local queue as a message, and the endpoint answers **202 Accepted** with a `Location`
header. From then on, the message handler's own error policies take over, including requeues, scheduled retries and
dead lettering. This replaces a hand-written relay endpoint that returns `Results.Accepted()` plus a message.

```csharp
public static class BookSeatLaterEndpoint
{
    public static EventTagQuery Load(BookSeatLater command) => /* the boundary */;

    // One retry, then defer. Route values in braces are filled in from the request
    [RetryNow(typeof(DcbConcurrencyException), 0)]
    [DeferToMessageOn(typeof(DcbConcurrencyException), Location = "/halls/{hallId}")]
    [WolverinePost("/halls/{hallId}/book-later")]
    public static SeatBooked Post(Guid hallId, BookSeatLater command, [DcbModel] HallAvailability hall)
        => /* decide */;
}

// The same decision as a message handler
public static class BookSeatLaterHandler
{
    public static EventTagQuery Load(BookSeatLater command) => /* the boundary */;
    public static SeatBooked Handle(BookSeatLater command, [DcbModel] HallAvailability hall) => /* decide */;
}
```

By default, the request body becomes the message. The endpoint can name another message instead:

```csharp
public static void Configure(HttpChain chain)
{
    chain.OnException<DcbConcurrencyException>()
        .DeferToMessage<CancelClassRequest, CancelClass>(
            (request, http) => new CancelClass(Guid.Parse((string)http.GetRouteValue("classId")!), request.Reason),
            location: "/api/classes/{classId}");
}
```

`[DeferToMessageOn]` is applied after the endpoint's other error policy attributes, whatever order they are written
in. The `Location` defaults to the request's own path.

Deferral is checked when the application starts, and it only works on the endpoints whose requests can become a
message:

* The endpoint has a JSON request body of the type the conversion takes.
* The message has a handler.
* The message is handled on a **durable** local queue, for example with `opts.Policies.UseDurableLocalQueues()` or
  `opts.LocalQueueFor<T>().UseDurableInbox()`. Without one, a deferred request could be lost.

A deferral declared in `MapWolverineEndpoints()` or in `opts.Policies` is refused at startup with an
[InvalidHttpErrorPolicyException](/errors/invalid-http-error-policy-exception), as is any deferral the endpoint or the
application cannot honour. Declare it on the
endpoints that can defer, with the attribute, `Configure(HttpChain)` or an `IHttpPolicy` that picks them.

### OpenAPI

Every response an error policy can give is part of the endpoint's OpenAPI description:

* the status of a `RespondWithProblemDetails()`, as `application/problem+json`
* the responses of a `RespondWith<TResult>()` result type
* the 202 of a deferral. Its description mentions the `Location` header. On .NET 11 with Microsoft.AspNetCore.OpenApi,
  the header itself is described too.
* the 409 of the conflict mapping, which is unchanged

A retry adds no response of its own. A response declared in `MapWolverineEndpoints()` or in the shared rules could
answer for any endpoint, so it is described on every endpoint those rules reach.

### Writing your own HTTP action

Implement `IHttpContinuationSource`, or subclass `HttpContinuationSource`, and plug it in with
`.ContinueWith(source)`. It builds the `IResult` that answers the failed request, describes its responses to OpenAPI,
and can refuse an endpoint at startup. On a message handler, where it has no meaning, it moves the message to the
error queue.

## OnCommitFailed <Badge type="tip" text="7.2" />

An `OnCommitFailed` method runs when the endpoint's transactional commit fails. It is the counterpart to
[`AfterCommit`](/guide/handlers/middleware). Use it to compensate for work done before the commit, such as voiding a
card hold, and to decide the answer.

```csharp
public static class BookRoomEndpoint
{
    public static EventTagQuery Load(BookRoom command) => /* the boundary */;

    // The one asynchronous step, so it is middleware. A declined card ends the request here
    public static async Task<(HoldReply, ProblemDetails)> BeforeAsync(BookRoom command, IPaymentGateway gateway,
        CancellationToken cancellation)
    {
        var hold = await gateway.AuthorizeHoldAsync(command.CardToken, command.Amount, cancellation);
        return (hold, hold.Approved ? WolverineContinue.NoProblems : Refusals.CardDeclined.ToProblem());
    }

    // A synchronous, pure decision. Wolverine commits it
    [WolverinePost("/api/bookings")]
    public static CreationResponse<BookingConfirmation> Post(BookRoom command,
        [DcbModel] IEventBoundary<BookingDecision> boundary, HoldReply hold)
    {
        var booked = new RoomBooked(Guid.CreateVersion7(), command.RoomNumber, hold.AuthorizationId!);
        boundary.AppendOne(booked);
        return new CreationResponse<BookingConfirmation>($"/api/bookings/{booked.BookingId}",
            new BookingConfirmation(booked.BookingId));
    }

    // The room was taken between the read and the save. The hold from BeforeAsync is still in scope
    public static async Task<ProblemDetails> OnCommitFailedAsync(DcbConcurrencyException e, HoldReply hold,
        IPaymentGateway gateway, CancellationToken cancellation)
    {
        await gateway.VoidHoldAsync(hold.AuthorizationId!, cancellation);
        return Refusals.RoomUnavailable.ToProblem();
    }
}
```

### What it takes

* **The exception, as its first parameter.** Type it as specifically as you need: `DcbConcurrencyException`,
  `ConcurrencyException`, `DbUpdateConcurrencyException` or plain `Exception`. Pattern match on it with a `switch`,
  or write several methods for different exception types. Within one type, only the most specific method for the
  exception runs, as with overloads.
* **Anything the chain created before the commit,** such as the value a `Before` or `Load` method returned, the
  request, the aggregate, or a service. Wolverine wraps only the commit in its `try`, so everything created earlier is
  still in scope.

The method can be named `OnCommitFailed` or `OnCommitFailedAsync`, or marked with `[WolverineOnCommitFailed]`. It can
be `async`.

### What it answers with

On an HTTP endpoint, the method can return:

| Return value                                                          | Result                                                                                                                         |
|------------------------------------------------------------------------|--------------------------------------------------------------------------------------------------------------------------------|
| `ProblemDetails`                                                       | Answers with it, unless it is `WolverineContinue.NoProblems`                                                                    |
| any `IResult`: `Results.*`, `TypedResults.*`, `Results<T1, T2>` unions | Answers with it                                                                                                                 |
| anything else, or the other members of a tuple                         | Sent as messages, straight away                                                                                                 |
| nothing (`void`, `Task`)                                               | Nothing is answered. The commit's exception goes on to the endpoint's other exception handling, such as the 409 conflict mapping |

An endpoint that returns a `CreationResponse` or an `AcceptResponse` has already set its 201 or 202 status and its
`Location` header when the commit runs. <Badge type="tip" text="7.5" /> When the commit fails, Wolverine takes both back
before the `OnCommitFailed` methods run, so the answer to a failed commit has no `Location` for what was never created,
as with `TypedResults.Created`. Before 7.5 the 409 kept that `Location`.

On a message handler, what the method returns is cascaded as messages, and `ISideEffect` values with an `Execute` or `ExecuteAsync` method run. The message is
then complete: it is not retried or dead lettered. To let the error policies take the message from there, throw from
the method.

### The outbox

The failed commit takes its outbox with it. Nothing the endpoint or handler cascaded or published inside the failed
transaction is sent. Only what `OnCommitFailed` returns is sent. On an HTTP endpoint it is sent before the endpoint
answers. On a message handler it is sent when the handler completes.

### When it runs

* Only when one of the frames that **commit** the unit of work throws: Marten's, Polecat's, Fisher's or RavenDB's
  `SaveChangesAsync()`, or EF Core's `SaveChangesAsync()` and transaction commit. An exception from the endpoint
  itself, from its middleware or from writing the response is not a failed commit.
* With [error policies](#error-policies-on-http-endpoints), **once, after the final attempt**. While a policy will
  retry the request or defer it to a message, `OnCommitFailed` stays out of the way. On a message handler it runs on
  the attempt the handler's error policies will not retry.

  ::: warning
  Each attempt runs `Before` again, so a retried request places a new hold on each attempt, and `OnCommitFailed` only
  sees the last one. If a `Before` method has a side effect outside the transaction, make it idempotent per request,
  or do not retry that endpoint.
  :::
* An endpoint's own `OnCommitFailed` methods need a transaction. An endpoint with an `OnCommitFailed` method that
  commits nothing is refused at startup. Apply transactions with `opts.Policies.AutoApplyTransactions()` or
  `[Transactional]`. A GET or QUERY endpoint that changes nothing is one of these: `AutoApplyTransactions()` leaves it
  out of the transaction, so its own `OnCommitFailed` is refused too, unless it is marked `[Transactional]`. A global
  `OnCommitFailed` middleware simply skips such an endpoint, and adds nothing to its OpenAPI description.
* Like `Before` or `OnException`, an `OnCommitFailed` method on an endpoint class applies to **every** endpoint in that
  class. One that takes a value only one of them has fails with a `HandlerClassMiddlewareMismatchException` naming the
  method and the endpoint it does not fit. Give an endpoint with `OnCommitFailed` a class of its own.

### Ordering

The endpoint's or handler's own methods run first, then those of middleware types, in the order the middleware was
added. They stop at the first method that answers. A compensation that answers nothing on the endpoint can therefore
be followed by a global policy that answers for every endpoint.

### Global middleware

`OnCommitFailed` methods on a middleware type apply to every chain the middleware reaches that commits a transaction.
This turns every lost Dynamic Consistency Boundary race into the same `ProblemDetails`:

```csharp
public static class DcbConflictsAreUnprocessable
{
    [ProducesResponseType(typeof(ProblemDetails), 422, "application/problem+json")]
    public static ProblemDetails OnCommitFailed(DcbConcurrencyException e)
        => new() { Status = 422, Title = "Somebody else got there first" };
}

app.MapWolverineEndpoints(opts => opts.AddMiddleware(typeof(DcbConflictsAreUnprocessable)));

// Or for message handlers too
builder.Host.UseWolverine(opts => opts.Policies.AddMiddleware(typeof(DcbConflictsAreUnprocessable)));
```

### OpenAPI

What an `OnCommitFailed` method answers with is part of the endpoint's OpenAPI description:

* `[ProducesResponseType]` on the method is used as declared.
* Without it, a `ProblemDetails` return is described as a **409** `application/problem+json`, because a failed commit
  is most often a lost race.
* A typed result such as `Conflict<T>` or `Results<T1, T2>` describes itself.

A response that shares a status code with the 409 conflict mapping is in the endpoint metadata alongside it. A
generator that shows one body per status shows only one of them.

## No async endpoints <Badge type="tip" text="7.2" />

An HTTP endpoint used to need an `async` signature for one of two reasons:

* to retry a lost concurrency race by hand
* to save its session by hand, so it could compensate when the commit failed

With [error policies](#error-policies-on-http-endpoints), the first reason goes away. With
[`OnCommitFailed`](#oncommitfailed), the second one does too. Write the endpoint as a synchronous, pure function that
takes what `Load`, `Before` and `[DcbModel]` give it and returns its decision. Then add the following around it:

* Asynchronous work that has to happen first, such as asking a payment gateway, goes in a `Before`/`Load` method.
  Those can be `async`, and can end the request with a `ProblemDetails`.
* Retries go in error policies.
* Compensation for a commit that failed goes in an `OnCommitFailed` method, which can be `async` too.

Don't inject `IDocumentSession` or a `DbContext` to call `SaveChangesAsync()` yourself, and don't catch
`DcbConcurrencyException` in the endpoint. Wolverine owns the unit of work, so a retry is a fresh one and a failed
commit is compensated in one place. The endpoint is easy to test: call it with values and check what it returns.

