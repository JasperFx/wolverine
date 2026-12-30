# ASP.NET Core Health Checks

The `WolverineFx.HealthChecks` package adds Wolverine-aware
[`IHealthCheck`](https://learn.microsoft.com/aspnet/core/host-and-deploy/health-checks)
implementations so you can plug Wolverine straight into the standard
ASP.NET Core health-check pipeline. Four checks ship in the box:

| Check | What it covers |
| --- | --- |
| `WolverineBusHealthCheck` | The Wolverine runtime itself -- has it started? Is it cancelling? |
| `WolverineListenerHealthCheck` | Listening agents -- are they accepting, too busy, latched, paused, or stopped? |
| `WolverineTransportsHealthCheck` | Broker connections of every transport that reports its health (RabbitMQ, Kafka, Azure Service Bus...) |
| `WolverineGlobalPartitionHealthCheck` <Badge type="tip" text="7.5" /> | Opt in. Does every slot of a global partitioned topology, actors' slots included, have an owner in the cluster? |

## Install

```bash
dotnet add package WolverineFx.HealthChecks
```

## Register

The checks are registered through the conventional `IHealthChecksBuilder`
extension shape, just like any other ASP.NET Core health check:

```csharp
using Wolverine.HealthChecks;

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseWolverine();

builder.Services.AddHealthChecks()
    .AddWolverine()           // bus check, name: "wolverine"
    .AddWolverineListeners()  // listener check, name: "wolverine-listeners"
    .AddWolverineTransports(); // broker connections, name: "wolverine-transports"

var app = builder.Build();

app.MapHealthChecks("/health");

app.Run();
```

## Kubernetes liveness vs. readiness

Health checks accept the standard `tags` parameter, which means you can split
Kubernetes liveness and readiness probes the same way you would with any other
ASP.NET Core check. A typical pattern: the bus check feeds both probes, the
listener check feeds only readiness.

```csharp
builder.Services.AddHealthChecks()
    .AddWolverine(tags: new[] { "live", "ready" })
    .AddWolverineListeners(tags: new[] { "ready" })

    // Only with a global partitioned topology or sharded actors (7.5): ready once every slot has an owner
    .AddWolverineGlobalPartitions(tags: new[] { "ready" });

app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("live")
});

app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready")
});
```

Keep [`AddWolverineGlobalPartitions()`](#global-partition-slots) <Badge type="tip" text="7.5" /> off the liveness probe.
It reports `Unhealthy` for a few seconds whenever a slot moves to another node, and a liveness probe that fails
restarts the pod, which moves more slots.

<!-- Jeremy to review -->
::: warning
Keep `AddWolverineListeners()` off the liveness probe too. A durable listener stops receiving while the inbox database is
unavailable, so a long database outage makes this check `Unhealthy` once no listener is receiving anything. Restarting the
application doesn't bring the database back. On a readiness probe the check does what you want: the node counts as ready
again when its listeners are.
:::

## Listener status mapping

The listener check walks `IWolverineRuntime.Endpoints.ActiveListeners()` and
maps the per-listener status to the overall health-check status:

| Listener mix | Reported status |
| --- | --- |
| All `Accepting` | `Healthy` |
| Any `TooBusy` or `GloballyLatched` | `Degraded` |
| Any `Paused` <Badge type="tip" text="7.5" /> | `Degraded` |
| All `Stopped`, or since 7.5 all `Stopped` or `Paused` | `Unhealthy` (uses the registered failure status) |
| No listeners match the configured filter | `Healthy` (with a note) |
| Any listener, not stopped, that is not consuming <Badge type="tip" text="7.3" /> | `Degraded` |

A listener's `ListeningStatus` is Wolverine's own orchestration state, and reads `Accepting` for a listener whose broker
channel was closed, whose queue, subscription or stream is missing, or whose credentials were refused. Since 7.3 the
listener check also reads each listener's connection state and receive loop status, and reports `Degraded` when a
listener that is not stopped is `Disconnected` or `Reconnecting`, or its receive loop is `Faulted`, `EntityMissing` or
`NotAuthorized`. That is how a reply queue or stream the broker refused shows up. The `unreachable` entry in
`HealthCheckResult.Data` names each such listener and why, and says when it is a reply or system endpoint.

Per-listener status counts and a URI-keyed map are surfaced through
`HealthCheckResult.Data` so dashboards (CritterWatch, Grafana, etc.) can render
detail without needing a second probe.

### Refused permissions <Badge type="tip" text="7.3" />

A polling listener whose credentials lack a permission (an IAM or queue policy refusal in Amazon SQS, a Redis ACL
`NOPERM`, a missing grant in the PostgreSQL or SQL Server queue transports, an Azure Service Bus identity without
Listen rights) cannot succeed until someone grants it. Before 7.3 such a listener logged an error and retried once a
second for the life of the process. It now reports its receive loop as `NotAuthorized`, which the listener check above
reports as `Degraded`, and waits 5 seconds before the next attempt, doubling up to 2 minutes, the same curve Kafka uses
to rebuild a consumer after an authorization failure. It logs an error on the first refusal and a warning on every
tenth after it, and goes back to normal as soon as a receive succeeds.

## Transport connections <Badge type="tip" text="7.0" />

`AddWolverineTransports()` registers one check, named `wolverine-transports`, over every transport that reports its
broker connection (RabbitMQ, Kafka, Azure Service Bus, Azure Event Hubs, Amazon SQS, NATS, Redis, Pulsar, MQTT...). The worst
transport wins:

| Transport mix | Reported status |
| --- | --- |
| All `Healthy`, or no transport reports its health | `Healthy` |
| Any `Degraded` | `Degraded` |
| Any `Unhealthy`, or a transport check throws | `Unhealthy` (uses the registered failure status) |
| The Wolverine runtime hasn't started yet | `Unhealthy` (uses the registered failure status) |

The Amazon SQS check <Badge type="tip" text="7.2" /> calls `sqs:GetQueueAttributes` on one of the transport's own queues,
preferring a queue the application listens to, so an IAM role scoped to the application's queues is enough. It falls
back to the account-wide `sqs:ListQueues` only when the transport knows no queues. Before 7.2 it always called
`ListQueues`, so a role without that permission reported a working transport as `Unhealthy`.

Most transports check only their connection. Since 7.3 <Badge type="tip" text="7.3" />, a transport that reads
`Healthy` is reported `Degraded` when one of its own listeners is not consuming, by the same rule as the listener check
above, so a refused or missing reply queue shows up here too. GCP Pub/Sub reports its health since 7.3 as well.

Each transport's status is in `HealthCheckResult.Data`, keyed by `{protocol}:{transport name}`. Since it fails
before startup, put it on a readiness probe, not a liveness probe:

```csharp
builder.Services.AddHealthChecks()
    .AddWolverineTransports(tags: new[] { "ready" });
```

The [`WolverineFx.ServiceDefaults`](/guide/aspire#wolverinefx-servicedefaults) package registers all three Wolverine
checks, tagged for Aspire's `/health` and `/alive` endpoints.

## Global partition slots <Badge type="tip" text="7.5" />

A [global partitioned topology](/guide/messaging/partitioning#global-partitioning), and so a sharded
[actor](/guide/durability/actors) topology, spreads its slots over the nodes of the cluster. Under
`DurabilityMode.Balanced` the leader assigns each slot to a node, and until it has, that slot has no listener on any
node. The listener check only sees listeners that exist, so it says `Healthy` while a message for one of that slot's
groups or actors waits for the assignment. On a fresh cluster that is several seconds after the first node starts.

`AddWolverineGlobalPartitions()` registers a check, named `wolverine-global-partitions`, that waits for every slot to
have an owner somewhere in the cluster. It is not registered by default. Put it on a readiness probe, so a load balancer
or Aspire's `WithHttpHealthCheck("/health")` holds traffic back until an actor can answer:

```csharp
builder.Services.AddHealthChecks()
    .AddWolverine(tags: new[] { "live", "ready" })
    .AddWolverineListeners(tags: new[] { "ready" })
    .AddWolverineGlobalPartitions(tags: new[] { "ready" });
```

| Slot ownership | Reported status |
| --- | --- |
| Every slot has an owner | `Healthy` |
| The application has no global partitioned topology | `Healthy` (with a note) |
| Any slot has no owner yet | `Unhealthy` (uses the registered failure status) |
| The Wolverine runtime hasn't started yet, or the node assignments can't be read | `Unhealthy` (uses the registered failure status) |

Under `Balanced`, a slot has an owner when this node runs it, or when the persisted agent assignments of a live node
include it, so each run of the check reads the node assignments from the message store. Under `DurabilityMode.Solo` the
one node owns every slot as soon as it has started. `HealthCheckResult.Data` has the slot count, the slots with no
owner (`unowned`) and the node number that owns each of the others (`owners`).

A slot can lose its owner later too, while the leader moves it after a node leaves or crashes, so the check can go back
to `Unhealthy` for a few seconds then. That is what a readiness probe should see.

## Filtering listeners

`AddWolverineListeners` accepts an optional `filter` predicate so you can scope
the check by listener name, URI scheme, or any property exposed by
`IListeningAgent`. This is useful when you only care about a subset of
transports for a given probe -- for example, requiring the inbound RabbitMQ
listeners to be up for readiness while ignoring local in-memory queues:

```csharp
builder.Services.AddHealthChecks()
    .AddWolverineListeners(
        name: "wolverine-rabbitmq-listeners",
        filter: agent => agent.Uri.Scheme == "rabbitmq",
        tags: new[] { "ready" });
```

If you want a missing scope to fail (rather than report healthy with a note),
register a separate check per scope and let the absence of any matching
listener bubble up as an explicit failure on that probe.
