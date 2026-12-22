# Ping/Pong Messaging

To show off some of the messaging, let's build [a very simple "Ping/Pong" example](https://github.com/JasperFx/CritterStackSamples/tree/main/PingPong)
that exchanges messages between two small .NET processes. It uses Wolverine's built in [TCP transport](/guide/messaging/transports/tcp), so
there's no message broker to install.

![Pinger and Ponger](/ping-pong.png)

## Setting Up the Projects

We need a small shared library for the messages, and two applications:

```bash
dotnet new classlib -o Messages
dotnet new worker -o Pinger
dotnet new worker -o Ponger

dotnet add Pinger reference Messages
dotnet add Pinger package WolverineFx
dotnet add Pinger package WolverineFx.RuntimeCompilation

dotnet add Ponger reference Messages
dotnet add Ponger package WolverineFx
dotnet add Ponger package WolverineFx.RuntimeCompilation
```

Delete the `Worker` class from *Ponger*, because it only responds to messages. The `Program.cs` file from the template still
mentions that class, but you'll replace the contents of that file [below](#building-ponger).

::: tip Why not a console application?
The `worker` template adds a `launchSettings.json` file that runs the application in the `Development` environment, where Wolverine
generates its handler code at runtime. The `console` template doesn't, so `dotnet run` would use `Production`. Since Wolverine 7.0,
that fails with a [`MissingPreBuiltTypesException`](/errors/missing-pre-built-types-exception) unless you
[generate the code ahead of time](/guide/codegen).
:::

The *Messages* library just holds the two messages we're going to exchange:

<!-- snippet: sample_pingpongmessages -->
<a id='snippet-sample_pingpongmessages'></a>
```cs
public record Ping(int Number);

public record Pong(int Number);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/PingPong/Messages.cs#L10-L14' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_pingpongmessages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Building Pinger

There are just three pieces of code in *Pinger*, starting with the bootstrapping in `Program.cs`:

<!-- snippet: sample_bootstrappingpinger -->
<a id='snippet-sample_bootstrappingpinger'></a>
```cs
var builder = Host.CreateApplicationBuilder(args);

builder.UseWolverine(opts =>
{
    // Listen for incoming messages at port 5580
    opts.ListenAtPort(5580);

    // Send all Ping messages to port 5581
    opts.PublishMessage<Ping>().ToPort(5581);
});

// Sends a new Ping once a second
builder.Services.AddHostedService<Worker>();

// JasperFx's command line: `dotnet run` to run it, `dotnet run -- describe` to see
// Wolverine's routing, handlers and listeners
return await builder.Build().RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/PingPong/PingerProgram.cs#L21-L39' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_bootstrappingpinger' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Next is the `Worker` class that publishes a new `Ping` message once a second:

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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/PingPong/Worker.cs#L8-L36' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_pingpong_worker' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And lastly, a message handler for the `Pong` messages coming back from *Ponger*:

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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/PingPong/PongHandler.cs#L8-L21' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_ponghandler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Building Ponger

*Ponger* only has to listen at the port where *Pinger* sends its messages:

<!-- snippet: sample_pongerbootstrapping -->
<a id='snippet-sample_pongerbootstrapping'></a>
```cs
var builder = Host.CreateApplicationBuilder(args);

builder.UseWolverine(opts =>
{
    // Listen for incoming messages at port 5581
    opts.ListenAtPort(5581);
});

return await builder.Build().RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/PingPong/PongerProgram.cs#L19-L29' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_pongerbootstrapping' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Its message handler turns right around and shoots a `Pong` back to the original sender:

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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/PingPong/PingHandler.cs#L8-L25' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_pinghandler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Notice that *Ponger* has no configuration for where to send a `Pong`. Every Wolverine message carries its sender's reply address, and
`Respond.ToSender()` uses it.

## Running It

Start *Ponger* first, then *Pinger* in a second terminal:

```bash
dotnet run --project Ponger
dotnet run --project Pinger
```

You should see output like this from *Pinger*:

```
info: Pinger.Worker[0]
      Sending Ping #1
info: Messages.Pong[0]
      Received Pong #1
info: Pinger.Worker[0]
      Sending Ping #2
info: Messages.Pong[0]
      Received Pong #2
```

and this from *Ponger*:

```
info: Messages.Ping[0]
      Got Ping #1
info: Messages.Ping[0]
      Got Ping #2
```

::: tip
Wolverine also logs each message that it handles successfully, but at the `Debug` level by default. See
[Instrumentation and Metrics](/guide/logging) to change that.
:::

To see how Wolverine is configured in either application, including its message routing and listeners, run
`dotnet run --project Pinger -- describe`.

## Switching to Rabbit MQ

The TCP transport is handy for development and testing, but it has no security features. For a real system you'll usually want a message broker. Add the
`WolverineFx.RabbitMQ` package to both applications, and replace the TCP configuration in *Pinger* with this:

<!-- snippet: sample_pinger_with_rabbitmq -->
<a id='snippet-sample_pinger_with_rabbitmq'></a>
```cs
// Connects to a broker at localhost by default,
// and creates any missing queues
opts.UseRabbitMq().AutoProvision();

opts.PublishMessage<Ping>().ToRabbitQueue("pings");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/PingPong/RabbitMqVersion.cs#L11-L17' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_pinger_with_rabbitmq' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

and in *Ponger* with this:

<!-- snippet: sample_ponger_with_rabbitmq -->
<a id='snippet-sample_ponger_with_rabbitmq'></a>
```cs
opts.UseRabbitMq().AutoProvision();

opts.ListenToRabbitQueue("pings");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/PingPong/RabbitMqVersion.cs#L22-L26' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_ponger_with_rabbitmq' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The messages, the handlers and the `Worker` class don't change at all. The `Pong` messages still find their way back too, because Wolverine
sets up a reply queue for each running application.

::: tip
You don't have to install Rabbit MQ by hand to try this. [The Critter Stack on .NET Aspire](https://jasperfx.net/tutorials/aspire/)
tutorial runs two Wolverine services and a Rabbit MQ container together from one Aspire AppHost.
:::

## Where to Go Next

* **Use another broker.** See [Rabbit MQ](/guide/messaging/transports/rabbitmq/), [Azure Service Bus](/guide/messaging/transports/azureservicebus/),
  [Amazon SQS](/guide/messaging/transports/sqs/) or [Kafka](/guide/messaging/transports/kafka).
* **Don't lose messages.** In this example, messages that haven't been delivered yet are only held in memory, and are lost if the process stops. See
  [Durable Messaging](/guide/durability/) for the transactional inbox and outbox.
* **Wait for the answer.** When the sender needs the response right away, use
  [request/reply](/guide/messaging/message-bus#request-reply) with `InvokeAsync<T>()`.
* **Handle failures.** See [Error Handling](/guide/handlers/error-handling) for retries and error queues.
