# Ping/Pong Messaging with TCP

To show off some of the messaging, let's just build [a very simple "Ping/Pong" example](https://github.com/JasperFx/CritterStackSamples/tree/main/PingPong) that will exchange messages between two small .NET processes.

![Pinger and Ponger](/ping-pong.png)

First off, I'm going to build out a very small shared library just to hold the messages we're going to exchange:

<!-- snippet: sample_pingpongmessages -->
<a id='snippet-sample_pingpongmessages'></a>
```cs
public record Ping(int Number);

public record Pong(int Number);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PingPong/Messages.cs#L10-L14' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_pingpongmessages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And next, I'll start a small *Pinger* service with the `dotnet new worker` template. There's just three pieces of code, starting with the boostrapping code:

<!-- snippet: sample_bootstrappingpinger -->
<a id='snippet-sample_bootstrappingpinger'></a>
```cs
var builder = Host.CreateApplicationBuilder(args);

builder.UseWolverine(opts =>
{
    // Normally inferred. Said out loud here because the tests run the Pinger and
    // the Ponger in one process, and the inferred assembly is shared process-wide
    opts.ApplicationAssembly = typeof(Program).Assembly;

    // Using Wolverine's built in TCP transport

    // listen to incoming messages at port 5580
    opts.ListenAtPort(5580);

    // route all Ping messages to port 5581
    opts.PublishMessage<Ping>().ToPort(5581);
});

// Sends a new Ping once a second
builder.Services.AddHostedService<Worker>();

// JasperFx's command line: `dotnet run` to run it, `dotnet run -- describe` to see
// Wolverine's routing, handlers and listeners
return await builder.Build().RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PingPong/PingerProgram.cs#L21-L45' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_bootstrappingpinger' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

and the `Worker` class that's just going to publish a new `Ping` message once a second:

<!-- snippet: sample_pingpong_worker -->
<a id='snippet-sample_pingpong_worker'></a>
```cs
using Messages;
using Wolverine;

namespace Pinger;

public class Worker(IServiceScopeFactory scopes, ILogger<Worker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // IMessageBus is a scoped service, so a long running service like
        // this one makes a scope of its own to get one
        await using var scope = scopes.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var pingNumber = 0;

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            pingNumber++;
            logger.LogInformation("Sending Ping #{Number}", pingNumber);

            // Routed to the Ponger by the PublishMessage<Ping>() rule in Program.cs
            await bus.PublishAsync(new Ping(pingNumber));
        }
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PingPong/Worker.cs#L8-L36' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_pingpong_worker' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

and lastly a message handler for any `Pong` messages coming back from the `Ponger` we'll build next:

<!-- snippet: sample_ponghandler -->
<a id='snippet-sample_ponghandler'></a>
```cs
using Messages;

namespace Pinger;

public static class PongHandler
{
    // Wolverine passes in an ILogger for the message type being handled
    public static void Handle(Pong pong, ILogger logger)
    {
        logger.LogInformation("Received Pong #{Number}", pong.Number);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PingPong/PongHandler.cs#L8-L21' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_ponghandler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Okay then, next let's move on to building the `Ponger` application. This time I'll use `dotnet new console` to start the new
project, then add references to our *Messages* library and Wolverine itself. For the bootstrapping, add this code:

<!-- snippet: sample_pongerbootstrapping -->
<a id='snippet-sample_pongerbootstrapping'></a>
```cs
var builder = Host.CreateApplicationBuilder(args);

builder.UseWolverine(opts =>
{
    // Normally inferred. Said out loud here because the tests run the Pinger and
    // the Ponger in one process, and the inferred assembly is shared process-wide
    opts.ApplicationAssembly = typeof(Program).Assembly;

    // Using Wolverine's built in TCP transport
    opts.ListenAtPort(5581);
});

return await builder.Build().RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PingPong/PongerProgram.cs#L19-L33' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_pongerbootstrapping' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And a message handler for the `Ping` messages that will turn right around and shoot a `Pong` response right back
to the original sender:

<!-- snippet: sample_pinghandler -->
<a id='snippet-sample_pinghandler'></a>
```cs
using Messages;
using Wolverine;

namespace Ponger;

public static class PingHandler
{
    // A pure function: it takes the Ping and says what should happen next. Respond.ToSender()
    // sends the Pong back to whichever application sent the Ping, because Wolverine puts the
    // sender's reply address on every message it sends
    public static RespondToSender Handle(Ping ping, ILogger logger)
    {
        logger.LogInformation("Got Ping #{Number}", ping.Number);
        return Respond.ToSender(new Pong(ping.Number));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PingPong/PingHandler.cs#L8-L25' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_pinghandler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If I start up first the *Ponger* service, then the *Pinger* service, I'll see console output like this from *Pinger*:

```
info: Pinger.Worker[0]
      Sending Ping #11
info: Pinger.PongHandler[0]
      Received Pong #1
info: Wolverine.Runtime.WolverineRuntime[104]
      Successfully processed message Pong#01817277-f692-42d5-a3e4-35d9b7d119fb from tcp://localhost:5581/
info: Pinger.PongHandler[0]
      Received Pong #2
info: Wolverine.Runtime.WolverineRuntime[104]
      Successfully processed message Pong#01817277-f699-4340-a59d-9616aee61cb8 from tcp://localhost:5581/
info: Pinger.PongHandler[0]
      Received Pong #3
info: Wolverine.Runtime.WolverineRuntime[104]
      Successfully processed message Pong#01817277-f699-48ea-988b-9e835bc53020 from tcp://localhost:5581/
info: Pinger.PongHandler[0]
```

and output like this in the *Ponger* process:

```
info: Ponger.PingHandler[0]
      Got Ping #1
info: Wolverine.Runtime.WolverineRuntime[104]
      Successfully processed message Ping#01817277-d673-4357-84e3-834c36f3446c from tcp://localhost:5580/
info: Ponger.PingHandler[0]
      Got Ping #2
info: Wolverine.Runtime.WolverineRuntime[104]
      Successfully processed message Ping#01817277-da61-4c9d-b381-6cda92038d41 from tcp://localhost:5580/
info: Ponger.PingHandler[0]
      Got Ping #3
```


