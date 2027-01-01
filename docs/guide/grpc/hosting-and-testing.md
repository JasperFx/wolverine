# Hosting and Testing

Wolverine's gRPC services run on ASP.NET Core's own gRPC stack, so you host them like any other gRPC service on .NET.
This page covers the settings that are easy to miss, because nothing complains until a real call arrives, and shows how
to test a service and its callers.

## HTTP/2 without TLS

gRPC needs HTTP/2. With TLS there's nothing to set, because the client and Kestrel agree on HTTP/2 while they connect.
Without TLS they can't, and a port with Kestrel's default protocols only serves HTTP/1.1. **Every gRPC call to it fails**
with `Internal`, and the detail contains `HTTP_1_1_REQUIRED`. You run into this between containers on a private network,
or behind a proxy that ends TLS.

Set the port for gRPC to `Http2`, for instance in `appsettings.json`:

```json
{
  "Kestrel": {
    "Endpoints": {
      "Http": { "Url": "http://*:8080" },
      "Grpc": { "Url": "http://*:8081", "Protocols": "Http2" }
    }
  }
}
```

Or in code:

```csharp
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.ListenAnyIP(8080);
    kestrel.ListenAnyIP(8081, listen => listen.Protocols = HttpProtocols.Http2);
});
```

A port that's set to `Http2` doesn't answer HTTP/1.1, so without TLS your health checks and HTTP endpoints need a port of
their own, as above.

## Deadlines

A gRPC call has no deadline unless you give it one. A call to a server that never answers then waits until something
cancels it, so set a deadline on every call:

```csharp
public static async Task Handle(ConfirmOrder command, IPingService ping, Greeter.GreeterClient greeter, CancellationToken ct)
{
    // Code-first
    var options = new CallOptions(deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);
    await ping.Ping(new PingRequest { Message = command.OrderId }, new CallContext(options));

    // Proto-first
    await greeter.SayHelloAsync(new HelloRequest { Name = command.OrderId },
        deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);
}
```

When the deadline passes, a [typed client](./client) throws a `TimeoutException`, and the `CancellationToken` of the
handler on the server is cancelled. A call that the server makes in turn doesn't inherit the deadline, so pass the
handler's token to it, or give it a deadline of its own.

A deadline that passed doesn't tell you whether the work was done. Only retry what's safe to repeat. An
[idempotency key](./deduplication) can make a call safe, if the RPC has `[Deduplicated]` and every try sends the same key.

In a message handler, an [error policy](/guide/handlers/error-handling) can do the retry. It runs the whole handler again, so
the rest of the handler has to be safe to repeat too. The policy has to name both ways a call goes unanswered, because the
typed client only translates the first:

```csharp
builder.Host.UseWolverine(opts =>
{
    // No answer in time, or no server to connect to
    opts.OnException<TimeoutException>()
        .Or<RpcException>(e => e.StatusCode == StatusCode.Unavailable)
        .ScheduleRetry(5.Seconds(), 30.Seconds());
});
```

`ScheduleRetry` is for messages that come in through a queue. A handler that you call with `InvokeAsync()` ignores it, so use
`RetryWithCooldown()` there.

## When a server hangs

A typed client sends its calls over one HTTP/2 connection and keeps it open. When the server at the other end hangs but its
process stays up, the client doesn't notice. Every call runs into its deadline, and the next one can go to the same server, even
when a TCP load balancer has a healthy server behind the same address. How long that lasts depends on the client:

- A **proto-first** client opens a new connection every two minutes, so it gets away from the hung server by itself
- A **code-first** client has no such limit. .NET drops its connection after a minute without calls, so while calls or
  retries keep coming, it stays with the hung server

These are the defaults of .NET's gRPC and HTTP clients, and Wolverine doesn't change them.

HTTP/2 pings let the client notice sooner. They're off by default, and you turn them on where you register the client:

```csharp
static SocketsHttpHandler withPings() => new()
{
    KeepAlivePingDelay = TimeSpan.FromSeconds(30),
    KeepAlivePingTimeout = TimeSpan.FromSeconds(10),

    // A new connection every two minutes. A proto-first client has this by default, but not with a handler of its own
    PooledConnectionLifetime = TimeSpan.FromMinutes(2),

    // On in the handler that this one replaces
    EnableMultipleHttp2Connections = true
};

// Code-first
builder.Services
    .AddWolverineGrpcClient<IPingService>(o => o.Address = new Uri("https://ponger.example"))
    .ConfigureChannel(channel => channel.HttpHandler = withPings());

// Proto-first
builder.Services
    .AddWolverineGrpcClient<Greeter.GreeterClient>(o => o.Address = new Uri("https://greeter.example"))
    .HttpClientBuilder!
    .ConfigurePrimaryHttpMessageHandler(withPings);
```

When a ping goes unanswered, the client drops the connection and the next call opens a new one. A call that was still
waiting on the old connection fails with `Internal` rather than `Unavailable`, so the error policy above doesn't
retry it.

**Pings only catch a process that has stopped answering altogether.** A server whose handlers are stuck still answers
pings, so its callers keep running into their deadlines until `PooledConnectionLifetime` gives them a new connection.

A stream that stays open needs pings at both ends. See
[A server stream that stays open](./streaming#a-server-stream-that-stays-open).

## Testing a service

[Alba](https://jasperfx.github.io/alba) and `WebApplicationFactory` start the service in memory, without a port. Give the
channel the test server's handler, and call the service like any client would:

```csharp
await using var host = await AlbaHost.For<Program>();

using var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
{
    HttpHandler = host.Server.CreateHandler()
});

// Code-first
var ping = channel.CreateGrpcService<IPingService>();

// Proto-first
var greeter = new Greeter.GreeterClient(channel);
```

### Two services in one test

To test a service together with the one it calls, start both and point the caller's typed clients at the other test server.
Register each client again with only the handler, and the address and everything else that the application sets stay as they
are:

```csharp
await using var ponger = await AlbaHost.For<Ponger.Program>();

await using var pinger = await AlbaHost.For<Pinger.Program>(x => x.ConfigureServices(services =>
{
    // Code-first
    services.AddWolverineGrpcClient<IPingService>()
        .ConfigureChannel(channel => channel.HttpHandler = ponger.Server.CreateHandler());

    // Proto-first
    services.AddWolverineGrpcClient<Greeter.GreeterClient>()
        .HttpClientBuilder!
        .ConfigurePrimaryHttpMessageHandler(() => ponger.Server.CreateHandler());
}));
```

**Don't use `ConfigureChannel` for a proto-first client here.** The call would reach the test server, but without the HTTP
handlers that the application adds to the client, such as one for authentication or retries.

With top-level statements, both applications have a `Program` class without a namespace, and a test can't tell them apart.
Give each a type of its own to pass to `AlbaHost.For<T>()`. Any public class in the application's project will do.

### What a test in memory doesn't show

The test server has no connection, so what depends on one is different:

| | In memory | On a real port |
|---|---|---|
| The gRPC port isn't set to HTTP/2 | the calls work | every call fails with `Internal` |
| A deadline passes | `Cancelled` or `Internal`, and it varies from call to call | `DeadlineExceeded` |
| The server is gone | `Internal`, or `Unknown` when the host is stopped but not disposed | `Unavailable` |
| The caller's trace id | [doesn't reach the server](./handlers#registering-opentelemetry) | reaches the server |

A test of a retry rule or of your Kestrel settings therefore needs a real port.

### Testing on a real port

From version 10 of `Microsoft.AspNetCore.Mvc.Testing`, `WebApplicationFactory` can start the service on Kestrel. This starts
one that has the two endpoints from [the top of this page](#http-2-without-tls) in its `appsettings.json`, on ports the test
picks:

```csharp
// From JasperFx.CommandLine. Needed when Program.cs ends with RunJasperFxCommands()
JasperFxEnvironment.AutoStartHost = true;

await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(x =>
{
    x.UseSetting("Kestrel:Endpoints:Http:Url", "http://127.0.0.1:5080");
    x.UseSetting("Kestrel:Endpoints:Grpc:Url", "http://127.0.0.1:5081");
});

factory.UseKestrel();
factory.StartServer();

using var channel = GrpcChannel.ForAddress("http://127.0.0.1:5081");
```

Leave the protocol out of the test. If the test sets it, it still passes when the service's own settings are wrong.

Endpoints that the service sets in code with `ConfigureKestrel()` keep their own ports. The settings above would only add
ports without HTTP/2, so leave them out and call the service on its own port.
