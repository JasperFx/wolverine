# Message Handlers

To be as clear as possible, **there is zero runtime Reflection happening within the Wolverine execution runtime pipeline**. Like
all halfway serious frameworks, Wolverine only uses Reflection for configuration and bootstrapping. At actual runtime, Wolverine
uses code generation (which might by dynamically compiled at runtime) to create the wrapping code that bridges Wolverine to
your application code. 

::: tip
Wolverine's guiding philosophy is to remove code ceremony from a developer's day to day coding, but that comes
at the cost of using conventions that some developers will decry as "too much magic." If you actually prefer having
explicit interfaces or base classes or required attributes to direct your code, Wolverine will let you do that too, so don't go 
anywhere just yet!
:::

Since the whole purpose of Wolverine is to connect incoming messages to handling code, most of your time as a user of Wolverine is going to be spent
writing and testing Wolverine message handlers. Let's just jump right into the simplest possible message handler implementation:

<!-- snippet: sample_simplest_possible_handler -->
<a id='snippet-sample_simplest_possible_handler'></a>
```cs
public class MyMessageHandler
{
    public void Handle(MyMessage message)
    {
        Console.WriteLine("I got a message!");
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/HandlerExamples.cs#L89-L98' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_simplest_possible_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If you've used other messaging, command execution, or so-called "mediator" tools in .NET, you'll surely notice the absence of any kind of
required `IHandler<T>` type interface that frameworks typically require in order to make your custom code executable by the framework. Instead,
Wolverine intelligently wraps dynamic code around *your* code based on naming conventions to
allow *you* to just write plain old .NET code without any framework specific artifacts in your way.

Back to the handler code, at the point which you pass a new message into Wolverine like so:

<!-- snippet: sample_publish_mymessage -->
<a id='snippet-sample_publish_mymessage'></a>
```cs
public static async Task publish_command(IMessageBus bus)
{
    await bus.PublishAsync(new MyMessage());
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/HandlerExamples.cs#L102-L108' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_publish_mymessage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Between the call to `IMessageBus.PublishAsync()` and `MyMessageHandler.Handle(MyMessage)` there's a couple things
going on:

1. Wolverine's built in, [automatic handler discovery](/guide/handlers/discovery) has to find the candidate message handler methods
   and correlate them by message type
2. Wolverine's [runtime message processing](/guide/runtime) builds some connective code at runtime to relay the
   messages passed into `IMessageBus` to the right message handler methods

Before diving into the exact rules for message handlers, here are some valid handler methods:

<!-- snippet: sample_validmessagehandlers -->
<a id='snippet-sample_validmessagehandlers'></a>
```cs
[WolverineHandler]
public class ValidMessageHandlers
{
    // There's only one argument, so we'll assume that
    // argument is the message
    public void Handle(Message1 something)
    {
    }

    // The parameter named "message" is assumed to be the message type
    public Task ConsumeAsync(Message1 message, IDocumentSession session)
    {
        return session.SaveChangesAsync();
    }

    // In this usage, we're "cascading" a new message of type
    // Message2
    public Task<Message2> HandleAsync(Message1 message, IDocumentSession session)
    {
        return Task.FromResult(new Message2());
    }

    // In this usage we're "cascading" 0 to many additional
    // messages from the return value
    public IEnumerable<object> Handle(Message3 message)
    {
        yield return new Message1();
        yield return new Message2();
    }

    // It's perfectly valid to have multiple handler methods
    // for a given message type. Each will be called in sequence
    // they were discovered
    public void Consume(Message1 input, IEmailService emails)
    {
    }

    // You can inject additional services directly into the handler
    // method
    public ValueTask ConsumeAsync(Message3 weirdName, IEmailService service)
    {
        return ValueTask.CompletedTask;
    }

    public interface IEvent
    {
        string CustomerId { get; }
        Guid Id { get; }
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/HandlerExamples.cs#L10-L62' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_validmessagehandlers' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It's also valid to use class instances with constructor arguments for your handlers:

<!-- snippet: sample_instance_handler -->
<a id='snippet-sample_instance_handler'></a>
```cs
// Wolverine does constructor injection as you're probably
// used to with basically every other framework in .NET
public class CreateProjectHandler(IProjectRepository Repository)
{
    public async Task HandleAsync(CreateProject message)
    {
        await Repository.CreateAsync(new Project(message.Name));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/HandlerExamples.cs#L71-L82' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_instance_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Rules for Message Handlers

::: info
The naming conventions in Wolverine are descended from a much earlier tool (FubuTransportation circa 2013, which was in turn meant to replace and even older tool called Rhino Service Bus) and the exact origins of
the particular names are lost in the mist of time
:::

* Message handlers must be public types with a public constructor. Sorry folks, but the code generation strategy
  that Wolverine uses requires this.
* Likewise, the handler methods must also be public
* Yet again, the message type must be public
* The first argument of the handler method must be the message type
* It's legal to connect multiple handler methods to a single message type. Whether that's a good idea or not
  is up to you and your use case
* Handler methods can be either instance methods or static methods
* It's legal to accept either an interface or abstract class as a message type, but read the documentation on that below first

For naming conventions:

* Handler type names should be suffixed with either `Handler` or `Consumer`
* Handler method names should be either `Handle()` or `Consume()`

Also see [stateful sagas](/guide/durability/sagas) as they have some additional rules.

See [return values](./return-values) for much more information about what types can be returned from a handler method and how Wolverine
would use those values.

## Multiple Handlers for the Same Message Type <Badge type="tip" text="7.0" />

::: tip
Pay attention to this section if you are trying to utilize a "Modular Monolith" architecture.
:::

Let's say that you want to take more than one action on a message type published in or to your
application. In this case you'll probably have more than one handler class for the exact same
message type. From Wolverine 7.0, **every handler type gets its own handler chain**: its own generated code, service
scope, transaction, error handling policies and deduplication scope. Handlers of the same message do not commit
together, and one failing does not roll back the others. There is nothing to configure.

::: info
Wolverine 6.x combined every handler of a message type into one logical handler that ran in one transaction by default
(`MultipleHandlerBehavior.ClassicCombineIntoOneLogicalHandler`), and only separated them under
`MultipleHandlerBehavior.Separated`. 7.0 removed `MultipleHandlerBehavior` and always behaves the way `Separated` did.
See [one handler chain per handler type](/guide/migration#one-handler-chain-per-handler-type-breaking) in the migration
guide.
:::

For example, let's say that you have these handlers for the same message type of `MyApp.Orders.OrderCreated`:

1. `MyApp.Module1.OrderCreatedHandler`
2. `MyApp.Module2.OrderCreatedHandler`
3. `MyApp.Module3.OrderCreatedHandler`

Wolverine creates three completely separate handler chains and local queues named:

1. "myapp.module1.ordercreatedhandler" which only executes `MyApp.Module1.OrderCreatedHandler`
2. "myapp.module2.ordercreatedhandler" which only executes `MyApp.Module2.OrderCreatedHandler`
3. "myapp.module3.ordercreatedhandler" which only executes `MyApp.Module3.OrderCreatedHandler`

Publishing an `OrderCreated` message puts one copy on each of those queues. A message type with only one handler type
keeps its local queue named for the message type, unless you opt into
[naming every local queue by its handler type](/guide/messaging/transports/local#naming-local-queues-by-handler-type)
with `NameQueuesByHandlerType()`. <!-- Jeremy to review -->

Likewise, if you are using conventional routing for an external message broker, Wolverine creates a separate listener
for each individual handler type and keys the naming off of the handler type *if* there is more than one handler type
for the message type. So with the baseline Rabbit MQ conventions you would end up with three Rabbit MQ queues that each
had a "sticky" relationship to one particular handler like so:

1. Listening to a queue named "MyApp.Module1.OrderCreatedHandler" that executes the `MyApp.Module1.OrderCreatedHandler` handler
2. And you get the picture...

A few more rules:

* One saga type's `Start`, `Handle` and `NotFound` methods for a message are one saga chain. A saga and a plain handler
  for the same message are two chains, as are several saga types for one message.
* Two methods on one (non-saga) handler class for the same message type are a startup error. Merge them into one method
  or move one to another class.
* `InvokeAsync(message)` runs every chain inline, one after another, each in its own transaction. The first failure
  stops the run and throws [`HandlerInvocationException`](/errors/handler-invocation-exception); the chains that already ran are not rolled back.
  `InvokeAsync<T>()` and `StreamAsync<T>()` run only the one chain whose handler returns `T`, and throw
  [`AmbiguousHandlerChainException`](/errors/ambiguous-handler-chain-exception) if no chain or more than one does.
* `HandlerGraph.ChainFor(messageType)` throws `AmbiguousHandlerChainException` for such a message type. Use
  `ChainsFor(messageType)` for all of its chains, or `ChainFor(messageType, handlerType)` (`ChainFor<TMessage, THandler>()`)
  for one of them.

## Message Handler Parameters

::: info
If you're thinking to yourself, hmm, the method injection seems a lot like ASP.NET Core Minimal APIs,
Wolverine has been baking an embarrassingly long time and had that implemented years earlier. Just saying.
:::

The first argument always has to be the message type, but after that, you can accept:

* Additional services from your application's IoC container
* `Envelope` from Wolverine to interrogate metadata about the current message
* `IMessageContext` or `IMessageBus` from Wolverine scoped to the current message being handled
* `CancellationToken` for the current message execution to check for timeouts or system shut down
* `IMessageAttachments` for [the files attached to the message](/guide/durability/claim-checks#attaching-files-to-a-message) <Badge type="tip" text="7.5" />
* `DateTime now` or `DateTimeOffset now` for the current time. Don't laugh, I like doing this for testability's sake. Wolverine.HTTP endpoints [support this same convention](/guide/http/endpoints#the-current-time) as of 6.28.
  <Badge type="tip" text="7.3" /> The time comes from the registered `TimeProvider`, so a test clock such as `FakeTimeProvider` controls it (see [the current time in tests](#the-current-time-in-tests)).

Some add ons or middleware add other possibilities as well.

## Handler Lifecycle & Service Dependencies

Handler methods can be instance methods on handler classes if it's desirable to scope the handler object to the message:

<!-- snippet: sample_examplehandlerbyinstance -->
<a id='snippet-sample_examplehandlerbyinstance'></a>
```cs
public class ExampleHandler
{
    public void Handle(Message1 message)
    {
        // Do work synchronously
    }

    public Task Handle(Message2 message)
    {
        // Do work asynchronously
        return Task.CompletedTask;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/HandlerExamples.cs#L113-L128' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_examplehandlerbyinstance' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

When using instance methods, the containing handler type will be scoped to a single message and be
disposed afterward. In the case of instance methods, it's perfectly legal to use constructor injection
to resolve IoC registered dependencies as shown below:

<!-- snippet: sample_handlerbuiltbyconstructorinjection -->
<a id='snippet-sample_handlerbuiltbyconstructorinjection'></a>
```cs
public class ServiceUsingHandler
{
    private readonly IDocumentSession _session;

    public ServiceUsingHandler(IDocumentSession session)
    {
        _session = session;
    }

    public Task Handle(InvoiceCreated created)
    {
        var invoice = new Invoice { Id = created.InvoiceId };
        _session.Store(invoice);

        return _session.SaveChangesAsync();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/HandlerExamples.cs#L155-L174' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_handlerbuiltbyconstructorinjection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
Using a static method as your message handler can be a small performance
improvement by avoiding the need to create and garbage collect new objects at runtime.
:::

As an alternative, you can also use static methods as message handlers:

<!-- snippet: sample_examplehandlerbystaticmethods -->
<a id='snippet-sample_examplehandlerbystaticmethods'></a>
```cs
public static class ExampleHandler
{
    public static void Handle(Message1 message)
    {
        // Do work synchronously
    }

    public static Task Handle(Message2 message)
    {
        // Do work asynchronously
        return Task.CompletedTask;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/HandlerExamples.cs#L133-L148' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_examplehandlerbystaticmethods' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The handler classes can be static classes as well. This technique gets much more useful when combined with Wolverine's
support for method injection in a following section.


## Method Injection

Similar to ASP.NET Core, Wolverine supports the concept of [method injection](https://www.martinfowler.com/articles/injection.html) in handler methods where you can just accept additional
arguments that will be passed into your method by Wolverine when a new message is being handled.

Below is an example action method that takes in a dependency on an `IDocumentSession` from [Marten](https://martendb.io):

<!-- snippet: sample_handlerusingmethodinjection -->
<a id='snippet-sample_handlerusingmethodinjection'></a>
```cs
public static class MethodInjectionHandler
{
    public static Task Handle(InvoiceCreated message, IDocumentSession session)
    {
        var invoice = new Invoice { Id = message.InvoiceId };
        session.Store(invoice);

        return session.SaveChangesAsync();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/HandlerExamples.cs#L181-L193' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_handlerusingmethodinjection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

So, what can be injected as an argument to your message handler?

1. Any service that is registered in your application's IoC container
1. `Envelope`
1. The current time in UTC if you have a parameter like `DateTime now` or `DateTimeOffset now`
1. Services or variables that match a registered code generation strategy. 

### The current time in tests <Badge type="tip" text="7.3" />

A `DateTimeOffset now` or `DateTime now` argument is read from the application's registered `TimeProvider`, the same
clock Wolverine schedules messages on. Register a `FakeTimeProvider` (or let Bobcat's spec clock do it) and a handler
written in the pure style gets the test's time:

<!-- snippet: sample_now_argument_from_the_time_provider -->
<a id='snippet-sample_now_argument_from_the_time_provider'></a>
```cs
public static class StampHandler6739
{
    // Both come from the registered TimeProvider, so a test clock controls them
    public static Stamped6739 Handle(Stamp6739 command, DateTimeOffset now, DateTime today)
        => new(now, today);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/now_argument_reads_the_application_clock_6739.cs#L78-L87' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_now_argument_from_the_time_provider' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The provider is resolved once for the generated handler, so the cost per message is a single `GetUtcNow()` call. When
the application registers no `TimeProvider`, Wolverine registers `TimeProvider.System`, so `now` is the real clock just as
it was. Before Wolverine 7.3 it was always `DateTimeOffset.UtcNow`, which no test clock could reach, and injecting
`TimeProvider` itself was the workaround.

## Cascading Messages from Actions

See [Cascading Messages](/guide/handlers/cascading) for more details on this feature. Just know that a message "cascaded" from a handler
is effectively the same thing as calling `IMessageBus.PublishAsync()` and gets handled independently from the originating
message.


## "Compound Handlers"

::: info
Wolverine's "compound handler" feature where handlers can be built from multiple methods that are called one at a time
by Wolverine was heavily inspired by Jim Shore's writing on the "A-Frame Architecture". See Jeremy's post [A-Frame Architecture with Wolverine](https://jeremydmiller.com/2023/07/19/a-frame-architecture-with-wolverine/)
for more background on the goals and philosophy behind this approach.
:::

It's frequently advantageous to split message handling for a single message up into methods that load any necessary data and the business logic that
transforms the current state or decides to take other actions. Wolverine allows you to use the [conventional middleware naming conventions](/guide/handlers/middleware.html#conventional-middleware) on each handler
to do exactly this. The goal here is to use separate methods for different concerns like loading data or validating data so that
the "main" message handler (or HTTP endpoint method) can be a pure function that is completely focused on domain logic or business
workflow logic for easy reasoning and effective unit testing. This is Wolverine's way of creating separation of concerns in a vertical slice without incurring the overhead of typical
Onion/Clean/Hexagonal/Ports and Adapters code organization strategies.

That's a lot of words, so let's consider the case of a message handler that is used to initiate the shipment of an order. That handler will ultimately need to load 
data for both the order itself and the customer information in order to figure out exactly what to ship out, how to ship it (overnight air? 2 day ground delivery?), and where.

Using Wolverine's compound handler feature, that might look like this: 

<!-- snippet: sample_shiporderhandler -->
<a id='snippet-sample_shiporderhandler'></a>
```cs
public static class ShipOrderHandler
{
    // This would be called first
    public static async Task<(Order, Customer)> LoadAsync(ShipOrder command, IDocumentSession session)
    {
        var order = await session.LoadAsync<Order>(command.OrderId);
        if (order == null)
        {
            throw new MissingOrderException(command.OrderId);
        }

        var customer = await session.LoadAsync<Customer>(command.CustomerId);

        return (order, customer!);
    }

    // By making this method completely synchronous and having it just receive the
    // data it needs to make determinations of what to do next, Wolverine makes this
    // business logic easy to unit test
    public static IEnumerable<object> Handle(ShipOrder command, Order order, Customer customer)
    {
        // use the command data, plus the related Order & Customer data to
        // "decide" what action to take next

        yield return new MailOvernight(order.Id);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/CompoundHandlerSamples.cs#L28-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_shiporderhandler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning One handler per class when it uses middleware methods
A `Before`, `Load`, `Validate`, `Authorize`, `After`, `Finally` or `OnException` method (or a method marked `[WolverineBefore]`,
`[WolverineAfter]` and the like) on a handler class applies to **every** handler in that class, not only to the one it was
written for. Wolverine doesn't filter these methods by message type. So a `LoadAsync(GuestLeftHotel e)` next to a
`Handle(ReviewGuestRosterRow row)` is woven into the `ReviewGuestRosterRow` handler too, where nothing can supply a
`GuestLeftHotel`.

Whenever a handler class uses these middleware methods, give each handler its own class. When one doesn't fit, code
generation fails with a `HandlerClassMiddlewareMismatchException` <Badge type="tip" text="7.2" /> that names the
middleware method and the handler it doesn't fit, instead of a bare `UnResolvableVariableException`.
:::

The naming conventions for what Wolverine will consider to be either a "before" or "after" method is shown below:

Here's the conventions:

| Lifecycle                                                | Method Names                |
|----------------------------------------------------------|-----------------------------|
| Before the Handler(s)                                    | `Before`, `BeforeAsync`, `Load`, `LoadAsync`, `Validate`, `ValidateAsync`, `Authorize`, `AuthorizeAsync` |
| After the Handler(s)                                     | `After`, `AfterAsync`, `PostProcess`, `PostProcessAsync` |
| In `finally` blocks after the Handlers & "After" methods | `Finally`, `FinallyAsync`   |

The exact name has no impact on functionality, but the idiom is that `Load/LoadAsync` is used to load input data for 
the main handler method. These methods can be thought of as "setting the table" for whatever the main handler method
actually needs to do. `Validate/ValidateAsync` are primarily for validating the incoming command or HTTP request against
the current system state to "decide" if the message handling or HTTP request should continue. `Authorize/AuthorizeAsync`
<Badge type="tip" text="7.2" /> are the same as `Validate` under a name that says the check is about who is calling; see
[Before, Validate and Authorize are the same thing](/guide/handlers/middleware#before-validate-and-authorize).
The choice of method name is really up to you as a description of what that method actually does.

You can also mark any public method on a message handler or HTTP endpoint class with the Wolverine `[Before]` or `[After]`
attributes so that you can use more specifically descriptive method names. These methods are mostly ordered from top to 
bottom depending on the order you define them in your handler class -- but Wolverine will reorder the methods when one method 
produces an input to another method. In a way, think of the compound handler technique in Wolverine as a cousin to
[Railway Programming](https://fsharpforfunandprofit.com/rop/).


## Using the Message Envelope

To access the `Envelope` for the current message being handled in your message handler, just accept `Envelope` as a method
argument like this:

<!-- snippet: sample_handlerusingenvelope -->
<a id='snippet-sample_handlerusingenvelope'></a>
```cs
public class EnvelopeUsingHandler
{
    public void Handle(InvoiceCreated message, Envelope envelope)
    {
        var howOldIsThisMessage =
            DateTimeOffset.Now.Subtract(envelope.SentAt);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/HandlerExamples.cs#L196-L206' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_handlerusingenvelope' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


## Using the Current IMessageContext

If you want to access or use the current `IMessageContext` for the message being handled to send response messages
or maybe to enqueue local commands within the current outbox scope, just take in `IMessageContext` as a method argument
like in this example:

<!-- snippet: sample_handler_using_imessagecontext -->
<a id='snippet-sample_handler_using_imessagecontext'></a>
```cs
public class PingHandler
{
    public ValueTask Handle(Ping ping, ILogger<PingHandler> logger, IMessageContext context)
    {
        logger.LogInformation("Got Ping #{Number}", ping.Number);
        return context.RespondToSenderAsync(new Pong(ping.Number));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PingPong/PingHandlerUsingMessageContext.cs#L10-L19' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_handler_using_imessagecontext' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<Badge type="tip" text="7.0" /> Wolverine never reads a method body, so a message a handler sends or schedules through
`IMessageContext` or `IMessageBus` is invisible to `describe-event-model`, and for a saga to `saga-flow` and
CritterWatch's saga view, unlike a cascaded return value. Declare it with `[Sends(typeof(...))]` or `[Schedules(typeof(...))]` from `Wolverine.Attributes`
on the method or the handler type. They're purely diagnostic, and dispatch never reads them. See
[declaring what a method sends or schedules](/guide/durability/sagas#declaring-what-a-method-sends-or-schedules). <!-- Jeremy to review -->

## Validation

Wolverine provides several options for validating messages before they are processed by your handler logic. These range from lightweight, inline validation to full integration with popular validation libraries.

### Lightweight Validation with String Messages

The simplest approach is to add a `Validate` or `ValidateAsync` method to your handler class that returns validation error messages as strings. If any messages are returned, Wolverine will log them and abort the handler execution.

Supported return types are `IEnumerable<string>`, `string[]`, `Task<string[]>`, and `ValueTask<string[]>`.

There is also a special wrapper type `ValidationOutcome` that allows you to group the validationmessages by a key.

For **message handlers**, Wolverine will:
1. Check if there are any validation messages
2. If none, continue processing
3. If there are messages, log each one as a warning using `ILogger`
4. Abort the handler by returning early

<!-- snippet: sample_simple_validation_ienumerable -->
<a id='snippet-sample_simple_validation_ienumerable'></a>
```cs
public record SimpleValidateEnumerableMessage(int Number);

public static class SimpleValidationEnumerableHandler
{
    public static IEnumerable<string> Validate(SimpleValidateEnumerableMessage message)
    {
        if (message.Number > 10)
        {
            yield return "Number must be 10 or less";
        }
    }

    public static void Handle(SimpleValidateEnumerableMessage message)
    {
        Debug.WriteLine("Handled " + message);
        Handled = true;
    }

    public static bool Handled { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/simple_validation_handlers.cs#L179-L201' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_simple_validation_ienumerable' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

You can also use synchronous `string[]` returns:

<!-- snippet: sample_simple_validation_string_array -->
<a id='snippet-sample_simple_validation_string_array'></a>
```cs
public record SimpleValidateStringArrayMessage(int Number);

public static class SimpleValidationStringArrayHandler
{
    public static string[] Validate(SimpleValidateStringArrayMessage message)
    {
        if (message.Number > 10)
        {
            return ["Number must be 10 or less"];
        }

        return [];
    }

    public static void Handle(SimpleValidateStringArrayMessage message)
    {
        Debug.WriteLine("Handled " + message);
        Handled = true;
    }

    public static bool Handled { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/simple_validation_handlers.cs#L203-L227' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_simple_validation_string_array' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or asynchronous validation:

<!-- snippet: sample_simple_validation_async -->
<a id='snippet-sample_simple_validation_async'></a>
```cs
public record SimpleValidateAsyncMessage(int Number);

public static class SimpleValidationAsyncHandler
{
    public static Task<string[]> ValidateAsync(SimpleValidateAsyncMessage message)
    {
        if (message.Number > 10)
        {
            return Task.FromResult(new[] { "Number must be 10 or less" });
        }

        return Task.FromResult(Array.Empty<string>());
    }

    public static void Handle(SimpleValidateAsyncMessage message)
    {
        Debug.WriteLine("Handled " + message);
        Handled = true;
    }

    public static bool Handled { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/simple_validation_handlers.cs#L229-L253' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_simple_validation_async' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Using `ValidationOutcome` is similar:

<!-- snippet: sample_simple_validation_validationoutcome -->
<a id='snippet-sample_simple_validation_validationoutcome'></a>
```cs
public record SimpleValidateValidationOutcomeMessage(int Number);

public static class SimpleValidationValidationOutcomeHandler
{
    public static ValidationOutcome ValidateAsync(SimpleValidateValidationOutcomeMessage message)
    {
        if (message.Number > 10)
        {
            return [new(nameof(SimpleValidateValidationOutcomeMessage.Number), "Number must be 10 or less")];
        }

        return [];
    }

    public static void Handle(SimpleValidateValidationOutcomeMessage message)
    {
        Debug.WriteLine("Handled " + message);
        Handled = true;
    }

    public static bool Handled { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/simple_validation_handlers.cs#L281-L304' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_simple_validation_validationoutcome' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Validation with RequirementResult

For more structured validation, your `Validate` or `ValidateAsync` method can return a `RequirementResult` record that combines a `HandlerContinuation` branch with an array of string messages:

```csharp
public record RequirementResult(HandlerContinuation Branch, string[] Messages);
```

If `Branch == Continue`, processing continues normally. If `Branch == Stop`:

- For **message handlers**, Wolverine logs each message as a warning (or "Invalid Request" if no messages) and aborts the handler
- For **HTTP endpoints**, Wolverine returns a `ProblemDetails` with status 400. If messages are provided, they are included in the `errors` extension. If messages are empty, `ProblemDetails.Detail` is set to `"Invalid Request"`

Synchronous validation:

<!-- snippet: sample_requirement_result_validation -->
<a id='snippet-sample_requirement_result_validation'></a>
```cs
public record RequirementResultMessage(int Number);

public static class RequirementResultHandler
{
    public static RequirementResult Validate(RequirementResultMessage message)
    {
        if (message.Number > 10)
        {
            return new RequirementResult(HandlerContinuation.Stop, ["Number must be 10 or less"]);
        }

        return new RequirementResult(HandlerContinuation.Continue, []);
    }

    public static void Handle(RequirementResultMessage message)
    {
        Debug.WriteLine("Handled " + message);
        Handled = true;
    }

    public static bool Handled { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/requirement_result_validation_handlers.cs#L81-L105' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_requirement_result_validation' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Asynchronous validation:

<!-- snippet: sample_requirement_result_validation_async -->
<a id='snippet-sample_requirement_result_validation_async'></a>
```cs
public record AsyncRequirementResultMessage(int Number);

public static class AsyncRequirementResultHandler
{
    public static Task<RequirementResult> ValidateAsync(AsyncRequirementResultMessage message)
    {
        if (message.Number > 10)
        {
            return Task.FromResult(new RequirementResult(HandlerContinuation.Stop, ["Number must be 10 or less"]));
        }

        return Task.FromResult(new RequirementResult(HandlerContinuation.Continue, []));
    }

    public static void Handle(AsyncRequirementResultMessage message)
    {
        Debug.WriteLine("Handled " + message);
        Handled = true;
    }

    public static bool Handled { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/requirement_result_validation_handlers.cs#L107-L131' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_requirement_result_validation_async' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Validation with empty messages (still stops processing):

<!-- snippet: sample_requirement_result_validation_empty_messages -->
<a id='snippet-sample_requirement_result_validation_empty_messages'></a>
```cs
public record EmptyMessagesRequirementResultMessage(int Number);

public static class EmptyMessagesRequirementResultHandler
{
    public static RequirementResult Validate(EmptyMessagesRequirementResultMessage message)
    {
        if (message.Number > 10)
        {
            return new RequirementResult(HandlerContinuation.Stop, []);
        }

        return new RequirementResult(HandlerContinuation.Continue, []);
    }

    public static void Handle(EmptyMessagesRequirementResultMessage message)
    {
        Debug.WriteLine("Handled " + message);
        Handled = true;
    }

    public static bool Handled { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/requirement_result_validation_handlers.cs#L133-L157' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_requirement_result_validation_empty_messages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For HTTP endpoints:

<!-- snippet: sample_requirement_result_http_validation -->
<a id='snippet-sample_requirement_result_http_validation'></a>
```cs
public record RequirementResultHttpMessage(int Number);

public static class RequirementResultHttpEndpoint
{
    public static RequirementResult Validate(RequirementResultHttpMessage message)
    {
        if (message.Number > 10)
        {
            return new RequirementResult(HandlerContinuation.Stop, ["Number must be 10 or less"]);
        }

        return new RequirementResult(HandlerContinuation.Continue, []);
    }

    [WolverinePost("/requirement-result/sync")]
    public static string Post(RequirementResultHttpMessage message) => "Ok";
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/RequirementResultValidationUsage.cs#L6-L25' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_requirement_result_http_validation' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Validation with HandlerContinuation

For more control, your `Validate` method can return a `HandlerContinuation` to explicitly signal whether processing should continue or stop:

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

### Validation with ProblemDetails

In HTTP endpoints (and message handlers with the Wolverine.Http package), you can return a `ProblemDetails` object for richer validation responses:

<!-- snippet: sample_problemdetailsusageendpoint -->
<a id='snippet-sample_problemdetailsusageendpoint'></a>
```cs
public class ProblemDetailsUsageEndpoint
{
    public ProblemDetails Validate(NumberMessage message)
    {
        // If the number is greater than 5, fail with a
        // validation message
        if (message.Number > 5)
            return new ProblemDetails
            {
                Detail = "Number is bigger than 5",
                Status = 400
            };

        // All good, keep on going!
        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/problems")]
    public static string Post(NumberMessage message)
    {
        return "Ok";
    }
}

public record NumberMessage(int Number);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/ProblemDetailsUsage.cs#L8-L35' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_problemdetailsusageendpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### FluentValidation Integration

For more complex validation scenarios, Wolverine integrates with [FluentValidation](/guide/handlers/fluent-validation). This allows you to use FluentValidation's full feature set including rule builders, conditional rules, and custom validators.

### Data Annotations Integration

Wolverine also supports [.NET Data Annotations](/guide/handlers/dataannotations-validation) for validation, allowing you to use standard `[Required]`, `[Range]`, and other validation attributes on your message types.

