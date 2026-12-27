# Middleware

::: tip
One of the big advantages of Wolverine's middleware model as compared to almost any other .NET application framework is that middleware can be selectively applied to only certain
message handlers or HTTP endpoints. When you craft your middleware, try to take advantage of this to avoid unnecessary runtime logic in middleware (i.e., for example, don't use Reflection or optional
IoC service registrations to "decide" if middleware applies to the current HTTP request or message).
:::

Wolverine supports the "Russian Doll" model of middleware, similar in concept to ASP.NET Core but very different in implementation. 
Wolverine's middleware uses runtime code generation and compilation with [JasperFx](https://github.com/JasperFx/jasperfx) (which is also used by [Marten](https://martendb.io)). 
What this means is that "middleware" in Wolverine is code that is woven right into the message and route handlers. The end result is a much more efficient runtime pipeline
than most other frameworks that adopt the "Russian Doll" middleware approach that suffer performance issues because of the sheer number of object allocations. It also hopefully means
that the exception stack traces from failures in Wolverine message handlers will be far less noisy than competitor tools and Wolverine's own predecessors.

::: tip
Wolverine has [performance metrics](/guide/logging) around message execution out of the box, so this whole "stopwatch" sample is unnecessary. But it *was* an easy way to illustrate
the middleware approach.
:::

As an example, let's say you want to build some custom middleware that is a simple performance timing of either HTTP route execution or message execution. In essence, you want to inject code like this:

<!-- snippet: sample_stopwatch_concept -->
<a id='snippet-sample_stopwatch_concept'></a>
```cs
var stopwatch = new Stopwatch();
stopwatch.Start();
try
{
    // execute the HTTP request
    // or message
}
finally
{
    stopwatch.Stop();
    logger.LogInformation("Ran something in " + stopwatch.ElapsedMilliseconds);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/Middleware.cs#L21-L35' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stopwatch_concept' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

You've got a couple different options, but the easiest by far is to use Wolverine's conventional middleware approach.

## Conventional Middleware

::: info
Conventional application of middleware is done separately between HTTP endpoints and message handlers. To apply global middleware
to HTTP endpoints, see [HTTP endpoint middleware](/guide/http/middleware).
:::

As an example middleware using Wolverine's conventional approach, here's the stopwatch functionality from above:

<!-- snippet: sample_stopwatchmiddleware_1 -->
<a id='snippet-sample_stopwatchmiddleware_1'></a>
```cs
public class StopwatchMiddleware
{
    private readonly Stopwatch _stopwatch = new();

    public void Before()
    {
        _stopwatch.Start();
    }

    public void Finally(ILogger logger, Envelope envelope)
    {
        _stopwatch.Stop();
        logger.LogDebug("Envelope {Id} / {MessageType} ran in {Duration} milliseconds",
            envelope.Id, envelope.MessageType, _stopwatch.ElapsedMilliseconds);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/Middleware.cs#L71-L89' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stopwatchmiddleware_1' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

and that can be added to our application at bootstrapping time like this:

<!-- snippet: sample_applying_middleware_by_policy -->
<a id='snippet-sample_applying_middleware_by_policy'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Apply our new middleware to message handlers, but optionally
        // filter it to only messages from a certain namespace
        opts.Policies
            .AddMiddleware<StopwatchMiddleware>(chain =>
                chain.MessageType.IsInNamespace("MyApp.Messages.Important"));
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/Middleware.cs#L134-L145' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_applying_middleware_by_policy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And just for the sake of completeness, here's another version of the same functionality, but 
this time using a static class *just* to save on object allocations:

<!-- snippet: sample_silly_micro_optimized_stopwatch_middleware -->
<a id='snippet-sample_silly_micro_optimized_stopwatch_middleware'></a>
```cs
public static class StopwatchMiddleware2
{
    // The Stopwatch being returned from this method will
    // be passed back into the later method
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Stopwatch Before()
    {
        var stopwatch = new Stopwatch();
        stopwatch.Start();

        return stopwatch;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Finally(Stopwatch stopwatch, ILogger logger, Envelope envelope)
    {
        stopwatch.Stop();
        logger.LogDebug("Envelope {Id} / {MessageType} ran in {Duration} milliseconds",
            envelope.Id, envelope.MessageType, stopwatch.ElapsedMilliseconds);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/Middleware.cs#L105-L128' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_silly_micro_optimized_stopwatch_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Alright, let's talk about what's happening in the code samples above:

* You'll notice that I took in `ILogger` instead of any specific `ILogger<T>`. Wolverine is quietly using the `ILogger<Message Type>` for the current handler when it generates the code. 
* Wolverine places the `Before()` method to be called in front of the actual message handler method
* Because there is a `Finally()` method, Wolverine wraps a `try/finally` block around the code running after the `Before()` method and calls `Finally()` within that `finally` block
* When a middleware type has more than one before method (say `Before` and `Load`), the `try/finally` block starts
  after the first of them, and each `Finally` method runs once per message <Badge type="tip" text="7.3" />. Up to 7.2,
  `Finally` ran once per before method. If the first before method throws, `Finally` doesn't run, which is the same
  as for a middleware type with a single `Before`

::: tip
Note that the method name matching is case sensitive.
:::

Here's the conventions:

| Lifecycle                                                | Method Names                |
|----------------------------------------------------------|-----------------------------|
| Before the Handler(s)                                    | `Before`, `BeforeAsync`, `Load`, `LoadAsync`, `Validate`, `ValidateAsync`, `Authorize`, `AuthorizeAsync` |
| After the Handler(s)                                     | `After`, `AfterAsync`, `PostProcess`, `PostProcessAsync` |
| After the transactional commit                           | `AfterCommit`, `AfterCommitAsync` |
| In `finally` blocks after the Handlers & "After" methods | `Finally`, `FinallyAsync`   |

A method that is itself a message handler is never one of these middleware methods, whatever its name
<Badge type="tip" text="7.3" />. A `[WolverineHandler] public static void Validate(ValidateAddress command)` is the
handler for `ValidateAddress` and nothing else: the other handlers in its class don't run it as a before method. A
`Validate` method without `[WolverineHandler]` is middleware of its class, as it always was. HTTP endpoints follow the
same rule (see [HTTP middleware](/guide/http/middleware)), and so do gRPC services (see
[gRPC handlers](/guide/grpc/handlers#validate-convention)).

### `Before`, `Validate` and `Authorize` are the same thing <Badge type="tip" text="7.2" /> {#before-validate-and-authorize}

`Before`, `Validate` and `Authorize` (and `BeforeAsync`, `ValidateAsync` and `AuthorizeAsync`) are interchangeable. They
are three names for one convention, and the only difference between them is the intent the name signals to whoever
reads your code. Wolverine finds them the same way, accepts the same arguments and the same return values
(`HandlerContinuation`, `ProblemDetails` or `IResult` on HTTP, tuples, cascading messages), runs them in the order you
declare them alongside each other and alongside `Load`, and generates the same code for them. They work on the handler
class itself, on a middleware type, and from a policy.

In particular, `Authorize` adds no authorization behaviour of its own: nothing is refused unless the method refuses it,
and there is no automatic 401 or 403. Whatever the method returns is what happens, exactly as it would from `Validate`.
The one thing `Validate` and `Authorize` do that `Before` does not is treat a returned list of messages
(`IEnumerable<string>`, `string[]`, `ValidationOutcome`) as a validation failure; that predates `Authorize`, and
`Authorize` follows `Validate` there.

A `Before` method:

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

The same check named `Validate`:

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

And named `Authorize`, which is only a clearer name for a check on who is calling:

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

The same on a message handler:

<!-- snippet: sample_authorize_method_on_a_message_handler -->
<a id='snippet-sample_authorize_method_on_a_message_handler'></a>
```cs
public record AuthorizedOrder(string User);

public static class AuthorizedOrderHandler
{
    // Exactly what a method named Before or Validate would do; the name only says what it is for
    public static HandlerContinuation Authorize(AuthorizedOrder order)
        => order.User == "admin" ? HandlerContinuation.Continue : HandlerContinuation.Stop;

    public static void Handle(AuthorizedOrder order) => Handled = true;

    public static bool Handled { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/authorize_method_convention_6582.cs#L124-L139' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_authorize_method_on_a_message_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## "After" is before the commit {#after-vs-after-commit}

::: warning
`After` runs after the *handler*, not after the *transaction*. If your side effect must only happen once
the write is durable, use `AfterCommit` instead.
:::

This trips people up because the name reads the other way around. When a chain is transactional, the commit
itself is a postprocessor contributed by the persistence provider -- Marten's `SaveChangesAsync`, EF Core's
`SaveChangesAsync`, and so on. `After` methods are inserted at the *front* of the postprocessors, so they run
**before** that commit:

```
handler()
After()            // <-- the write is NOT durable yet, and the transaction may still fail
SaveChangesAsync() // <-- the commit
FlushOutgoingMessages()
AfterCommit()      // <-- the write is durable
```

So an `After` method that records "the alert was raised" or writes back to a cache is recording something for
a transaction that can still roll back. That is exactly the shape of bug this distinction exists to prevent.

Use `AfterCommit` / `AfterCommitAsync`, or the `[WolverineAfterCommit]` attribute, when the side effect must
follow a durable write:

```csharp
public static class RaiseAlertHandler
{
    public static void Handle(RaiseAlert command, IDocumentSession session)
    {
        session.Events.Append(command.Id, new AlertRaised(command.Reason));
    }

    // Only runs if the append above actually committed
    public static void AfterCommit(AlertLatch latch, RaiseAlert command)
    {
        latch.MarkRaised(command.Id);
    }
}
```

These methods bind parameters exactly like `After` methods do, and they work on message handlers, sagas and
HTTP endpoints alike.

Two behaviours worth knowing:

* **They do not run when the commit throws.** The frames are concatenated without a `try`/`finally`, so an
  exception from the commit unwinds straight past them. If you need something to run either way, that is what
  `Finally` is for.
* **They run after the outbox flush as well as the commit.** A cascading message returned from an
  `AfterCommit` method is therefore sent through the normal end-of-pipeline flush rather than the transaction
  that just committed. If a message has to be atomic with the write, cascade it from the handler instead.

`After`'s position is unchanged and will stay that way -- plenty of post-handler work has nothing to do with
durability, and moving it would silently change behaviour for existing applications.


The generated code for the conventionally applied methods would look like this basic structure:

<!-- snippet: sample_demonstrating_middleware_application -->
<a id='snippet-sample_demonstrating_middleware_application'></a>
```cs
middleware.Before();
try
{
    // call the actual handler methods
    middleware.After();
}
finally
{
    middleware.Finally();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/Middleware.cs#L40-L52' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_demonstrating_middleware_application' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Here's the rules for these conventional middleware classes:

* Can optionally be static classes, and that maybe advantageous when possible from a performance standpoint
* If the middleware class is not static, Wolverine can inject constructor arguments with the same rules as for [handler methods](/guide/handlers/)
* Objects returned from the `Before` / `BeforeAsync` methods can be used as arguments to the inner handler methods or the later "after" or "finally" methods
* A middleware class can have any mix of zero to many "befores", "afters", or "finallys."

## Conditionally Stopping the Message Handling

A "before" method in middleware can be used to stop further message handler by either directly returning `HandlerContinuation` or returning that value as part of a
tuple. If the value `Stop` is returned, Wolverine will stop all of the further message processing (it's done by generating an `if (continuation == HandlerContinuation.Stop) return;` line of code).

Here's an example from the [custom middleware tutorial](/tutorials/middleware) that tries to load a matching `Account` entity referenced
by the incoming message and aborts the message processing if it is not found:

<!-- snippet: sample_accountlookupmiddleware -->
<a id='snippet-sample_accountlookupmiddleware'></a>
```cs
// This is *a* way to build middleware in Wolverine by basically just
// writing functions/methods. There's a naming convention that
// looks for Before/BeforeAsync, Load/LoadAsync, or After/AfterAsync
public static class AccountLookupMiddleware
{
    // Load or LoadAsync tells Wolverine this method should be called before the actual action
    public static async Task<(HandlerContinuation, Account?, OutgoingMessages)> LoadAsync(
        IAccountCommand command,
        ILogger logger,

        // This app is using Marten for persistence
        IDocumentSession session,

        CancellationToken cancellation)
    {
        var account = await session.LoadAsync<Account>(command.AccountId, cancellation);
        if (account == null)
        {
            logger.LogInformation("Unable to find an account for {AccountId}, aborting the requested operation", command.AccountId);

            // Stop here, and publish a message to tell the rest of the system about it
            return (HandlerContinuation.Stop, null, [new InvalidAccount(command.AccountId)]);
        }

        // Keep going, with no extra messages
        return (HandlerContinuation.Continue, account, []);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Middleware/Account.cs#L99-L128' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_accountlookupmiddleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Notice that the middleware above uses a tuple as the return value so that it can both pass an `Account` entity to the inner handler and also
to return the continuation directing Wolverine to continue or stop the message processing. 

Any cascading messages returned in the same tuple as the `HandlerContinuation`, like the `OutgoingMessages` above, are
always enqueued before the stop is checked, so they still go out when the middleware stops the handler. That holds even
when another value from the same tuple is read later by something else, such as a `FromMethod` identity resolution on
`[WriteAggregate]` (fixed in 7.4.2; 7.3.0 through 7.4.1 dropped the messages in that case).

The full sample is [Middleware](https://github.com/JasperFx/CritterStackSamples/tree/main/Middleware) in the CritterStackSamples repository.

## Sending Messages From Middleware

::: tip
Everything shown here works for both middleware methods on external types that are applied to the message handlers,
or to 
:::

::: warning
This will not work for WolverineFx.Http endpoints, but at least there, you'd probably be better served through
returning a `ProblemDetails` response or some other error response to the original caller.
:::

Wolverine *can* send outgoing messages from middleware. You can use either `IMessageBus` directly as shown below:

<!-- snippet: sample_sending_messages_in_before_middleware -->
<a id='snippet-sample_sending_messages_in_before_middleware'></a>
```cs
public static class MaybeBadThingHandler
{
    public static async Task<HandlerContinuation> ValidateAsync(MaybeBadThing thing, IMessageBus bus)
    {
        if (thing.Number > 10)
        {
            await bus.PublishAsync(new RejectYourThing(thing.Number));
            return HandlerContinuation.Stop;
        }

        return HandlerContinuation.Continue;
    }

    public static void Handle(MaybeBadThing message)
    {
        Debug.WriteLine("Got " + message);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/compound_handlers.cs#L163-L183' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_sending_messages_in_before_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or by returning `OutgoingMessages` from a middleware method as shown below:

<!-- snippet: sample_using_outgoing_messages_from_before_middleware -->
<a id='snippet-sample_using_outgoing_messages_from_before_middleware'></a>
```cs
public static class MaybeBadThing2Handler
{
    public static (HandlerContinuation, OutgoingMessages) ValidateAsync(MaybeBadThing2 thing, IMessageBus bus)
    {
        if (thing.Number > 10)
        {
            return (HandlerContinuation.Stop, [new RejectYourThing(thing.Number)]);
        }

        return (HandlerContinuation.Continue, []);
    }

    public static void Handle(MaybeBadThing2 message)
    {
        Debug.WriteLine("Got " + message);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/compound_handlers.cs#L205-L224' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_outgoing_messages_from_before_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->



## Registering Middleware by Message Type

Let's say that some of our message types implement this interface:

<!-- snippet: sample_iaccountcommand -->
<a id='snippet-sample_iaccountcommand'></a>
```cs
public interface IAccountCommand
{
    Guid AccountId { get; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Middleware/Account.cs#L59-L64' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_iaccountcommand' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

We can apply the `AccountMiddleware` from the section above to only these message types by telling Wolverine to only apply this middleware 
to any message that implements the `IAccountCommand` interface like this:

<!-- snippet: sample_registering_middleware_by_message_type -->
<a id='snippet-sample_registering_middleware_by_message_type'></a>
```cs
// Inside of UseWolverine(opts => { ... })

// This middleware should be applied to all handlers where the
// command type implements the IAccountCommand interface that is the
// "detected" message type of the middleware
opts.Policies.ForMessagesOfType<IAccountCommand>().AddMiddleware(typeof(AccountLookupMiddleware));

// Every handler that touches Marten runs in a Marten transaction,
// with Wolverine's outbox, and without a [Transactional] attribute
opts.Policies.AutoApplyTransactions();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Middleware/Program.cs#L71-L82' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_registering_middleware_by_message_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wolverine determines the message type for a middleware class method by assuming that the first
argument is the message type, and then looking for actual messages that implement that interface or
subclass.

## Applying Middleware Explicitly by Attribute

::: tip
You can subclass the `MiddlewareAttribute` class to make more specific middleware applicative attributes for your application. 
:::

You can apply the middleware types to individual handler methods with the `[Middleware]` attribute as shown below:

<!-- snippet: sample_apply_middleware_by_attribute -->
<a id='snippet-sample_apply_middleware_by_attribute'></a>
```cs
public static class SomeHandler
{
    [Middleware(typeof(StopwatchMiddleware))]
    public static void Handle(PotentiallySlowMessage message)
    {
        // do something expensive with the message
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/Middleware.cs#L93-L103' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_apply_middleware_by_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Note that this attribute will accept multiple middleware types. Also note that the `[Middleware]` attribute can be placed either
on an individual handler method or apply to all handler methods on the same handler class if the attribute is at the class level.

### Scoping middleware to HTTP endpoints or message handlers <Badge type="tip" text="7.3" />

A method that is both an [HTTP endpoint and a message handler](/guide/http/endpoints#http-endpoint-message-handler-combo)
gets separately generated code for each side. Middleware can be limited to one side in two ways.

`[Middleware]` takes a `Scoping` that restricts the whole middleware class:

<!-- snippet: sample_middleware_attribute_with_scoping -->
<a id='snippet-sample_middleware_attribute_with_scoping'></a>
```cs
public static class AttributeScoped6749Endpoint
{
    [WolverinePost("/gh-6749/http-only")]
    [Middleware(typeof(HttpOnlyMiddleware6749), Scoping = MiddlewareScoping.HttpEndpoints)]
    public static void Handle(AttributeScoped6749Command command) => ScopedMiddleware6750.Record("handled:6749");

    [WolverinePost("/gh-6749/message-only")]
    [Middleware(typeof(MessageOnlyMiddleware6749), Scoping = MiddlewareScoping.MessageHandlers)]
    public static void Handle(AttributeScoped6749OtherCommand command) => ScopedMiddleware6750.Record("handled:6749-other");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/middleware_scoping_6749_6750.cs#L229-L242' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_middleware_attribute_with_scoping' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or put `MiddlewareScoping` on individual methods of the middleware class with `[WolverineBefore]`, `[WolverineAfter]`,
`[WolverineAfterCommit]`, `[WolverineFinally]`, `[WolverineOnException]` or `[WolverineOnCommitFailed]`. A method without
an attribute applies to both sides:

<!-- snippet: sample_middleware_methods_scoped_to_each_side -->
<a id='snippet-sample_middleware_methods_scoped_to_each_side'></a>
```cs
public static class ScopedMiddleware6750
{
    public static readonly List<string> Calls = [];

    public static void Record(string call)
    {
        lock (Calls)
        {
            Calls.Add(call);
        }
    }

    [WolverineBefore(MiddlewareScoping.HttpEndpoints)]
    public static void BeforeHttp() => Record("before:http");

    [WolverineBefore(MiddlewareScoping.MessageHandlers)]
    public static void BeforeMessage() => Record("before:message");

    public static void Before() => Record("before:any");

    [WolverineAfter(MiddlewareScoping.HttpEndpoints)]
    public static void AfterHttp() => Record("after:http");

    [WolverineAfter(MiddlewareScoping.MessageHandlers)]
    public static void AfterMessage() => Record("after:message");

    public static void After() => Record("after:any");

    [WolverineFinally(MiddlewareScoping.HttpEndpoints)]
    public static void FinallyHttp() => Record("finally:http");

    [WolverineFinally(MiddlewareScoping.MessageHandlers)]
    public static void FinallyMessage() => Record("finally:message");

    public static void Finally() => Record("finally:any");

    [WolverineOnException(MiddlewareScoping.HttpEndpoints)]
    public static void OnExceptionHttp(Scoped6750Failure failure) => Record("on-exception:http");

    [WolverineOnException(MiddlewareScoping.MessageHandlers)]
    public static void OnExceptionMessage(Scoped6750Failure failure) => Record("on-exception:message");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/middleware_scoping_6749_6750.cs#L159-L204' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_middleware_methods_scoped_to_each_side' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The method scoping is honored however the middleware class is applied: with `[Middleware]`, with
`opts.Policies.AddMiddleware()`, with `opts.Policies.ForMessagesOfType<T>().AddMiddleware()`, or with `AddMiddleware()`
on `MapWolverineEndpoints()`. A method scoped to the other side is left out of the generated code altogether, so it can
safely take arguments like `HttpContext` or `Envelope` that only one side can supply.

::: warning
Before Wolverine 7.3, `[Middleware(Scoping = ...)]` had no effect, and a middleware class registered through any of the
policies above had *all* of its methods applied to both sides, whatever their scoping. If you relied on that by
accident, middleware that used to run on both sides now only runs on the side it is scoped to.
:::


## Custom Code Generation

For more advanced usage, you can drop down to the JasperFx.CodeGeneration `Frame` model to directly inject code. The `Frame` model itself -- plus `Variable`, `MethodCall`, and the built-in frames Wolverine composes with -- is documented in depth at [shared-libs.jasperfx.net/codegen](https://shared-libs.jasperfx.net/codegen/).

The first step is to create a JasperFx.CodeGeneration `Frame` class that generates that code around the inner message or HTTP handler:

<!-- snippet: sample_stopwatchframe -->
<a id='snippet-sample_stopwatchframe'></a>
```cs
public class StopwatchFrame : SyncFrame
{
    private readonly IChain _chain;
    private readonly Variable _stopwatch;
    private Variable _logger = null!;

    public StopwatchFrame(IChain chain)
    {
        _chain = chain;

        // This frame creates a Stopwatch, so we
        // expose that fact to the rest of the generated method
        // just in case someone else wants that
        _stopwatch = new Variable(typeof(Stopwatch), "stopwatch", this);
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write($"var stopwatch = new {typeof(Stopwatch).FullNameInCode()}();");
        writer.Write("stopwatch.Start();");

        writer.Write("BLOCK:try");
        Next?.GenerateCode(method, writer);
        writer.FinishBlock();

        // Write a finally block where you record the stopwatch
        writer.Write("BLOCK:finally");

        writer.Write("stopwatch.Stop();");
        writer.Write(
            $"{_logger.Usage}.Log(Microsoft.Extensions.Logging.LogLevel.Information, \"{_chain.Description} ran in \" + {_stopwatch.Usage}.{nameof(Stopwatch.ElapsedMilliseconds)});");

        writer.FinishBlock();
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        // This in effect turns into "I need ILogger<message type> injected into the
        // compiled class"
        _logger = chain.FindVariable(typeof(ILogger));
        yield return _logger;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/Middleware.cs#L149-L194' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stopwatchframe' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


## Custom Attributes

To attach our `StopwatchFrame` as middleware to any route or message handler, we can write a custom attribute based on Wolverine's
`ModifyChainAttribute` class as shown below:

<!-- snippet: sample_stopwatchattribute -->
<a id='snippet-sample_stopwatchattribute'></a>
```cs
public class StopwatchAttribute : ModifyChainAttribute
{
    public override void Modify(IChain chain, GenerationRules rules, IServiceContainer container)
    {
        chain.Middleware.Add(new StopwatchFrame(chain));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/Middleware.cs#L196-L205' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stopwatchattribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This attribute can now be placed either on a specific HTTP route endpoint method or message handler method to **only** apply to
that specific action, or it can be placed on a `Handler` or `Endpoint` class to apply to all methods exported by that type.

Here's an example:

<!-- snippet: sample_clockedendpoint -->
<a id='snippet-sample_clockedendpoint'></a>
```cs
public class ClockedEndpoint
{
    [Stopwatch]
    public string get_clocked()
    {
        return "how fast";
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/Middleware.cs#L207-L217' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_clockedendpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`ClockedEndpoint` isn't hosted in a runnable sample, so for the real generated code look at its closest cousin, the
`GET /timed` route of the `MeasuredEndpoint` shown in [Using Configure(chain) Methods](/guide/http/middleware#using-configure-chain-methods).
That endpoint wraps the same kind of stopwatch around the endpoint method through a `StopwatchMiddleware` class with
`Before()` and `Finally()` methods, and this is the code Wolverine generates for it:

```cs
public sealed class GET_timed : HttpHandler
{
    private readonly WolverineHttpOptions _wolverineHttpOptions;
    private readonly ILogger<MeasuredEndpoint> _loggerForMessage;

    public GET_timed(WolverineHttpOptions wolverineHttpOptions, ILogger<MeasuredEndpoint> loggerForMessage) : base(wolverineHttpOptions)
    {
        _wolverineHttpOptions = wolverineHttpOptions;
        _loggerForMessage = loggerForMessage;
    }

    public override async Task Handle(HttpContext httpContext)
    {
        var stopwatchMiddleware = new StopwatchMiddleware();
        // (Open Telemetry tagging omitted)
        stopwatchMiddleware.Before();
        var measuredEndpoint = new MeasuredEndpoint();
        
        // The actual HTTP request handler execution
        var result_of_Get = await measuredEndpoint.Get().ConfigureAwait(false);

        stopwatchMiddleware.Finally(((ILogger)_loggerForMessage), httpContext);
        await WriteString(httpContext, result_of_Get, 404);
    }
}
```

::: tip
That's what Wolverine 7.0 generates for this endpoint today, lightly trimmed. To see the real thing for your own endpoints, run `dotnet run -- codegen preview`.
:::

`ModifyChainAttribute` is a generic way to add middleware or post processing frames, but if you need to configure things specific to routes or message handlers, you can also use `ModifyHandlerChainAttribute` for message handlers or `ModifyHttpChainAttribute` for HTTP endpoints.


## Policies

::: tip warning
Again, please go easy with this feature and try not to shoot yourself in the foot by getting too aggressive with custom policies
:::

You can register user-defined policies that apply to all chains or some subset of chains. For message handlers, implement this interface:

<!-- snippet: sample_ihandlerpolicy -->
<a id='snippet-sample_ihandlerpolicy'></a>
```cs
/// <summary>
///     Use to apply your own conventions or policies to message handlers
/// </summary>
public interface IHandlerPolicy : IWolverinePolicy
{
    /// <summary>
    ///     Called during bootstrapping to alter how the message handlers are configured
    /// </summary>
    /// <param name="chains"></param>
    /// <param name="rules"></param>
    /// <param name="container">The application's underlying IoC Container</param>
    void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Wolverine/Configuration/IHandlerPolicy.cs#L69-L84' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_ihandlerpolicy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Here's a simple sample that registers middleware on each handler chain:

<!-- snippet: sample_wrapwithsimple -->
<a id='snippet-sample_wrapwithsimple'></a>
```cs
public class WrapWithSimple : IHandlerPolicy
{
    public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains) chain.Middleware.Add(new SimpleWrapper());
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/BootstrappingSamples.cs#L56-L65' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wrapwithsimple' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Then register your custom `IHandlerPolicy` with a Wolverine application like this:

<!-- snippet: sample_appwithhandlerpolicy -->
<a id='snippet-sample_appwithhandlerpolicy'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts => { opts.Policies.Add<WrapWithSimple>(); }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/BootstrappingSamples.cs#L16-L20' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_appwithhandlerpolicy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Using Configure(chain) Methods

::: tip warning
This feature is experimental, but is meant to provide an easy way to apply middleware or other configuration to specific HTTP endpoints or
message handlers without writing custom policies or having to resort to all new attributes.
:::

There's one last option for configuring chains by a naming convention. If you want to configure the chains from just one handler or endpoint class,
you can implement a method with one of these signatures:

```csharp
public static void Configure(IChain chain)
{
    // gets called for each endpoint or message handling method
    // on just this class
}

public static void Configure(HttpChain chain)
{
    // gets called for each endpoint method on this class
}

public static void Configure(HandlerChain chain)
{
    // gets called for each message handling method
    // on just this class
}
```

Here's an example of this being used from Wolverine's test suite:

<!-- snippet: sample_customized_handler_using_configure -->
<a id='snippet-sample_customized_handler_using_configure'></a>
```cs
public class CustomizedHandler
{
    public void Handle(SpecialMessage message)
    {
        // actually handle the SpecialMessage
    }

    public static void Configure(HandlerChain chain)
    {
        chain.Middleware.Add(new CustomFrame());

        // Turning off all execution tracking logging
        // from Wolverine for just this message type
        // Error logging will still be enabled on failures
        chain.SuccessLogLevel = LogLevel.None;
        chain.ProcessingLogLevel = LogLevel.None;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Configuration/can_customize_handler_chain_through_Configure_call_on_HandlerType.cs#L25-L45' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_customized_handler_using_configure' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Compile-time Safe Configuration with IHandlerConfiguration

As an alternative to the naming convention above, your handler class can implement the `IHandlerConfiguration` interface. This provides compile-time validation of the method name and signature, preventing silent failures from misspellings or incorrect parameter types:

<!-- snippet: sample_customized_handler_using_ihandlerconfiguration -->
<a id='snippet-sample_customized_handler_using_ihandlerconfiguration'></a>
```cs
public class InterfaceConfiguredHandler : IHandlerConfiguration
{
    public void Handle(InterfaceConfiguredMessage message)
    {
        // handle the message
    }

    public static void Configure(HandlerChain chain)
    {
        chain.Middleware.Add(new CustomFrame());

        chain.SuccessLogLevel = LogLevel.None;
        chain.ProcessingLogLevel = LogLevel.None;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Configuration/can_customize_handler_chain_through_IHandlerConfiguration.cs#L35-L52' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_customized_handler_using_ihandlerconfiguration' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Both approaches are functionally equivalent at runtime; the interface simply adds a compile-time contract that prevents the `Configure` method from being silently ignored if the name or parameters are incorrect.

## Sending Messages from Middleware

Wolverine 5.0 included some improvements to the usage of middleware *external* to the main handler or
HTTP endpoint types to enable you to send messages through the usage of `OutgoingMessages` return types.

You can now write middleware method like this:

<!-- snippet: sample_send_messages_through_outgoing_messages_with_external_middleware -->
<a id='snippet-sample_send_messages_through_outgoing_messages_with_external_middleware'></a>
```cs
public record MaybeBadThing4(int Number);

public static class MaybeBadThing4Middleware
{
    public static (OutgoingMessages, HandlerContinuation) Validate(MaybeBadThing4 thing)
    {
        if (thing.Number > 10)
        {
            return ([new RejectYourThing(thing.Number)], HandlerContinuation.Stop);
        }

        return ([], HandlerContinuation.Continue);
    }
}

[Middleware(typeof(MaybeBadThing4Middleware))]
public static class MaybeBadThing4Handler
{
    public static void Handle(MaybeBadThing4 message)
    {
        Debug.WriteLine("Got " + message);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/compound_handlers.cs#L254-L279' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_send_messages_through_outgoing_messages_with_external_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And any objects in the `OutgoingMessages` return value from the middleware method will be sent as cascaded
messages. Wolverine will also apply a "maybe stop" frame from the `IHandlerContinuation` as well.

## Parameter Value Sources <Badge type="tip" text="5.25" />

When using `WolverineParameterAttribute` subclasses (like `[Aggregate]`, `[WriteAggregate]`), you can control
where parameter values are resolved from using the `ValueSource` property or the convenience shorthand properties.

### From an Envelope Header

Use `FromHeader` to resolve a value from the message envelope's headers:

```cs
public void Handle(
    ProcessOrder command,
    [WriteAggregate(FromHeader = "X-Tenant-Id")] TenantAggregate tenant)
{
    // tenant loaded using the value from the "X-Tenant-Id" envelope header
}
```

### From a Static Method

Use `FromMethod` to resolve a value from a static method on the handler class. The method's parameters
are resolved via method injection:

```cs
public class ProcessOrderHandler
{
    public static Guid ResolveTenantId(IMessageContext context)
    {
        context.Envelope!.TryGetHeader("X-Tenant-Id", out var tenantId);
        return Guid.Parse(tenantId!);
    }

    public void Handle(
        ProcessOrder command,
        [WriteAggregate(FromMethod = "ResolveTenantId")] TenantAggregate tenant)
    {
        // tenant loaded using the Guid returned by ResolveTenantId()
    }
}
```

::: warning
`FromClaim` is only supported in HTTP endpoints and will throw an `InvalidOperationException` if
used in a message handler.
:::

