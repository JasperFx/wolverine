# Using Google Cloud Platform (GCP) Pub/Sub

::: tip
Wolverine.Pubsub is able to support inline, buffered, or durable endpoints.
:::

Wolverine supports [GCP Pub/Sub](https://cloud.google.com/pubsub) as a messaging transport through the WolverineFx.Pubsub package.

## Connecting to the Broker

After referencing the Nuget package, the next step to using GCP Pub/Sub within your Wolverine application is to connect to the service broker using the `UsePubsub()` extension method.

If you are running on Google Cloud or with Application Default Credentials (ADC), you just need to supply [your GCP project id](https://support.google.com/googleapi/answer/7014113):

<!-- snippet: sample_basic_setup_to_pubsub -->
<a id='snippet-sample_basic_setup_to_pubsub'></a>
```cs
var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UsePubsub("your-project-id")

            // Let Wolverine create missing topics and subscriptions as necessary
            .AutoProvision()

            // Optionally purge all subscriptions on application startup.
            // Warning though, this is potentially slow
            .AutoPurgeOnStartup();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/GCP/Wolverine.Pubsub.Tests/DocumentationSamples.cs#L18-L32' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_basic_setup_to_pubsub' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If you'd like to connect to a GCP Pub/Sub emulator running on your development box,
you set emulator detection throught this helper:

<!-- snippet: sample_connect_to_pubsub_emulator -->
<a id='snippet-sample_connect_to_pubsub_emulator'></a>
```cs
var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UsePubsub("your-project-id")

            // Tries to use GCP Pub/Sub emulator, as it defaults
            // to EmulatorDetection.EmulatorOrProduction. But you can
            // supply your own, like EmulatorDetection.EmulatorOnly
            .UseEmulatorDetection();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/GCP/Wolverine.Pubsub.Tests/DocumentationSamples.cs#L37-L49' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_connect_to_pubsub_emulator' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Authentication / Credentials

By default, Wolverine uses [Application Default Credentials](https://cloud.google.com/docs/authentication/application-default-credentials). If you need to supply a specific `GoogleCredential` -- for example when running on Azure with Workload Identity Federation -- use `UseCredential`:

```csharp
opts.UsePubsub("your-project-id")
    .UseCredential(
        GoogleCredential.FromFile("/path/to/wif-credential-config.json")
    );
```

The credential manages its own token refresh lifecycle, so no additional background task is required. For more control over the underlying GCP client builders, see [Customisation](/guide/messaging/transports/gcp-pubsub/customisation).

## Connecting with Aspire or a Named Connection String <Badge type="tip" text="6.52" />

Let's say you're developing locally under [.NET Aspire](/guide/aspire) against a Pub/Sub emulator, either the gcloud
emulator from Wolverine's own hosting integration ([see below](#running-the-pub-sub-emulator-from-an-aspire-apphost))
or the CommunityToolkit Floci GCP emulator. Your AppHost declares the emulator and references it from your Wolverine
service:

```csharp
// In the AppHost
var gcp = builder.AddFlociGcp("gcp");

builder.AddProject<Projects.MyService>("service")
    .WithReference(gcp)
    .WaitFor(gcp);
```

Aspire hands your service the emulator endpoint, something like `http://localhost:8085`, at `ConnectionStrings:gcp`,
and you tell Wolverine that name along with your project id:

<!-- snippet: sample_pubsub_using_named_connection -->
<a id='snippet-sample_pubsub_using_named_connection'></a>
```cs
// Points Wolverine at the Pub/Sub emulator whose endpoint (e.g. "http://localhost:8085")
// is the "gcp" connection string in IConfiguration
opts.UsePubsubUsingNamedConnection("wolverine", "gcp")
    .AutoProvision();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/GCP/Wolverine.Pubsub.Tests/named_connection_5126.cs#L163-L170' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_pubsub_using_named_connection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The value can be a URL (`http://host:port`, or `https://host:port` for TLS) or a bare `host:port` in the same format as
the `PUBSUB_EMULATOR_HOST` environment variable. Wolverine points all of its Pub/Sub clients at that endpoint. Don't
combine this with `UseEmulatorDetection()`.

You might be wondering why you still have to pass the project id yourself. That's because Wolverine bakes the project
id into every Pub/Sub endpoint's `Uri` (`pubsub://{projectId}/{topic}`) as the endpoints are configured, and that
happens before Wolverine can read `IConfiguration`.

There's a named broker version as well:

<!-- snippet: sample_pubsub_named_broker_using_named_connection -->
<a id='snippet-sample_pubsub_named_broker_using_named_connection'></a>
```cs
// A second, named Pub/Sub broker on another project, whose emulator endpoint is the
// "gcp2" connection string
opts.AddNamedPubsubBrokerUsingNamedConnection(new BrokerName("secondary"), "wolverine-named", "gcp2")
    .AutoProvision();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/GCP/Wolverine.Pubsub.Tests/named_connection_5126.cs#L172-L179' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_pubsub_named_broker_using_named_connection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
This is strictly for the Pub/Sub emulator. Production Google Cloud Pub/Sub doesn't have a connection string, so use
`UsePubsub(projectId)` there.
:::

### Running the Pub/Sub emulator from an Aspire AppHost <Badge type="tip" text="7.0" />

Wolverine has its own Aspire hosting integration for the gcloud Pub/Sub emulator in the
`WolverineFx.Aspire.Hosting.Pubsub` Nuget. Add that to your AppHost project (not to your service), and
`AddPubsubEmulator()` runs the emulator in a container:

<!-- snippet: sample_aspire_pubsub_apphost -->
<a id='snippet-sample_aspire_pubsub_apphost'></a>
```cs
var builder = DistributedApplication.CreateBuilder(args);

// The gcloud Pub/Sub emulator in a container, started for the "wolverine" project. The name
// "pubsub" becomes the connection string injected into every project that references it,
// ConnectionStrings__pubsub, and its value is the emulator's endpoint, {host}:{port}
var pubsub = builder.AddPubsubEmulator("pubsub", projectId: "wolverine");

builder.AddProject<Projects.AspireWithPubsub_Pinger>("pinger")
    // Also sets PUBSUB_EMULATOR_HOST and PUBSUB_PROJECT_ID for any Google client the
    // project builds itself
    .WithReference(pubsub)
    // The pinger does not start until the emulator answers
    .WaitFor(pubsub)
    // GET /health, mapped by MapCritterStackDefaultEndpoints() in the pinger
    .WithHttpHealthCheck("/health");

await builder.Build().RunAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/AspireWithPubsub/AppHostProgram.cs#L18-L36' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_aspire_pubsub_apphost' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Any project that references the emulator gets its endpoint, `{host}:{port}`, as the connection string with the
resource's name, and `WaitFor()` holds the project back until the emulator answers. In the service, pass the same
project id to the named connection:

<!-- snippet: sample_aspire_pubsub_service_setup -->
<a id='snippet-sample_aspire_pubsub_service_setup'></a>
```cs
var builder = WebApplication.CreateBuilder(args);

// WolverineFx.ServiceDefaults: OpenTelemetry for the whole Critter Stack, exported to the Aspire
// dashboard, and the default health checks. Then UseWolverine() with this configuration
builder.UseWolverineFromAspire(opts =>
{
    // Reads the "pubsub" connection string, which the AppHost's AddPubsubEmulator("pubsub") +
    // WithReference(pubsub) injected as the emulator's endpoint. The project id is the one the
    // AppHost started the emulator with.
    opts.UsePubsubUsingNamedConnection("wolverine", "pubsub")
        .AutoProvision();

    opts.PublishMessage<Ping>().ToPubsubTopic("pings");
    opts.ListenToPubsubTopic("pings");
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/AspireWithPubsub/PingerProgram.cs#L21-L37' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_aspire_pubsub_service_setup' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`UseWolverineFromAspire()` comes from [WolverineFx.ServiceDefaults](/guide/aspire#wolverinefx-servicedefaults): it's
`UseWolverine()` plus the Critter Stack's OpenTelemetry and health check defaults for an Aspire service.

`WithReference()` also sets `PUBSUB_EMULATOR_HOST` and `PUBSUB_PROJECT_ID` in the project, the same two variables
`gcloud beta emulators pubsub env-init` gives you, for any Google client your service builds for itself. The project
id is `wolverine` unless you pass another one to `AddPubsubEmulator()`, and the emulator runs on a random host port
unless you pass `port`. It's the same `gcr.io/google.com/cloudsdktool/google-cloud-cli:emulators` image Wolverine's own
tests use. There's a working sample in [AspireWithPubsub](https://github.com/JasperFx/CritterStackSamples/tree/main/AspireWithPubsub).

See [Aspire Integration](/guide/aspire) for the full picture.

## Multiple / Named Brokers

You can connect to more than one GCP Pub/Sub broker (typically a different GCP project) from a single Wolverine application by registering an additional, *named* broker alongside the default one. Endpoints are then pinned to the named broker with the `...OnNamedBroker` overloads:

<!-- snippet: sample_named_pubsub_broker -->
<a id='snippet-sample_named_pubsub_broker'></a>
```cs
var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // The default / shared Pub/Sub broker
        opts.UsePubsub("your-project-id").AutoProvision();

        // An additional, independent Pub/Sub broker pointed at a different GCP project.
        // The Wolverine Uri scheme for endpoints on this broker becomes the broker name
        // ("americas"), e.g. americas://americas-project-id/colors
        opts.AddNamedPubsubBroker(new BrokerName("americas"), "americas-project-id")
            .AutoProvision();

        // Pin specific endpoints to the named broker
        opts.PublishMessage<ColorMessage>()
            .ToPubsubTopicOnNamedBroker(new BrokerName("americas"), "colors");
        opts.ListenToPubsubTopicOnNamedBroker(new BrokerName("americas"), "colors");
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/GCP/Wolverine.Pubsub.Tests/DocumentationSamples.cs#L85-L104' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_named_pubsub_broker' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Note that the `Uri` scheme within Wolverine for any endpoint on a *named* GCP Pub/Sub broker is the broker name you supply, not `pubsub`. So in the example above you would see `Uri` values like `americas://americas-project-id/colors`.

Attaching to an existing, already-provisioned subscription (`ListenToPubsubSubscription`) also has a named-broker counterpart, `ListenToPubsubSubscriptionOnNamedBroker`:

<!-- snippet: sample_listen_to_pubsub_subscription_on_named_broker -->
<a id='snippet-sample_listen_to_pubsub_subscription_on_named_broker'></a>
```cs
var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.AddNamedPubsubBroker(new BrokerName("americas"), "americas-project-id");

        // Attach to an existing, already-provisioned subscription on the named broker.
        // No AutoProvision() needed if this app has no provisioning rights on that project.
        opts.ListenToPubsubSubscriptionOnNamedBroker(new BrokerName("americas"), "existing-subscription-name");
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/GCP/Wolverine.Pubsub.Tests/DocumentationSamples.cs#L109-L120' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_listen_to_pubsub_subscription_on_named_broker' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Multi-Tenancy with a Broker Per Tenant

Named brokers (above) are a *static* topology: you pin specific endpoints to a specific broker at configuration time. **Broker-per-tenant** is different -- it is *runtime* routing. You declare one shared topic topology, and each tenant is served by its **own dedicated GCP project**. Which project a message goes to (and which project an inbound message came from) is decided at runtime by the message's [tenant id](/guide/handlers/multi-tenancy), typically set through `DeliveryOptions.TenantId`.

Project-id-per-tenant is the natural isolation axis for Pub/Sub: the topic and subscription names embed the project id, so the *same* logical topic under a *different* project is already a physically distinct Pub/Sub resource -- "shared by name, isolated by project".

<!-- snippet: sample_pubsub_broker_per_tenant -->
<a id='snippet-sample_pubsub_broker_per_tenant'></a>
```cs
var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // The "default" / shared Pub/Sub connection on its own GCP project
        opts.UsePubsub("shared-project-id")
            .AutoProvision()

            // How should Wolverine route a message whose TenantId is unknown?
            // DeadLetterUnknownTenants (the 7.0 default) dead letters it;
            // FallbackToDefault (the 6.x default) uses the shared project;
            // TenantIdRequired throws; IgnoreUnknownTenants silently drops it.
            .TenantIdBehavior(TenantedIdBehavior.FallbackToDefault)

            // Each tenant is served by its OWN dedicated GCP project, but shares
            // the topic topology declared below. Project-id-per-tenant is the
            // natural isolation axis: the same logical topic under a different
            // project is a physically distinct Pub/Sub resource.
            .AddTenant("tenant1", "tenant1-project-id")

            // A tenant may also carry its own dedicated credentials by configuring
            // its client builders (seeded from the parent transport otherwise):
            .AddTenant("tenant2", "tenant2-project-id", tenant =>
            {
                tenant.ConfigurePublisherApiBuilder =
                    builder => { /* builder.GoogleCredential = ...; */ return ValueTask.CompletedTask; };
            });

        // One shared topology; messages are routed to the right project at runtime
        // by Envelope.TenantId (e.g. new DeliveryOptions { TenantId = "tenant1" }).
        opts.PublishMessage<ColorMessage>().ToPubsubTopic("colors");
        opts.ListenToPubsubTopic("colors");
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/GCP/Wolverine.Pubsub.Tests/DocumentationSamples.cs#L125-L159' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_pubsub_broker_per_tenant' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To route a specific message to a tenant's project, stamp the tenant id on the send:

```csharp
await bus.SendAsync(new ColorMessage("blue"), new DeliveryOptions { TenantId = "tenant1" });
```

Wolverine wraps the outbound endpoint in a `TenantedSender` that dispatches on `Envelope.TenantId`, and builds a compound listener that runs one listener per tenant project -- each inbound envelope is stamped with the tenant id of the project it was consumed from. When `AutoProvision()` is enabled, Wolverine provisions the shared topology (topics and subscriptions) on **every** tenant project, not just the default one.

Under `DeadLetterUnknownTenants`, the 7.0 default, a message for a tenant id that no registered tenant matches is moved to dead letter storage instead of being sent, and a message *received* with such a tenant id is dead lettered too, with an [`UnknownBrokerTenantException`](/errors/unknown-broker-tenant-exception). `FallbackToDefault`, which `RestoreV6Defaults()` brings back, behaves as 6.x did. See [Broker-per-tenant tenancy is strict in 7.0](/guide/migration#broker-per-tenant-tenancy-is-strict-in-7-0). <!-- Jeremy to review -->

::: tip The emulator caveat
The GCP Pub/Sub emulator ignores credentials and accepts arbitrary project ids with no auth, so per-tenant *projects* are trivially testable on a single emulator (just use distinct project id strings). Per-tenant *credentials*, however, cannot be exercised against the emulator -- test that path against real GCP.
:::

## Request/Reply

[Request/reply](https://www.enterpriseintegrationpatterns.com/patterns/messaging/RequestReply.html) mechanics (`IMessageBus.InvokeAsync<T>()`) are possible with the GCP Pub/Sub transport *if* Wolverine has the ability to auto-provision a specific response topic and subscription for each node. That topic and subscription would be named like `wlvrn.responses.[node id]` if you happen to notice that in your GCP Pub/Sub.

### Enable System Endpoints

If your application has permissions to create topics and subscriptions in GCP Pub/Sub, you can enable system endpoints and opt in to the request/reply mechanics mentioned above.

<!-- snippet: sample_enable_system_endpoints_in_pubsub -->
<a id='snippet-sample_enable_system_endpoints_in_pubsub'></a>
```cs
var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UsePubsub("your-project-id")
            .EnableSystemEndpoints();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/GCP/Wolverine.Pubsub.Tests/DocumentationSamples.cs#L54-L62' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_enable_system_endpoints_in_pubsub' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Keep Applications That Share a Project Apart <Badge type="tip" text="7.3" />

The response topic is named for the node, not for the application. In `Balanced` mode each application elects its own
node numbers, so node 1 of every application in a project uses the same `wlvrn.responses.1` topic **and** the same
subscription. The applications then compete for each other's replies, and a request whose reply was taken by the
other application times out. `Solo` nodes use their unique node id instead, so they are not affected.

`ScopeResponseTopicToApplication()` puts the service name in the topic, `wlvrn.responses.{service name}.{node}`, and
applies the [identifier prefix](#identifier-prefixing-for-shared-environments) to the topic as well as to its
subscription. It also turns the system endpoints on. It is opt-in because it renames the response topic; the old
`wlvrn.responses.{node}` topic and subscription are left behind for you to delete.

<!-- snippet: sample_pubsub_scope_response_topic_to_application -->
<a id='snippet-sample_pubsub_scope_response_topic_to_application'></a>
```cs
var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.ServiceName = "orders";

        opts.UsePubsub("your-project-id")
            // The response topic for node 1 becomes wlvrn.responses.orders.1 instead of
            // wlvrn.responses.1, so node 1 of another application in the same project never
            // shares it. This turns the system endpoints on too
            .ScopeResponseTopicToApplication();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/GCP/Wolverine.Pubsub.Tests/DocumentationSamples.cs#L67-L80' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_pubsub_scope_response_topic_to_application' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The service name is lower cased, and characters a Pub/Sub name cannot hold become `-`.

The response topic's name is settled the first time Wolverine builds it. When resource setup runs before the host starts
(`AddResourceSetupOnStartup()`, `resources setup`), the node keeps the topic that setup built, even if its node number
changes before start up. Before 7.4 the second pass built a new response topic endpoint, named after the new number.
<Badge type="tip" text="7.4" />

### Without a Response Topic <Badge type="tip" text="7.3" />

`Serverless` and `ServerlessWithOutbox` run no listeners, so they never build the response topic, even with
`EnableSystemEndpoints()`. Without a response topic, replies go to a listener marked `UseForReplies()`, or else to the
first Pub/Sub listener, which every node of the application shares. With no Pub/Sub listener at all, `InvokeAsync<T>()`
to a Pub/Sub topic throws at once, naming these options, instead of waiting out its timeout.

### Health Check <Badge type="tip" text="7.3" />

The Pub/Sub transport reports its health to `AddWolverineTransports()` like the other transports. It is `Unhealthy`
until the Pub/Sub API clients are built, and `Degraded` while a listener is retrying after a failure or once a listener
has given up after `MaxRetryCount` failures in a row and stopped receiving.

## Identifier Prefixing for Shared Environments

When sharing a single GCP project between multiple developers or development environments, you can use `PrefixIdentifiers()` to automatically prepend a prefix to every topic and subscription name created by Wolverine. This helps isolate the cloud resources for each developer or environment:

```csharp
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UsePubsub("your-project-id")
            .AutoProvision()

            // Prefix all topic and subscription names with "dev-john."
            .PrefixIdentifiers("dev-john");

        // A topic named "orders" becomes "dev-john.orders"
        opts.ListenToPubsubTopic("orders");
    }).StartAsync();
```

You can also use `PrefixIdentifiersWithMachineName()` as a convenience to use the current machine name as the prefix:

```csharp
opts.UsePubsub("your-project-id")
    .AutoProvision()
    .PrefixIdentifiersWithMachineName();
```

The default delimiter between the prefix and the original name is `.` for GCP Pub/Sub (e.g., `dev-john.orders`).

## Global Partitioning

GCP Pub/Sub topics can be used as the external transport for [global partitioned messaging](/guide/messaging/partitioning#global-partitioning). This creates a set of sharded Pub/Sub topics with companion local queues for sequential processing across a multi-node cluster.

Use `UseShardedPubsubTopics()` within a `GlobalPartitioned()` configuration:

```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UsePubsub("your-project-id").AutoProvision();

        opts.MessagePartitioning.ByMessage<IMyMessage>(x => x.GroupId);

        opts.MessagePartitioning.GlobalPartitioned(topology =>
        {
            // Creates 4 sharded Pub/Sub topics named "orders1" through "orders4"
            // with matching companion local queues for sequential processing
            topology.UseShardedPubsubTopics("orders", 4);
            topology.MessagesImplementing<IMyMessage>();
        });
    }).StartAsync();
```

This creates Pub/Sub topics named `orders1` through `orders4` with companion local queues `global-orders1` through `global-orders4`. Messages are routed to the correct shard based on their group id, and Wolverine handles the coordination between nodes automatically.

Both `PublishToShardedPubsubTopics()` and `UseShardedPubsubTopics()` have `...OnNamedBroker()` equivalents to shard across a [named broker](#multiple-named-brokers) instead of the default one:

```csharp
topology.UseShardedPubsubTopicsOnNamedBroker(new BrokerName("americas"), "orders", 4);
```

## URI reference

The `GcpPubsubEndpointUri` helper class builds canonical endpoint URIs:

| URI form | Helper call |
|---|---|
| `pubsub://{projectId}/{topicName}` | `GcpPubsubEndpointUri.Topic("projectId", "topicName")` |

```csharp
using Wolverine.Pubsub;

var uri = GcpPubsubEndpointUri.Topic("my-project", "orders");
```
