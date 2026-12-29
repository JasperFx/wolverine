# Using Rabbit MQ

::: tip
Wolverine uses the [Rabbit MQ .NET Client](https://www.rabbitmq.com/dotnet.html) to connect to Rabbit MQ.
:::

## Installing

All the code samples in this section are from the [Ping/Pong with Rabbit MQ sample project](https://github.com/JasperFx/CritterStackSamples/tree/main/PingPongWithRabbitMq).

To use [RabbitMQ](http://www.rabbitmq.com/) as a transport with Wolverine, first install the `WolverineFX.RabbitMQ` library via nuget to your project. Behind the scenes, this package uses the [RabbitMQ C# Client](https://www.rabbitmq.com/dotnet.html) to both send and receive messages from RabbitMQ.

<!-- snippet: sample_bootstrapping_rabbitmq -->
<a id='snippet-sample_bootstrapping_rabbitmq'></a>
```cs
builder.UseWolverine(opts =>
{
    // Normally inferred. Said out loud here because the tests run the Pinger and
    // the Ponger in one process, and the inferred assembly is shared process-wide
    opts.ApplicationAssembly = typeof(Program).Assembly;

    // Listen for messages coming into the "ping-pong-pongs" queue
    opts.ListenToRabbitQueue("ping-pong-pongs");

    // Publish messages to the "ping-pong-pings" exchange
    opts.PublishMessage<PingMessage>().ToRabbitExchange("ping-pong-pings");

    // Configure Rabbit MQ connection to the connection string
    // named "rabbitmq" from IConfiguration. This is *a* way to use
    // Wolverine + Rabbit MQ using Aspire
    opts.UseRabbitMqUsingNamedConnection("rabbitmq")
        // Directs Wolverine to build any declared queues, exchanges, or
        // bindings with the Rabbit MQ broker as needed
        .AutoProvision();

    // Adds an IHostedService that sets up *all* known JasperFx resources
    // at application startup, including Wolverine and Marten resources.
    // This does not require AutoProvision().
    opts.Services.AddResourceSetupOnStartup();
});

// This will send ping messages on a continuous loop
builder.Services.AddHostedService<PingerService>();

return await builder.Build().RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PingPongWithRabbitMq/PingerProgram.cs#L23-L54' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_bootstrapping_rabbitmq' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See the [Rabbit MQ .NET Client documentation](https://www.rabbitmq.com/dotnet-api-guide.html#connecting) for more information about configuring the `ConnectionFactory` to connect to Rabbit MQ.


## Managing Rabbit MQ Connections

In its default setup, the Rabbit MQ transport in Wolverine will open two connections, one for listening and another for sending
messages. All Rabbit MQ endpoints will share these two connections. If you need to conserve Rabbit MQ connections
and have a process that is only sending or only receiving messages through Rabbit MQ, you can opt to turn off one or the 
other connections that might not be used at runtime.

To only listen to Rabbit MQ messages, but never send them:

<!-- snippet: sample_only_use_listener_connection_with_rabbitmq -->
<a id='snippet-sample_only_use_listener_connection_with_rabbitmq'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // *A* way to configure Rabbit MQ using their Uri schema
        // documented here: https://www.rabbitmq.com/uri-spec.html
        opts.UseRabbitMq(new Uri("amqp://localhost"))

            // Turn on listener connection only in case if you only need to listen for messages
            // The sender connection won't be activated in this case
            .UseListenerConnectionOnly();

        // Set up a listener for a queue, but also
        // fine-tune the queue characteristics if Wolverine
        // will be governing the queue setup
        opts.ListenToRabbitQueue("incoming2", q =>
        {
            q.PurgeOnStartup = true;
            q.TimeToLive(5.Minutes());
        });
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L98-L120' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_only_use_listener_connection_with_rabbitmq' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To only send Rabbit MQ messages, but never receive them:

<!-- snippet: sample_only_use_sending_connection_with_rabbitmq -->
<a id='snippet-sample_only_use_sending_connection_with_rabbitmq'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // *A* way to configure Rabbit MQ using their Uri schema
        // documented here: https://www.rabbitmq.com/uri-spec.html
        opts.UseRabbitMq(new Uri("amqp://localhost"))

            // Turn on sender connection only in case if you only need to send messages
            // The listener connection won't be created in this case
            .UseSenderConnectionOnly();

        // Set up a listener for a queue, but also
        // fine-tune the queue characteristics if Wolverine
        // will be governing the queue setup
        opts.ListenToRabbitQueue("incoming2", q =>
        {
            q.PurgeOnStartup = true;
            q.TimeToLive(5.Minutes());
        });
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L125-L147' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_only_use_sending_connection_with_rabbitmq' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Connecting to a RabbitMQ cluster

If you run RabbitMQ in a high-availability cluster, declare each node via
`AddClusterNode`. Wolverine forwards the list to the RabbitMQ.NET client,
which selects a node and transparently fails over to another if the
chosen node becomes unreachable.

<!-- snippet: sample_rabbit_mq_cluster_nodes -->
<a id='snippet-sample_rabbit_mq_cluster_nodes'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Configure the shared connection settings (credentials, TLS, etc.)
        // first via UseRabbitMq, then declare each cluster node. The
        // RabbitMQ.NET client picks one node and handles failover
        // between them on connection loss.
        opts.UseRabbitMq(f =>
            {
                f.UserName = "guest";
                f.Password = "guest";
                f.Ssl.Enabled = true;
                f.Ssl.ServerName = "rabbit-cluster";
            })
            .AddClusterNode("rabbit-1.local")
            .AddClusterNode("rabbit-2.local")
            .AddClusterNode("rabbit-3.local");
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L210-L229' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rabbit_mq_cluster_nodes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`AddClusterNode(host, port)` copies the TLS settings configured on the
`ConnectionFactory` onto the new endpoint, so a homogeneous cluster only
needs `Ssl` configured once. To override per node -- for example, with
distinct certificates -- pass an
[`AmqpTcpEndpoint`](https://www.rabbitmq.com/client-libraries/dotnet-api-guide#endpoints)
directly:

```csharp
opts.UseRabbitMq(f => { f.UserName = "guest"; f.Password = "guest"; })
    .AddClusterNode(new AmqpTcpEndpoint("rabbit-1.local", 5671, new SslOption
    {
        Enabled = true,
        ServerName = "rabbit-1.local",
        CertPath = "/etc/wolverine/rabbit-1.pem"
    }));
```

Multi-tenant configurations that share a cluster (i.e. tenants separated
by virtual host via `AddTenant(tenantId, virtualHostName)`) inherit the
parent transport's cluster nodes automatically. Tenants configured via
`AddTenant(tenantId, Uri)` or `AddTenant(tenantId, Action<ConnectionFactory>)`
do **not** inherit the cluster -- those overloads are intended for tenants
on separate brokers and bring their own connection settings. Put differently:
virtual-host tenants share the same broker and therefore the same cluster
topology; URI- and Action-based tenants are explicitly pointed at a
different broker, so inheriting cluster nodes from the parent would be
wrong.

## Rotating Credentials: OAuth2 and IAM Tokens <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->

Some brokers authenticate with short-lived tokens instead of a fixed password: RabbitMQ with its OAuth 2.0
plugin, or Amazon MQ for RabbitMQ with an OAuth 2.0 identity provider. The token is passed as the password,
and once it expires the broker stops accepting work on the connection that authenticated with it. A
connection doesn't log in again by itself, so the client has to send a new token over the open connection
before the old one runs out. In the RabbitMQ .NET client that's `IConnection.UpdateSecretAsync()`.

Wolverine keeps two long-lived connections per broker, one for listening and one for sending, and it
refreshes the secret on both for you. Give the transport a credentials provider whose credentials carry a
`ValidUntil`. Wolverine uses it for the first handshake, for every automatic recovery, and to refresh the
secret of each open connection before it expires. The simplest way is a callback that fetches a token:

<!-- snippet: sample_rabbit_mq_rotating_tokens_from_a_callback -->
<a id='snippet-sample_rabbit_mq_rotating_tokens_from_a_callback'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseRabbitMq(f =>
            {
                f.HostName = "b-1234abcd.mq.us-east-1.amazonaws.com";
                f.Port = 5671;
                f.Ssl.Enabled = true;
                f.Ssl.ServerName = "b-1234abcd.mq.us-east-1.amazonaws.com";
            })

            // Asked for credentials on every handshake, including the client's
            // automatic recovery, and by Wolverine before the current ones expire
            .UseCredentialsProvider("broker-token", async cancellation =>
            {
                // Fetch an access token from the identity provider the broker trusts
                var token = await tokens.GetAccessTokenAsync(cancellation);

                // With OAuth2, the token is the password. ValidUntil is how much longer
                // the token is valid; Wolverine refreshes it 80% of the way through
                return new Credentials("broker-token", "", token.AccessToken, token.ExpiresIn);
            });
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L152-L176' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rabbit_mq_rotating_tokens_from_a_callback' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`UseCredentialsProvider()` also takes any RabbitMQ.Client `ICredentialsProvider`, such as a token provider
from the identity platform you already use. Setting `ConnectionFactory.CredentialsProvider` yourself, in
`UseRabbitMq(factory => ...)` or `ConfigureConnection()`, works the same way.
`RefreshCredentials()` tunes the refresh or switches it off:

<!-- snippet: sample_rabbit_mq_rotating_tokens_from_a_credentials_provider -->
<a id='snippet-sample_rabbit_mq_rotating_tokens_from_a_credentials_provider'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseRabbitMq(new Uri("amqps://rabbit.internal"))

            // Any RabbitMQ.Client ICredentialsProvider whose credentials
            // carry a ValidUntil
            .UseCredentialsProvider(provider)

            // Optional. These are the defaults, except the refresh point
            .RefreshCredentials(refresh =>
            {
                // Refresh two thirds of the way through each token's lifetime
                refresh.RefreshAtFractionOfLifetime = 0.66;

                // Waits between attempts after a failed refresh. The last one
                // repeats for as long as the connection is open
                refresh.RetryDelays =
                [
                    1.Seconds(), 2.Seconds(), 5.Seconds(), 10.Seconds(), 30.Seconds()
                ];
            });
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L181-L205' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rabbit_mq_rotating_tokens_from_a_credentials_provider' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

How the refresh behaves:

* It only runs when the provider's credentials have a `ValidUntil`. A plain user name and password, or a
  provider whose credentials do not expire, start nothing, so existing applications are unaffected.
* `ValidUntil` is read as how much longer the credentials are valid from when the provider returns them.
  By default Wolverine refreshes 80% of the way through that lifetime. A one hour token is replaced after
  48 minutes, which leaves 12 minutes to retry a refresh that fails.
* A refresh asks the provider for credentials and passes the new secret to the broker. If the provider
  returns the token the connection already has, which a provider that caches its token until expiry does,
  Wolverine doesn't send it again. Re-sending a token doesn't extend its expiry, so Wolverine asks again
  after half the remaining time and passes the new token on as soon as the provider renews it.
* A failed refresh, whether the provider threw or the broker refused the update, is logged and retried on
  `RetryDelays`. Once those run out, Wolverine logs an error and keeps retrying at the last delay while the
  connection is open.
* If the connection closes, as a broker does when it refuses a token or the old token expires, Wolverine
  hands over to the normal connection recovery. The client's automatic recovery reconnects with fresh
  credentials from the same provider, Wolverine rebuilds its listeners and senders as after any recovery,
  and refreshing starts again on the recovered connection.
* `refresh.Enabled = false` in `RefreshCredentials()` turns the refresh off. `MinimumRefreshInterval`, one
  second by default, is the shortest wait between two refreshes, so credentials with a very short or an
  already passed expiry don't make Wolverine call the provider in a tight loop.
* Virtual host tenants share the parent's connection factory, so they use the same credentials provider.
  Every tenant refreshes its own connections with the parent's `RefreshCredentials()` settings. A tenant
  added with its own connection, `AddTenant(tenantId, uri)` or `AddTenant(tenantId, factory => ...)`, only
  refreshes when you set a `CredentialsProvider` on its factory in that callback. A broker added with
  `AddNamedRabbitMqBroker()` takes its own `UseCredentialsProvider()` and `RefreshCredentials()`.

::: tip
Most token providers cache a token and only fetch a new one when it is close to expiring. That works with
Wolverine's refresh as described above. Make sure the provider renews the token *before* it expires,
though. A provider that only renews after expiry leaves a short gap in which the connection's token is
no longer valid.
:::

## Aspire Integration

::: tip
See the full [Aspire + Wolverine RabbitMQ sample](https://github.com/JasperFx/CritterStackSamples/tree/main/AspireWithRabbitMq) for a working end-to-end example.
:::

The recommended way to integrate Wolverine with .NET Aspire for RabbitMQ is the `UseRabbitMqUsingNamedConnection()` overload.
Aspire injects the RabbitMQ connection string (a `amqp://...` URI) via the standard `ConnectionStrings__rabbitmq` environment variable when you use `.WithReference()` in the AppHost:

**AppHost:**
```csharp
// Aspire.Hosting.RabbitMQ NuGet package
var rabbitmq = builder.AddRabbitMQ("rabbitmq")
    .WithManagementPlugin();

builder.AddProject<Projects.MyWorker>("worker")
    .WithReference(rabbitmq)
    // WaitFor ensures RabbitMQ is healthy before your service starts.
    .WaitFor(rabbitmq);
```

**Service project:**
```csharp
// WolverineFx.RabbitMQ NuGet package — no Aspire.RabbitMQ.Client needed
builder.UseWolverine(opts =>
{
    opts.UseRabbitMqUsingNamedConnection("rabbitmq")
        // Lets Wolverine provision declared exchanges, queues, and bindings
        // on demand. WaitFor ensures the broker is healthy when needed.
        .AutoProvision();

    opts.ListenToRabbitQueue("my-queue");
    opts.PublishMessage<MyMessage>().ToRabbitExchange("my-exchange");
});
```

`UseRabbitMqUsingNamedConnection` reads from `IConfiguration.GetConnectionString("rabbitmq")`.
Aspire populates this automatically -- it handles both URI-format strings (e.g., `amqp://guest:guest@localhost:5672`)
and the key=value format. See [Aspire Integration](/guide/aspire) for how the named connection strings work across
every Wolverine transport and message store.

### Alternative: Using Aspire.RabbitMQ.Client

If you install the `Aspire.RabbitMQ.Client` NuGet package in your service project and call `AddRabbitMQClient("rabbitmq")`,
Aspire registers an `IConnectionFactory` in DI. Wolverine's no-argument `UseRabbitMq()` overload will automatically 
detect and use it:

```csharp
// In service project with Aspire.RabbitMQ.Client installed:
builder.AddRabbitMQClient("rabbitmq");

builder.UseWolverine(opts =>
{
    // Wolverine finds IConnectionFactory from DI automatically
    opts.UseRabbitMq()
        .AutoProvision();
});
```

### AutoProvision with Aspire

`AutoProvision()` works correctly with Aspire as long as you use `.WaitFor(rabbitmq)` in the AppHost. This tells Aspire not
to start your service until the RabbitMQ container health check passes, ensuring Wolverine can connect when it needs to
declare exchanges, queues, and bindings. To force setup of all known JasperFx resources before the application starts
processing, add `builder.Services.AddResourceSetupOnStartup()` to the service project instead of, or in addition to,
`AutoProvision()`.

## Enable Rabbit MQ for Wolverine Control Queues

If you are using Wolverine in a cluster of running nodes -- and it's more likely that you are than not if you have any
kind of non trivial load -- Wolverine needs to communicate between its running nodes for various reasons if you are using
any kind of message persistence. Normally that communication is done through little, specialized database queueing (crude polling),
but there's an option to use more efficient Rabbit MQ queues for that inter-node communication with an auto-delete Rabbit MQ
queue for each node with this option:

<!-- snippet: sample_using_rabbit_mq_control_queues -->
<a id='snippet-sample_using_rabbit_mq_control_queues'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // *A* way to configure Rabbit MQ using their Uri schema
        // documented here: https://www.rabbitmq.com/uri-spec.html
        opts.UseRabbitMq(new Uri("amqp://localhost"))

            // Use Rabbit MQ for inter-node communication
            .EnableWolverineControlQueues();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L81-L93' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_rabbit_mq_control_queues' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
Since 7.4.3 a node declares its control queue as it starts, before it registers itself in the cluster, with or without
`AutoProvision()`. Before that, the leader could send a newly started node a command before its control queue existed,
and Rabbit MQ dropped it. See [A Node Joining the Cluster](/guide/durability/leadership-and-troubleshooting#a-node-joining-the-cluster).
:::


## Disable Rabbit MQ Reply Queues

::: info
The response queues (and system queues) are now created as durable Rabbit MQ queues with a TTL expiration of 30 minutes
after there is no connection for these queues. 
:::

By default, Wolverine creates a queue in the Rabbit MQ broker for each individual node that is used by Wolverine
for request/reply invocations (`IMessageBus.InvokeAsync<T>()` when used remotely). Great, but if your process does not
have permissions with your Rabbit MQ broker to create queues, you may encounter errors. Not to worry, you can disable
that Wolverine system queue creation with:

<!-- snippet: sample_disable_rabbit_mq_system_queue -->
<a id='snippet-sample_disable_rabbit_mq_system_queue'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // *A* way to configure Rabbit MQ using their Uri schema
        // documented here: https://www.rabbitmq.com/uri-spec.html
        opts.UseRabbitMq(new Uri("amqp://localhost"))

            // Stop Wolverine from trying to create a reply queue
            // for this node if your process does not have permission to
            // do so against your Rabbit MQ broker
            .DisableSystemRequestReplyQueueDeclaration();

        // Set up a listener for a queue, but also
        // fine-tune the queue characteristics if Wolverine
        // will be governing the queue setup
        opts.ListenToRabbitQueue("incoming2", q =>
        {
            q.PurgeOnStartup = true;
            q.TimeToLive(5.Minutes());
        });
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L53-L76' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_disable_rabbit_mq_system_queue' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
Without the reply queue there is **no request/reply through Rabbit MQ**: `InvokeAsync<T>()` and `SendAndWaitAsync()`
against a Rabbit MQ endpoint need that per-node queue for the reply (or acknowledgement) to come back to. Since 7.3,
`InvokeAsync<T>()` throws right away when there is no reply queue, instead of waiting out its timeout.
:::

## Prefixing the System Queues <Badge type="tip" text="7.3" />

Wolverine declares its per-node reply queue, `wolverine.response.{guid}`, even with `AutoProvision()` off, because it is
an auto-delete queue that belongs to the node. A virtual host user whose `configure` permission only allows your
application's own names, like `^myapp\..*`, is refused that declaration with a `403 ACCESS_REFUSED`. Instead of turning
the reply queue off, you can name Wolverine's own queues under your prefix:

<!-- snippet: sample_rabbitmq_system_queue_prefix -->
<a id='snippet-sample_rabbitmq_system_queue_prefix'></a>
```cs
// The user's configure permission is "^myapp\..*", so Wolverine's own reply queue
// goes under the same prefix: myapp.wolverine.response.{guid}
rabbit.SystemQueuePrefix("myapp");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/refused_reply_queue_declaration_6802.cs#L160-L164' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rabbitmq_system_queue_prefix' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With `SystemQueuePrefix("myapp")`, the reply queue becomes `myapp.wolverine.response.{guid}`, and the control queues of
`EnableWolverineControlQueues()` become `myapp.wolverine.control.{node}`. Without it, the names are what they always were.

If the broker does refuse a queue that a listener declares, Wolverine retries on a back-off (immediately, then 1, 2, 5,
10, 20 and every 30 seconds) rather than re-opening the channel as fast as the broker closes it, logs the refusal with
what fixes it, and reports that listener as `Disconnected`, which the [Wolverine health checks](/guide/health-checks)
turn into a `Degraded` result. Other listeners on the same connection keep running, including after the connection
itself is lost and recovered.

## Configuring Channel Creation <Badge type="tip" text="5.10" />

You now have the ability to fine tune how the [Rabbit MQ channels](https://www.rabbitmq.com/docs/channels) are created by Wolverine through
this syntax:

<!-- snippet: sample_configuring_rabbit_mq_channel_creation -->
<a id='snippet-sample_configuring_rabbit_mq_channel_creation'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    opts
        .UseRabbitMq(builder.Configuration.GetConnectionString("rabbitmq")!)

        // Fine tune how the underlying Rabbit MQ channels from
        // this application will behave
        .ConfigureChannelCreation(o =>
        {
            o.PublisherConfirmationsEnabled = true;
            o.PublisherConfirmationTrackingEnabled = true;
            o.ConsumerDispatchConcurrency = 5;
        });
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/channel_configuration.cs#L13-L30' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_rabbit_mq_channel_creation' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Global Partitioning

RabbitMQ queues can be used as the external transport for [global partitioned messaging](/guide/messaging/partitioning#global-partitioning). This creates a set of sharded RabbitMQ queues with companion local queues for sequential processing across a multi-node cluster.

Use `UseShardedRabbitQueues()` within a `GlobalPartitioned()` configuration:

<!-- snippet: sample_global_partitioned_with_rabbit_mq -->
<a id='snippet-sample_global_partitioned_with_rabbit_mq'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseRabbitMq();

        // Do something to add Saga storage too!

        opts
            .MessagePartitioning

            // This tells Wolverine to "just" use implied
            // message grouping based on Saga identity among other things
            .UseInferredMessageGrouping()

            .GlobalPartitioned(topology =>
            {
                // Creates 5 sharded RabbitMQ queues named "sequenced1" through "sequenced5"
                // with matching companion local queues for sequential processing
                topology.UseShardedRabbitQueues("sequenced", 5);
                topology.MessagesImplementing<MySequencedCommand>();

            });
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L811-L837' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_global_partitioned_with_rabbit_mq' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This creates RabbitMQ queues named `sequenced1` through `sequenced5` with companion local queues `global-sequenced1` through `global-sequenced5`. Messages are routed to the correct shard based on their group id, and Wolverine handles the coordination between nodes automatically.

Both `PublishToShardedRabbitQueues()` and `UseShardedRabbitQueues()` have `...OnNamedBroker()` equivalents to shard across a [named broker](/guide/messaging/transports/rabbitmq/multiple-brokers) instead of the default one:

```csharp
topology.UseShardedRabbitQueuesOnNamedBroker(new BrokerName("internal"), "sequenced", 5);
```

The companion local queues are named after the base name only, not the broker, so give global partitioned topologies on
different brokers different base names.

### One Reader per Slot with a Single Active Consumer <Badge type="tip" text="7.5" /> {#single-active-consumer}

<!-- Jeremy to review -->
By default, the leader's assignment is the only thing that keeps a second node off a slot queue. A node that hangs
(a long garbage collection, a paused VM), or that gets cut off from the leader but not from the broker, never hears
that its slot moved. When it wakes up, it keeps reading that queue right next to the new owner, and for that window
you lose ordering within a group and one-at-a-time processing.

To have RabbitMQ itself hold that second node back, opt the slot queues into a
[single active consumer](https://www.rabbitmq.com/docs/consumers#single-active-consumer):

```cs
opts.MessagePartitioning.GlobalPartitioned(topology =>
{
    topology.UseShardedRabbitQueues("sequenced", 5, queues => queues.SingleActiveConsumer());
    topology.MessagesImplementing<MySequencedCommand>();
});
```

Wolverine then declares every slot queue with `x-single-active-consumer: true`. The broker delivers a queue's messages
to one consumer at a time, and any other consumer on that queue waits as a standby until the active one goes away.
The same option works on `PublishToShardedRabbitQueues()`.

It's off by default, and here's why. RabbitMQ won't add an argument to a queue that already exists, so you have to
plan the switch. The one exception is the slot queues of an [actor](/guide/durability/actors) topology, which have a
single active consumer by default since 7.5 <Badge type="tip" text="7.5" />, with `WithoutSingleActiveConsumer()` to opt
out; an actor slot queue that already exists without the argument is used as it is, with a warning. See
[A Single Active Consumer on RabbitMQ](/guide/durability/actors#a-single-active-consumer-on-rabbitmq) for that default
and its upgrade steps. <!-- Jeremy to review --> For everything else:

* **Set it on every node that uses the topology, including nodes that only publish to it.** Any node that declares
  the queues declares their arguments. If one node declares a queue without the argument and another with it, the
  node that comes second fails at startup.
* **An existing queue has to be recreated.** If a slot queue already exists without the argument, Wolverine fails at
  startup with an "inequivalent arg" error that names `x-single-active-consumer` and these steps. To migrate, stop
  every node that uses the topology, let the queues drain, delete them, then start the nodes with the option so
  Wolverine declares the queues again. A RabbitMQ policy can't set it for you, because a single active consumer is
  a queue argument, not a policy setting.
* **Wolverine has to declare the queues**, with `AutoProvision()` or `resources setup`. An externally owned queue is
  left exactly as it is.
* It works with classic and quorum queues. A stream picks its single active consumer differently, so Wolverine logs a
  warning and declares a stream without the argument.

## Broker health monitoring

The RabbitMQ transport implements [`IBrokerHealthProbe`](../broker-health-probes.md),
so monitoring layers (such as CritterWatch) can render a non-destructive,
point-in-time view of the broker connection -- including reconnect counts and
TLS certificate expiry. See [Broker Health Probes](../broker-health-probes.md)
for details on the contract and discovery pattern.

## Compatibility Note

::: info
Wolverine with the `WolverineFX.RabbitMQ` transport has also been verified to work against [LavinMQ](https://lavinmq.com/), a modern RabbitMQ-protocol compatible message broker, using the RabbitMQ transport with 100% protocol compatibility when configured through the standard RabbitMQ integration shown above.
:::

## URI reference

The `RabbitMqEndpointUri` helper class builds canonical endpoint URIs:

| URI form | Helper call |
|---|---|
| `rabbitmq://queue/{name}` | `RabbitMqEndpointUri.Queue("name")` |
| `rabbitmq://exchange/{name}` | `RabbitMqEndpointUri.Exchange("name")` |
| `rabbitmq://topic/{exchange}/{routingKey}` | `RabbitMqEndpointUri.Topic("ex", "key")` |
| `rabbitmq://exchange/{exchange}/routing/{routingKey}` | `RabbitMqEndpointUri.Routing("ex", "key")` |

```csharp
using Wolverine.RabbitMQ;

var uri = RabbitMqEndpointUri.Queue("orders");
// new Uri("rabbitmq://queue/orders")
```
