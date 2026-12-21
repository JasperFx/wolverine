# HTTP Middleware

Creating and applying middleware to HTTP endpoints is very similar to [middleware for message handlers](/guide/handlers/middleware) with
just a couple differences:

1. As shown in a later section, you can use `IResult` from ASP.Net Core Middleware for conditionally stopping request handling *in addition to* the
   `HandlerContinuation` approach from message handlers
2. Use the `IHttpPolicy` interface instead of `IHandlerPolicy` to conventionally apply middleware to only HTTP endpoints
3. Your middleware types can take in `HttpContext` and any other related services that Wolverine supports for HTTP endpoints in addition to IoC services

The `[Middleware]` attribute from message handlers works on HTTP endpoint methods. 

::: warning One endpoint per class when it uses middleware methods
A `Before`, `Load`, `Validate`, `Authorize`, `After` or `Finally` method (or a method marked `[WolverineBefore]`, `[WolverineAfter]` and
the like) on an endpoint class applies to **every** endpoint in that class, the same as on a
[message handler class](/guide/handlers/#compound-handlers). So a `Load(SettleFolio command)` written for the `POST` is
also woven into a `GET` in the same class, where there's no `SettleFolio` to give it. Whenever an endpoint class uses
these methods, put each endpoint in its own class. When one doesn't fit, code generation fails with a
`HandlerClassMiddlewareMismatchException` <Badge type="tip" text="7.2" /> naming the middleware method and the endpoint it
doesn't fit. `[WolverineBefore(MiddlewareScoping.HttpEndpoints)]` only separates HTTP endpoints from message handlers, not
one endpoint from another.

A method that is itself an endpoint (it has `[WolverinePost]` or another HTTP method attribute) is never one of these
middleware methods, whatever its name <Badge type="tip" text="7.3" />. That holds for every name Wolverine looks for:
`Before`, `Load`, `Validate` and `Authorize`, `After` and `PostProcess`, `AfterCommit`, `OnCommitFailed`, `Finally` and
`OnException`, and the `Async` form of each. A `[WolverinePost] Authorize(...)` endpoint beside a `GET` is only an
endpoint: it runs once for its own request, never for the `GET`, and what it returns (its `ProblemDetails`, or the 400 a
`Validate` method's messages are written as) is not described on the `GET` in the OpenAPI document.

The same goes for an endpoint method with no HTTP method attribute that Wolverine routes for you, through
`PublishMessage()`, `SendMessage()` or `HttpGraph.Add()` <Badge type="tip" text="7.3" />: its sibling endpoints don't run
it as middleware.
:::

## Before, Validate and Authorize <Badge type="tip" text="7.2" /> {#before-validate-and-authorize}

`Before`, `Validate` and `Authorize` (and their `Async` forms) are interchangeable on an HTTP endpoint, just as they are
on a [message handler](/guide/handlers/middleware#before-validate-and-authorize). They differ only in the name you pick
to say what the method is for: discovery, arguments, return values (`ProblemDetails`, `IResult`, `HandlerContinuation`,
tuples), ordering and the generated code are the same.

`Authorize` has no special status code. A refusal is whatever the method returns, so a `ProblemDetails` with
`Status = 403` is a 403 because the method chose it, as it would be from `Validate`. The OpenAPI description is the one
the same method would produce under the name `Validate` or `Before`: Wolverine adds no 401 or 403 for you. ASP.NET Core's
`[Authorize]` attribute and authorization policies are unaffected and still run before the endpoint is reached; an
`Authorize` method is for the checks that need the request or the data, such as "is this caller the owner of this
order".

<!-- snippet: sample_before_method_as_a_check -->
<a id='snippet-sample_before_method_as_a_check'></a>
```cs
public static class BeforeCheckedReportEndpoint
{
    public static ProblemDetails Before(ClaimsPrincipal user) => user.IsInRole("auditor")
        ? WolverineContinue.NoProblems
        : new ProblemDetails { Status = 403, Detail = "Only an auditor may read this report" };

    [WolverineGet("/authorize-convention/before")]
    public static ApprovedReport Get() => new("Quarterly");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/AuthorizeConventionEndpoints.cs#L19-L31' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_before_method_as_a_check' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_validate_method_as_a_check -->
<a id='snippet-sample_validate_method_as_a_check'></a>
```cs
public static class ValidateCheckedReportEndpoint
{
    public static ProblemDetails Validate(ClaimsPrincipal user) => user.IsInRole("auditor")
        ? WolverineContinue.NoProblems
        : new ProblemDetails { Status = 403, Detail = "Only an auditor may read this report" };

    [WolverineGet("/authorize-convention/validate")]
    public static ApprovedReport Get() => new("Quarterly");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/AuthorizeConventionEndpoints.cs#L33-L45' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_validate_method_as_a_check' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_authorize_method_as_a_check -->
<a id='snippet-sample_authorize_method_as_a_check'></a>
```cs
public static class AuthorizeCheckedReportEndpoint
{
    // Exactly what Before or Validate would do. A 403 here is this method's choice, not a Wolverine default
    public static ProblemDetails Authorize(ClaimsPrincipal user) => user.IsInRole("auditor")
        ? WolverineContinue.NoProblems
        : new ProblemDetails { Status = 403, Detail = "Only an auditor may read this report" };

    [WolverineGet("/authorize-convention/authorize")]
    public static ApprovedReport Get() => new("Quarterly");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/AuthorizeConventionEndpoints.cs#L47-L60' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_authorize_method_as_a_check' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


## Conditional Endpoint Continuations

For message handlers, you use the [`HandlerContinuation`](/guide/handlers/middleware.html#conditionally-stopping-the-message-handling) 
to conditionally stop message handling in middleware that executes before the main handler. Likewise, you can do the
same thing in HTTP endpoints, but instead use the [IResult](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/minimal-apis/responses)
concept from ASP.Net Core Minimal API.

As an example, let's say that you are using some middleware to do custom authentication filtering that stops processing
with a 401 status code. Here's a bit of middleware from the Wolverine tests that does just that:

<!-- snippet: sample_fake_authentication_middleware -->
<a id='snippet-sample_fake_authentication_middleware'></a>
```cs
public class FakeAuthenticationMiddleware
{
    public static IResult Before(IAmAuthenticated message)
    {
        return message.Authenticated
            // This tells Wolverine to just keep going
            ? WolverineContinue.Result()

            // If the IResult is not WolverineContinue, Wolverine
            // will execute the IResult and stop processing otherwise
            : Results.Unauthorized();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/MiddlewareEndpoints.cs#L136-L151' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fake_authentication_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Which is registered like this (or as described in [`Registering Middleware by Message Type`](/guide/handlers/middleware.html#registering-middleware-by-message-type)):

<!-- snippet: sample_register_http_middleware_by_type -->
<a id='snippet-sample_register_http_middleware_by_type'></a>
```cs
opts.AddMiddlewareByMessageType(typeof(FakeAuthenticationMiddleware));
opts.AddMiddlewareByMessageType(typeof(CanShipOrderMiddleWare));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Program.cs#L358-L362' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_register_http_middleware_by_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The key point to notice there is that `IResult` is a "return value" of the middleware. In the case of an HTTP endpoint,
Wolverine will check if that `IResult` is a `WolverineContinue` object, and if so, will continue processing. If the `IResult`
object is anything else, Wolverine will execute that `IResult` and stop processing the HTTP request otherwise. 

For a little more complex example, here's part of the Fluent Validation middleware for Wolverine.Http:

<!-- snippet: sample_fluentvalidationhttpexecutor_executeone -->
<a id='snippet-sample_fluentvalidationhttpexecutor_executeone'></a>
```cs
[MethodImpl(MethodImplOptions.AggressiveInlining)]
public static async Task<IResult> ExecuteOne<T>(IValidator<T> validator, IProblemDetailSource<T> source, T message)
{
    // First, validate the incoming request of type T
    var result = await validator.ValidateAsync(message);

    // If there are any errors, create a ProblemDetails result and return
    // that to write out the validation errors and otherwise stop processing
    if (result.Errors.Any())
    {
        var details = source.Create(message, result.Errors);
        return Results.Problem(details);
    }

    // Everything is good, full steam ahead!
    return WolverineContinue.Result();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.FluentValidation/Internals/FluentValidationHttpExecutor.cs#L9-L28' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fluentvalidationhttpexecutor_executeone' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Likewise, you can also just return a `null` from middleware for `IResult` and Wolverine will interpret that as
"just continue" as shown in this sample:

<!-- snippet: sample_using_optional_iresult_with_openapi_metadata -->
<a id='snippet-sample_using_optional_iresult_with_openapi_metadata'></a>
```cs
public class ValidatedCompoundEndpoint2
{
    public static User? Load(BlockUser2 cmd)
    {
        return cmd.UserId.IsNotEmpty() ? new User(cmd.UserId) : null;
    }

    // This method would be called, and if the NotFound value is
    // not null, will stop the rest of the processing
    // Likewise, Wolverine will use the NotFound type to add
    // OpenAPI metadata
    public static NotFound? Validate(User? user)
    {
        if (user == null)
            return (NotFound?)Results.NotFound<User>(user);

        return null;
    }

    [WolverineDelete("/optional/result")]
    public static  string Handle(BlockUser2 cmd, User user)
    {
        return "Ok - user blocked";
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Validation/ValidatedCompoundEndpoint.cs#L33-L60' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_optional_iresult_with_openapi_metadata' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Replacing an Immutable Request Body

A middleware method that both **accepts the request body type and returns that same type** replaces the request body for
the rest of the chain. Use this to enrich an immutable `record` request with server-supplied values (timestamps, user
identity) before the endpoint method runs, keeping the endpoint signature a pure decider:

<!-- snippet: sample_replacing_an_immutable_request_from_http_middleware -->
<a id='snippet-sample_replacing_an_immutable_request_from_http_middleware'></a>
```cs
public record StampedRequest
{
    public string Name { get; init; } = string.Empty;

    // Server-stamped by middleware, never accepted from the client
    [JsonIgnore]
    public string StampedBy { get; init; } = string.Empty;

    [JsonIgnore]
    public bool Enriched { get; init; }
}

public static class StampedRequestEndpoint
{
    // Implied middleware on the endpoint class itself. Because the methods accept
    // the request type *and* return it, the returned value replaces the request
    // body for the rest of the chain
    public static StampedRequest Before(StampedRequest request)
    {
        return request with { StampedBy = "sync" };
    }

    public static Task<StampedRequest> BeforeAsync(StampedRequest request)
    {
        return Task.FromResult(request with { Name = request.Name + "-async" });
    }

    // The replaced request can also ride along in a tuple with a short-circuiting IResult
    public static (StampedRequest, IResult) Before(StampedRequest request, HttpContext context)
    {
        return request.Name.StartsWith("stop")
            ? (request, Results.StatusCode(423))
            : (request with { Enriched = true }, WolverineContinue.Result());
    }

    [WolverinePost("/middleware/stamped")]
    public static string Handle(StampedRequest request)
    {
        return $"{request.Name}:{request.StampedBy}:{request.Enriched}";
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/MessageReplacementEndpoints.cs#L9-L53' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_replacing_an_immutable_request_from_http_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The replacing method may be synchronous or asynchronous, and the request may be returned inside a tuple alongside an
`IResult` for conditional short-circuiting.

::: warning
This applies to `Before` / `BeforeAsync` methods declared on the endpoint class itself. Middleware types registered
externally (through `[Middleware]` or by policy) are not currently allowed to return the request type.
:::

## Using Configure(chain) Methods

You can make explicit modifications to HTTP processing for middleware or OpenAPI metadata for a single endpoint (really all
endpoint methods on that type) using the `public static void Configure(HttpChain)` convention.

Let's say you have a bit of custom middleware for HTTP endpoints like so:

<!-- snippet: sample_http_stopwatch_middleware -->
<a id='snippet-sample_http_stopwatch_middleware'></a>
```cs
public class StopwatchMiddleware
{
    private readonly Stopwatch _stopwatch = new();

    public void Before()
    {
        _stopwatch.Start();
    }

    public void Finally(ILogger logger, HttpContext context)
    {
        _stopwatch.Stop();
        logger.LogDebug("Request for route {Route} ran in {Duration} milliseconds",
            context.Request.Path, _stopwatch.ElapsedMilliseconds);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/MiddlewareEndpoints.cs#L10-L28' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_http_stopwatch_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And you want to apply it to a single HTTP endpoint without having to dirty your hands with an attribute. You can use that naming
convention up above like so:

<!-- snippet: sample_applying_middleware_programmatically_to_one_chain -->
<a id='snippet-sample_applying_middleware_programmatically_to_one_chain'></a>
```cs
public class MeasuredEndpoint
{
    // The signature is meaningful here
    public static void Configure(HttpChain chain)
    {
        // Call this method before the normal endpoint
        chain.Middleware.Add(MethodCall.For<StopwatchMiddleware>(x => x.Before()));

        // Call this method after the normal endpoint
        chain.Postprocessors.Add(MethodCall.For<StopwatchMiddleware>(x => x.Finally(null!, null!)));
    }

    [WolverineGet("/timed")]
    public async Task<string> Get()
    {
        await Task.Delay(100.Milliseconds());
        return "how long did I take?";
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/MiddlewareEndpoints.cs#L30-L51' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_applying_middleware_programmatically_to_one_chain' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [MethodCall](https://shared-libs.jasperfx.net/codegen/method-call) in the JasperFx documentation for more on
`MethodCall.For<T>()` and the options it gives you over the generated call.


## Apply Middleware by Policy

To apply middleware to selected HTTP endpoints by some kind of policy, you can use the `IHttpPolicy` type
to analyze and apply middleware to some subset of HTTP endpoints. As an example from Wolverine.Http itself,
this middleware is applied to any endpoint that also uses Wolverine message publishing to apply tracing information
from the `HttpContext` to subsequent Wolverine messages published during the request:

<!-- snippet: sample_requestidmiddleware -->
<a id='snippet-sample_requestidmiddleware'></a>
```cs
public static class RequestIdMiddleware
{
    public const string CorrelationIdHeaderKey = "X-Correlation-ID";

    // Remember that most Wolverine middleware can be done with "just" a method
    public static void Apply(HttpContext httpContext, IMessageContext messaging)
    {
        if (httpContext.Request.Headers.TryGetValue(CorrelationIdHeaderKey, out var correlationId))
        {
            messaging.CorrelationId = correlationId.First();
        }
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http/Runtime/RequestIdMiddleware.cs#L11-L26' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_requestidmiddleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And a matching `IHttpPolicy` to apply that middleware to any HTTP endpoint where there is a dependency on Wolverine's `IMessageContext` or `IMessageBus`:

<!-- snippet: sample_requestidpolicy -->
<a id='snippet-sample_requestidpolicy'></a>
```cs
internal class RequestIdPolicy : IHttpPolicy
{
    public void Apply(IReadOnlyList<HttpChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains)
        {
            var serviceDependencies = chain.ServiceDependencies(container, Type.EmptyTypes).ToArray();
            if (serviceDependencies.Contains(typeof(IMessageContext)) ||
                serviceDependencies.Contains(typeof(IMessageBus)))
            {
                chain.Middleware.Insert(0, new MethodCall(typeof(RequestIdMiddleware), nameof(RequestIdMiddleware.Apply)));
            }
        }
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http/Runtime/RequestIdMiddleware.cs#L28-L45' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_requestidpolicy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`new MethodCall(...)` is JasperFx's [MethodCall](https://shared-libs.jasperfx.net/codegen/method-call) frame.

Lastly, this particular policy is included by default, but if it wasn't, this is the code to apply it explicitly:

<!-- snippet: sample_adding_http_policy -->
<a id='snippet-sample_adding_http_policy'></a>
```cs
// app is a WebApplication
app.MapWolverineEndpoints(opts =>
{
    // add the policy to Wolverine HTTP endpoints
    opts.AddPolicy<RequestIdPolicy>();
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http/Runtime/RequestIdMiddleware.cs#L54-L62' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_adding_http_policy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For simpler middleware application, you could also use this feature:

<!-- snippet: sample_simple_middleware_policy_for_http -->
<a id='snippet-sample_simple_middleware_policy_for_http'></a>
```cs
app.MapWolverineEndpoints(opts =>
{
    // Fake policy to add authentication middleware to any endpoint classes under
    // an application namespace
    opts.AddMiddleware(typeof(MyAuthenticationMiddleware),
        c => c.HandlerCalls().Any(x => x.HandlerType.IsInNamespace("MyApp.Authenticated")));
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http/Runtime/RequestIdMiddleware.cs#L64-L73' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_simple_middleware_policy_for_http' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Applying the Correlation Id to Every Endpoint <Badge type="tip" text="6.49" />

On its own, `RequestIdMiddleware` above is only applied to endpoints that use `IMessageBus` or `IMessageContext`, and
even then it runs *after* any Marten, Polecat or Fisher session the endpoint uses has been opened. The messages the
endpoint sends carry the request's `X-Correlation-ID`, but the events it appends record an Activity id or a new
`Guid` instead. To get the caller's correlation id on those events too -- say a test is finding everything a
request caused by its correlation id -- Wolverine.Http applies the header to every endpoint. That is the default from
Wolverine 7.0; in 6.x it was opt-in through this setting:

<!-- snippet: sample_apply_correlation_id_header_to_all_endpoints -->
<a id='snippet-sample_apply_correlation_id_header_to_all_endpoints'></a>
```cs
// app.MapWolverineEndpoints(opts => ...)
// The request's X-Correlation-ID becomes the correlation id of every endpoint, applied before any
// Marten, Polecat or Fisher session is opened, so the events an endpoint appends record it too
opts.ApplyCorrelationIdHeaderToAllEndpoints = true;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Bobcat/Wolverine.Bobcat.Http.Tests/correlation_on_every_endpoint.cs#L75-L82' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_apply_correlation_id_header_to_all_endpoints' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With that setting on, Wolverine applies the header right where each endpoint creates its message context, before
any event store session is opened from it, and `RequestIdMiddleware` is not added on top of that, so the call appears
once in the generated code <Badge type="tip" text="7.2" />. It is on by default from Wolverine 7.0. Set it to `false`, or call
`opts.RestoreV6Defaults()` in `UseWolverine`, for the 6.x behavior.

## Required Inputs

Here's a common pattern in HTTP service development. Based on a route argument, you first load some kind of entity
from persistence. If the data is not found, return a status code 404 that means the resource was not found, but otherwise
continue working against that entity data you just loaded. To help remove boilerplate code, Wolverine.Http 1.2 introduced
support for this pattern using the standard `[Required]` attribute on the parameters of the inputs to the HTTP handler
methods. Here's an example that tries to apply an update to an existing `Todo` entity:

<!-- snippet: sample_update_with_required_entity -->
<a id='snippet-sample_update_with_required_entity'></a>
```cs
public record UpdateRequest(string Name, bool IsComplete);

public static class UpdateEndpoint
{
    // Find required Todo entity for the route handler below
    public static Task<Todo?> LoadAsync(int id, IDocumentSession session)
        => session.LoadAsync<Todo>(id);

    [WolverinePut("/todos/{id:int}")]
    public static StoreDoc<Todo> Put(
        // Route argument
        int id,

        // The request body
        UpdateRequest request,

        // Entity loaded by the method above,
        // but note the [Required] attribute
        [Required] Todo? todo)
    {
        todo!.Name = request.Name;
        todo.IsComplete = request.IsComplete;

        return MartenOps.Store(todo);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Samples/TodoController.cs#L120-L148' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_update_with_required_entity' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

You'll notice that the `LoadAsync()` method is looking up the `Todo` entity for the route parameter, where Wolverine would
normally be passing that value to the matching `Todo` parameter of the main `Put` method. In this case though, because of 
the `[Required]` attribute, Wolverine.Http will stop processing with a 404 status code if the `Todo` cannot be found.

You can see this behavior in the generated code below:

```csharp
    public class PUT_todos_id : Wolverine.Http.HttpHandler
    {
        private readonly Wolverine.Http.WolverineHttpOptions _wolverineHttpOptions;
        private readonly Marten.ISessionFactory _sessionFactory;

        public PUT_todos_id(Wolverine.Http.WolverineHttpOptions wolverineHttpOptions, Marten.ISessionFactory sessionFactory) : base(wolverineHttpOptions)
        {
            _wolverineHttpOptions = wolverineHttpOptions;
            _sessionFactory = sessionFactory;
        }



        public override async System.Threading.Tasks.Task Handle(Microsoft.AspNetCore.Http.HttpContext httpContext)
        {
            await using var documentSession = _sessionFactory.OpenSession();
            if (!int.TryParse((string)httpContext.GetRouteValue("id"), out var id))
            {
                httpContext.Response.StatusCode = 404;
                return;
            }


            var (request, jsonContinue) = await ReadJsonAsync<WolverineWebApi.Samples.UpdateRequest>(httpContext);
            if (jsonContinue == Wolverine.HandlerContinuation.Stop) return;
            var todo = await WolverineWebApi.Samples.UpdateEndpoint.LoadAsync(id, documentSession).ConfigureAwait(false);
            // 404 if this required object is null
            if (todo == null)
            {
                httpContext.Response.StatusCode = 404;
                return;
            }

            var storeDoc = WolverineWebApi.Samples.UpdateEndpoint.Put(id, request, todo);
            
            // Placed by Wolverine's ISideEffect policy
            storeDoc.Execute(documentSession);

            
            // Commit any outstanding Marten changes
            await documentSession.SaveChangesAsync(httpContext.RequestAborted).ConfigureAwait(false);

            // Wolverine automatically sets the status code to 204 for empty responses
            httpContext.Response.StatusCode = 204;
        }

    }
```

Lastly, Wolverine is also updating the OpenAPI metadata to reflect the possibility of a 404 response.



