# Getting Started

Also see the full [Quickstart sample](https://github.com/JasperFx/CritterStackSamples/tree/main/Quickstart) on GitHub, which has
the code on this page as a runnable application with its tests.

::: tip Wolverine plays best with transparent IoC registrations
Wolverine generates handler adapter code at startup by reading your IoC registrations. Stick to concrete-type
registrations (`AddSingleton<UserRepository>()`, `AddScoped<TInterface, TImpl>()`) and constructor injection
into your handlers and you'll never need to think about Wolverine's code generation -- it just works.
If you have a service registered with an opaque lambda factory (`AddScoped<T>(sp => ...)`) that handlers
need to consume, see [Code Generation → Service Location](/guide/codegen.html#wolverine-code-generation-and-ioc)
for the opt-in mechanism. As of 6.0, opaque registrations that handlers need will surface as a clear
startup error rather than a silent fallback.
:::

For a first application, build a very simple issue tracking system for
our own usage. If you're reading this web page, it's a pretty safe bet you spend quite a bit of time
working with an issue tracking system. :)

Let's start a new web api project for this new system with:

```bash
dotnet new webapi
```
Next, let's add Wolverine, and Wolverine's own HTTP endpoints, to our project with:

```bash
dotnet add package WolverineFx
dotnet add package WolverineFx.Http
```

`dotnet new webapi` writes a `Properties/launchSettings.json` that runs the application in the `Development`
environment, where Wolverine compiles its generated code at runtime. A plain `dotnet run` with no launch settings, or
`dotnet MyApp.dll`, runs in `Production`, and since 7.0 Wolverine expects pre-generated code there and fails at startup
with a `MissingPreBuiltTypesException` without it. To compile at runtime in `Production` too, add this line:

```cs
builder.Services.CritterStackDefaults(x => x.Production.GeneratedCodeMode = TypeLoadMode.Dynamic);
```

Setting `Dynamic` needs the `WolverineFx.RuntimeCompilation` package referenced, because that's where the runtime
compiler lives:

```bash
dotnet add package WolverineFx.RuntimeCompilation
```

See [CritterStackDefaults](https://shared-libs.jasperfx.net/configuration/critter-stack-defaults) and
[Static mode](https://shared-libs.jasperfx.net/codegen/cli#static) in the JasperFx documentation for more on the
per-environment profiles and pre-generated code.

See [deploying 7.0 to production](/guide/migration#deploying-7-0-to-production) for pre-generating the code instead.

To start off, we're just going to build two API endpoints that accepts
a POST from the client that:

1. Creates a new `Issue`, stores it, and triggers an email to internal personnel.
2. Assigns an `Issue` to an existing `User` and triggers an email to that user letting them know there's more work on their plate

The two *commands* for the POST endpoints are below:

<!-- snippet: sample_quickstart_commands_createissue -->
<a id='snippet-sample_quickstart_commands_createissue'></a>
```cs
public record CreateIssue(Guid OriginatorId, string Title, string Description);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/Quickstart/CreateIssue.cs#L10-L13' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_quickstart_commands_createissue' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_quickstart_commands_assignissue -->
<a id='snippet-sample_quickstart_commands_assignissue'></a>
```cs
public record AssignIssue(Guid IssueId, Guid AssigneeId);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/Quickstart/AssignIssue.cs#L10-L13' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_quickstart_commands_assignissue' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Let's jump right into the `Program.cs` file of our new web service:

<!-- snippet: sample_quickstart_program -->
<a id='snippet-sample_quickstart_program'></a>
```cs
var builder = WebApplication.CreateBuilder(args);

// The almost inevitable inclusion of OpenApi:)
builder.Services.AddOpenApi();

// For now, this is enough to integrate Wolverine into
// your application, but there'll be *many* more
// options later of course :-)
builder.Host.UseWolverine();

// Wolverine.Http, Wolverine's own way of writing HTTP endpoints
builder.Services.AddWolverineHttp();

// Some in memory services for our application, the
// only thing that matters for now is that these are
// systems built by the application's IoC container
builder.Services.AddSingleton<UserRepository>();
builder.Services.AddSingleton<IssueRepository>();
builder.Services.AddSingleton<EmailGateway>();

var app = builder.Build();

// An endpoint to create a new issue. The request body goes
// straight to the CreateIssue message handler
app.MapPostToWolverine<CreateIssue>("/issues/create");

// An endpoint to assign an issue to an existing user, the same way
app.MapPostToWolverine<AssignIssue>("/issues/assign");

// Every [WolverineGet] (or [WolverinePost]...) method in the application
app.MapWolverineEndpoints();

app.MapOpenApi();

// Opt into using JasperFx for command line parsing
// to unlock built in diagnostics and utility tools within
// your Wolverine application
return await app.RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/Quickstart/Program.cs#L20-L60' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_quickstart_program' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
`IMessageBus` is the entrypoint into all message invocation, publishing, or scheduling. Pretty much everything at runtime will start with this service. Wolverine
registers `IMessageBus` as a scoped service inside your application's DI container as part of the `UseWolverine()` mechanism.
:::

Alright, let's talk about what we wrote up above:

1. We integrated Wolverine into the new system through the call to `IHostBuilder.UseWolverine()`, and added
   [Wolverine.Http](/guide/http/) with `AddWolverineHttp()`
2. We registered the `UserRepository`, `IssueRepository` and `EmailGateway` services
3. We created a couple of POST endpoints with `MapPostToWolverine<T>()`

See also: [Wolverine as Command Bus](/guide/messaging/transports/local.html)

The two POST endpoints [send the request body straight to Wolverine](/guide/http/mediator) as a message, the same as
calling `IMessageBus.InvokeAsync()` yourself. Wolverine will direct the command to the correct handler and invoke that
handler inline. In a simplistic form, here is the entire handler file for the `CreateIssue`
command:

<!-- snippet: sample_quickstart_createissuehandler -->
<a id='snippet-sample_quickstart_createissuehandler'></a>
```cs
public static class CreateIssueHandler
{
    // The IssueCreated event message being returned will be
    // published as a new "cascaded" message by Wolverine after
    // the original message and any related middleware has
    // succeeded
    public static IssueCreated Handle(CreateIssue command, IssueRepository repository)
    {
        var issue = new Issue
        {
            Title = command.Title,
            Description = command.Description,
            IsOpen = true,
            Opened = DateTimeOffset.Now,
            OriginatorId = command.OriginatorId
        };

        repository.Store(issue);

        return new IssueCreated(issue.Id);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/Quickstart/CreateIssue.cs#L17-L41' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_quickstart_createissuehandler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Hopefully that code is simple enough, but let's talk what you do not see in this code or
the initial `Program` code up above.

Wolverine uses a [naming convention](/guide/handlers/#rules-for-message-handlers) to automatically discover message handler actions in your
application assembly, so at no point did we have to explicitly register the `CreateIssueHandler` in any way. Wolverine does not require the use of marker interfaces
or attributes to discover handlers.

::: info
These conventions are just some of the ways Wolverine keeps out of the way of your application code whilst
enabling developers to write more concise, decoupled code.
:::

As mentioned earlier, we want our API to create an email whenever a new issue is created. In
this case we're opting to have that email generation and email sending happen in a second
message handler that will run after the initial command. You might also notice that the `CreateIssueHandler.Handle()` method returns an `IssueCreated` event.
When Wolverine sees that a handler creates what we call a [cascading message](/guide/handlers/cascading), Wolverine will
publish the `IssueCreated` event to an in memory
queue after the initial message handler succeeds. The advantage of doing this is allowing the
slower email generation and sending process to happen in background processes instead of holding up
the initial web service call.

The `IssueCreated` event message will be handled by this code:

<!-- snippet: sample_quickstart_issuecreatedhandler -->
<a id='snippet-sample_quickstart_issuecreatedhandler'></a>
```cs
public static class IssueCreatedHandler
{
    public static async Task Handle(IssueCreated created, IssueRepository repository, EmailGateway email)
    {
        var issue = repository.Get(created.Id);
        var message = await BuildEmailMessage(issue);
        await email.SendAsync(message);
    }

    // Wolverine only treats public methods named Handle (or Consume...)
    // as message handlers, so this little helper is left alone
    internal static Task<EmailMessage> BuildEmailMessage(Issue issue)
    {
        // Build up a templated email message, with
        // some sort of async method to look up additional
        // data just so we can show off an async
        // Wolverine Handler
        return Task.FromResult(new EmailMessage("triage@example.com", $"New issue: {issue.Title}", issue.Description));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/Quickstart/CreateIssue.cs#L43-L65' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_quickstart_issuecreatedhandler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Now, you'll notice that Wolverine is happy to allow you to use static methods as
handler actions. And also notice that the `Handle()` method takes in arguments
for `IssueRepository` and `EmailGateway`. Wolverine always assumes that the first argument of a handler
method is the message type, but other arguments are inferred to be services from the
system's underlying IoC container. By supporting [method injection](https://www.tatvasoft.com/outsourcing/2023/11/dependency-injection-in-csharp.html#Method) like this, Wolverine
is able to cut down on even more of the typical cruft code forced upon you by other .NET tools.

*You might be saying that this sounds like the behavior of the conventional method injection
behavior of Minimal API (since .NET 6), and it is. But we'd like to point out that Wolverine had this
years before the ASP.NET team got around to it. :-)*

This page introduced the basic usage of Wolverine, how to wire Wolverine
into .NET applications, and some rudimentary `Handler` usage. Of course, this all was
local with in memory usage and Wolverine can do so much more. Dive deeper and 
learn more about its other [Handlers and Messages](/guide/handlers/) capabilities.
