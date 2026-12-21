# Railway Programming with Wolverine (Kind Of)

::: tip
For more examples and context, see the blog post
[Low Ceremony Railway Programming with Wolverine](https://jeremydmiller.com/2025/06/05/low-ceremony-railway-programming-with-wolverine/).
:::

::: tip
I'm sure a grizzled, experienced developer in your life has already told you this
many times, but throwing and catching `Exceptions` in .NET code is pretty expensive in
terms of performance.
:::

[Railway Programming](https://fsharpforfunandprofit.com/rop/) is an idea that came out of the F#
community as a way to develop for "sad path" exception cases without having to resort to
throwing .NET `Exceptions` as a way of doing flow control by chaining together functions in 
such a way that it's relatively easy to abort workflows if preliminary steps are invalid. 

As with just about anything in software development, Railway Programming can be abused or
just not be terribly ideal in certain areas. Also see [Against Railway-Oriented Programming](https://fsharpforfunandprofit.com/posts/against-railway-oriented-programming/) 
from its originator just about where it's not a great fit.

Most .NET implementations of Railway Programming that this author has seen involve using
some kind of custom `Result` type that denotes in a standard way if the processing should continue
or stop. [Andrew Lock](https://andrewlock.net/about/) wrote a series about doing this in his series
[Working with the result pattern](https://andrewlock.net/working-with-the-result-pattern-part-1-replacing-exceptions-as-control-flow/).

::: warning
Some teams have tried to do Railway Programming by using a mediator library where each
message handler returns some kind of custom `Result` value, then try to chain complex workflows by calling
a separate message handler for each step. The Wolverine team **very strongly recommends against this approach** as it
creates a lot of code ceremony and flat out noise code while detracting from both your ability to reason about the code
in your system. That approach can very easily create severe performance problems by being "chatty" in its interactions with backing
databases and generally making it hard for teams to even see the relationship between system inputs and what database calls are being made.
:::

Wolverine has some direct support for a quasi-Railway Programming approach by moving validation
or data loading steps prior to the main message handler or HTTP endpoint logic. Let's jump into
a quick sample that works with either message handlers or HTTP endpoints using the built in [HandlerContinuation](/guide/handlers/middleware.html#conditionally-stopping-the-message-handling) enum:

<!-- snippet: sample_railway_ship_order -->
<a id='snippet-sample_railway_ship_order'></a>
```cs
public record ShipOrder(Guid OrderId, Guid CustomerId);

public static class ShipOrderHandler
{
    // This would be called first
    public static async Task<(HandlerContinuation, Order?, Customer?)> LoadAsync(
        ShipOrder command, IDocumentSession session, CancellationToken token)
    {
        var order = await session.LoadAsync<Order>(command.OrderId, token);
        var customer = await session.LoadAsync<Customer>(command.CustomerId, token);

        return order == null || customer == null
            ? (HandlerContinuation.Stop, order, customer)
            : (HandlerContinuation.Continue, order, customer);
    }

    // The main method becomes the "happy path", which also helps simplify it
    public static IEnumerable<object> Handle(ShipOrder command, Order order, Customer customer)
    {
        // use the command data, plus the related Order & Customer data to
        // "decide" what action to take next

        yield return new MailOvernight(order.Id);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Railway/Orders.cs#L28-L54' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_railway_ship_order' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

By naming convention (but you can override the method naming with attributes as you see fit), Wolverine will try to generate
code that will call methods named `Before`, `Validate`, `Load` or `Authorize` (with or without an `Async` suffix) before the main message handler method or the HTTP endpoint method.
You can use this [compound handler](/guide/handlers/#compound-handlers) approach to do set up work like loading data required by business logic in the main 
method or in this case, as validation logic that can stop further processing based on failed validation or data requirements or
system state. Some Wolverine users like using these methods to keep the main methods relatively simple and focused on the "happy path" and business
logic in pure functions that are easier to unit test in isolation. 

By returning a `HandlerContinuation` value either by itself or as part of a tuple returned by one of these methods, you can
direct Wolverine to stop all other processing. 

## Let Wolverine Do More of It

Most of the `LoadAsync()` method above is "load this, and stop if it isn't there". The `[Entity]` attribute does that for you, and then a `Validate` method
only has to look for problems. The simplest kind returns the problems as strings:

<!-- snippet: sample_railway_expedite_order -->
<a id='snippet-sample_railway_expedite_order'></a>
```cs
public record ExpediteOrder(Guid OrderId, Guid CustomerId);

public static class ExpediteOrderHandler
{
    // Any message at all stops the processing, and Wolverine logs it
    public static IEnumerable<string> Validate(Order order, Customer customer)
    {
        if (order.HasShipped) yield return "The order has already shipped";
        if (customer.IsOnHold) yield return "The customer's account is on hold";
    }

    // [Entity] loads by OrderId and CustomerId, and stops if either one is missing
    public static MailOvernight Handle(ExpediteOrder command, [Entity] Order order, [Entity] Customer customer)
        => new(order.Id);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Railway/Orders.cs#L56-L72' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_railway_expedite_order' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* [`[Entity]`](/guide/handlers/persistence#automatically-loading-entities-to-method-parameters) loads both entities with whatever persistence tooling the
  application uses. A missing one stops the processing, unless you say `[Entity(Required = false)]` or make the parameter nullable
* The loaded `Order` and `Customer` are also passed to `Validate()`
* Any string from `Validate()` stops the processing. In a message handler Wolverine logs them. In an HTTP endpoint they become a `ProblemDetails`
  response with a 400. See [Lightweight Validation](/guide/handlers/#lightweight-validation-with-string-messages)

That makes it a good choice for [a handler that is also an HTTP endpoint](/tutorials/http-and-messaging).

## In HTTP Endpoints

You have more specialized ways of doing that in HTTP endpoints by using the `ProblemDetails` specification to stop
processing like this example that uses a `Validate()` method to potentially stop processing with a descriptive 400 and error message:

<!-- snippet: sample_categoriseincident -->
<a id='snippet-sample_categoriseincident'></a>
```cs
public record CategoriseIncident(
    IncidentCategory Category,
    Guid CategorisedBy,
    int Version
);

public static class CategoriseIncidentEndpoint
{
    // This is Wolverine's form of "Railway Programming"
    // Wolverine will execute this before the main endpoint,
    // and stop all processing if the ProblemDetails is *not*
    // "NoProblems"
    public static ProblemDetails Validate(Incident incident)
    {
        return incident.Status == IncidentStatus.Closed
            ? new ProblemDetails { Detail = "Incident is already closed", Status = 400 }

            // All good, keep going!
            : WolverineContinue.NoProblems;
    }

    // This tells Wolverine that the first "return value" is NOT the response
    // body
    [EmptyResponse]
    [WolverinePost("/api/incidents/{incidentId:guid}/category")]
    public static IncidentCategorised Post(
        // the actual command
        CategoriseIncident command,

        // Wolverine is generating code to look up the Incident aggregate
        // data for the event stream with this id
        [WriteAggregate("incidentId")] Incident incident)
    {
        // This is a simple case where we're just appending a single event to
        // the stream.
        return new IncidentCategorised(incident.Id, command.Category, command.CategorisedBy);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/IncidentService/CategoriseIncident.cs#L15-L55' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_categoriseincident' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The full sample is [IncidentService](https://github.com/JasperFx/CritterStackSamples/tree/main/IncidentService) in the CritterStackSamples repository.

The value `WolverineContinue.NoProblems` tells Wolverine that everything is good, full speed ahead. Anything else will write the `ProblemDetails`
value out to the response, use its `Status` as the status code, and stop processing. Returning a `ProblemDetails`
object hopefully makes these filter methods easy to unit test themselves.

::: warning
Always set the `Status`. Without one, ASP.NET Core answers with a 500.
:::

You can also use the AspNetCore `IResult` as another formally supported "result" type in these filter methods like this
shown below:

<!-- snippet: sample_railway_iresult -->
<a id='snippet-sample_railway_iresult'></a>
```cs
public static class ReturnOrderEndpoint
{
    public static IResult Before([Entity] Order order)
    {
        return order.HasShipped
            ? WolverineContinue.Result()
            : Results.Conflict("This order hasn't shipped yet");
    }

    [WolverinePost("/orders/{id}/return")]
    public static MailReturnLabel Post(Guid id) => new(id);
}

public record MailReturnLabel(Guid OrderId);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Railway/Orders.cs#L74-L89' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_railway_iresult' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In this case, the "special" value `WolverineContinue.Result()` tells Wolverine to keep going, otherwise, Wolverine will 
execute the `IResult` returned from one of these filter methods and stop all other processing for the HTTP request.

## What to Return

| Return type | Keep going | Stop | Works in |
| --- | --- | --- | --- |
| `HandlerContinuation` | `HandlerContinuation.Continue` | `HandlerContinuation.Stop` | Both |
| `IEnumerable<string>`, `string[]` | Empty | Any message | Both |
| `ProblemDetails` | `WolverineContinue.NoProblems` | Anything else | HTTP endpoints, and [message handlers](/guide/handlers/#validation-with-problemdetails) with the Wolverine.Http package |
| `IResult` | `WolverineContinue.Result()` | Anything else | HTTP endpoints |

All of them can be one item of a tuple, with loaded data in the others.

## Next Steps

* [Vertical Slice Architecture](/tutorials/vertical-slice-architecture) uses these methods to keep a whole feature in one file
* [Custom Middleware](/tutorials/middleware) shares one of these steps between many handlers
* [Middleware](/guide/handlers/middleware) is the full reference
