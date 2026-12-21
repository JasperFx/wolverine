# Railway Programming with Wolverine (Kind Of)

::: tip
I'm sure a grizzled, experienced developer in your life has already told you this
many times, but throwing and catching `Exceptions` in .NET code is pretty expensive in
terms of performance. For more examples and context, see the blog posts
[Low Ceremony Railway Programming with Wolverine](https://jeremydmiller.com/2025/06/05/low-ceremony-railway-programming-with-wolverine/)
and [Result Pattern or Exceptions for Errors? Wolverine Lets You Say "Neither"](https://jasperfx.net/news/result-pattern-or-exceptions-wolverine-neither).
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
a quick sample that works with either message handlers or HTTP endpoints using the built in [HandlerContinuation](/guide/handlers/middleware#conditionally-stopping-the-message-handling) enum:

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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Railway/Orders.cs#L30-L56' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_railway_ship_order' title='Start of snippet'>anchor</a></sup>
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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Railway/Orders.cs#L58-L74' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_railway_expedite_order' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* [`[Entity]`](/guide/handlers/persistence#automatically-loading-entities-to-method-parameters) loads both entities with whatever persistence tooling the
  application uses. A missing one stops the processing, unless you say `[Entity(Required = false)]` or make the parameter nullable
* The loaded `Order` and `Customer` are also passed to `Validate()`
* Any string from `Validate()` stops the processing. In a message handler Wolverine logs them. In an HTTP endpoint they become a `ProblemDetails`
  response with a 400. See [Lightweight Validation](/guide/handlers/#lightweight-validation-with-string-messages)

That makes it a good choice for [a handler that is also an HTTP endpoint](/tutorials/http-and-messaging).

## In HTTP Endpoints

The same methods work in an HTTP endpoint, where stopping also means answering the request. Here a `LoadAsync()` method finds the
`Order`, and a `Validate()` method looks for problems with it:

<!-- snippet: sample_railway_cancel_order -->
<a id='snippet-sample_railway_cancel_order'></a>
```cs
public record CancelOrder(Guid OrderId);

public static class CancelOrderEndpoint
{
    // Called first. The Order it returns is passed to the methods below
    public static Task<Order?> LoadAsync(CancelOrder command, IDocumentSession session, CancellationToken token)
        => session.LoadAsync<Order>(command.OrderId, token);

    // Called second. Any message from here is a 400
    public static IEnumerable<string> Validate(Order order)
    {
        if (order.HasShipped) yield return "The order has already shipped";
    }

    // The happy path. [Required] makes a missing Order a 404,
    // before Validate() is ever called
    [WolverinePost("/orders/cancel")]
    public static OrderCancelled Post(CancelOrder command, [Required] Order order) => new(order.Id);
}

public record OrderCancelled(Guid OrderId);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Railway/Orders.cs#L93-L115' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_railway_cancel_order' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* A missing `Order` is a 404, because of the `[Required]` attribute on the main method's parameter
* Any message from `Validate()` is a 400 with a `ProblemDetails` body that carries the messages
* Otherwise the `Post()` method runs, and it only has the happy path in it

The `Validate()` method is a pure function, so a unit test for it needs no host, no database and no mock objects:

<!-- snippet: sample_railway_unit_test -->
<a id='snippet-sample_railway_unit_test'></a>
```cs
[Fact]
public void an_order_that_has_shipped_cannot_be_cancelled()
{
    CancelOrderEndpoint.Validate(new Order { HasShipped = true })
        .ShouldBe(["The order has already shipped"]);

    CancelOrderEndpoint.Validate(new Order()).ShouldBeEmpty();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Railway/railway_tutorial.cs#L77-L86' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_railway_unit_test' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

When you need more control over the response than a list of messages gives you, a `Validate` or `Before` method can return a
[`ProblemDetails`](/guide/http/problemdetails) instead. The value `WolverineContinue.NoProblems` tells Wolverine that everything is good, full speed ahead.
Anything else is written to the response with its `Status` as the status code, or a 400 if you didn't set one, and processing stops.
The [Marten CQRS tutorial](/tutorials/cqrs-with-marten) has an endpoint that does this.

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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Railway/Orders.cs#L76-L91' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_railway_iresult' title='Start of snippet'>anchor</a></sup>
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
