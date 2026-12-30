# Clustering with Wolverine on Kubernetes

Running Wolverine as a cluster is mostly about understanding three things: how nodes
find each other, how the leader hands out work that must run on exactly one node, and
what happens to that work when a pod goes away. Kubernetes makes the last one routine —
rolling deploys and scale-in events terminate pods all the time — so this tutorial
walks through a small deployment and what to tune so those events are boring.

If you haven't read the [Leader Election and Agents tutorial](./leader-election.md) yet,
start there; this page assumes that model and focuses on the Kubernetes side.

## What a Wolverine cluster is

In `DurabilityMode.Balanced` (the default), every instance registers itself as a node
in the message store, the nodes elect a leader, and the leader assigns *agents* — work
that must run on exactly one node, like the durability agent for each message store,
strictly-ordered listeners, and Marten projections — across the cluster. Ordinary
message handling is not assigned that way: competing-consumer listeners run on every
node that declares them, while exclusive listeners are agents and run on one node.

Two prerequisites follow from that model, and both matter in Kubernetes:

1. **Message persistence.** Nodes register in the message store (`wolverine_nodes`), so
   a clustered deployment needs a real store (PostgreSQL, SQL Server, Marten, …), not
   in-memory persistence.
2. **A way for nodes to talk to each other.** The leader tells the other nodes which
   agents to start and stop. If you're on RabbitMQ, Azure Service Bus or Amazon SQS,
   use your broker for that with `EnableWolverineControlQueues()`.

Here are both of them, for PostgreSQL and RabbitMQ:

<!-- snippet: sample_kubernetes_cluster_nodes -->
<a id='snippet-sample_kubernetes_cluster_nodes'></a>
```cs
var builder = WebApplication.CreateBuilder(args);

var postgres = builder.Configuration.GetConnectionString("postgres")!;
var rabbit = builder.Configuration.GetConnectionString("rabbitmq")!;

builder.Host.UseWolverine(opts =>
{
    // The nodes find each other through the message store
    opts.PersistMessagesWithPostgresql(postgres, "wolverine");

    // And they talk to each other through queues on the broker you already have
    opts.UseRabbitMq(new Uri(rabbit))
        .AutoProvision()
        .EnableWolverineControlQueues();
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ClusteringOnKubernetes.cs#L20-L38' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_kubernetes_cluster_nodes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`EnableWolverineControlQueues()` gives every node a small queue of its own on the broker, and
Wolverine removes it again when the node stops. If you leave that call out, or your broker isn't one of those
three, the nodes talk through a table in the message store. That works without any setup, but a
node only looks at that table once a second at best, and it's meant for a low number of messages. If you use
[actors](/guide/durability/actors#use-your-brokers-control-queues) and ask them questions from other
nodes, you really want the broker.

Don't use `opts.UseTcpForControlEndpoint()` on Kubernetes. It only listens on `localhost`, so
two pods can't reach each other through it. It's for running several nodes on one machine.

Each node heartbeats into the message store every `HealthCheckPollingTime` (10 seconds
by default). If a node's last heartbeat is older than `StaleNodeTimeout` (1 minute by
default), peers stop routing work to it, and after two consecutive stale checks it is
ejected: its stranded inbox/outbox envelopes are released for recovery and its agents
are reassigned. Keep those numbers in mind — they are the timings that decide how fast
the cluster reacts when a pod dies without warning.

One mode to avoid here: `Solo` runs every agent on a single node with no election. It
is for development and tests. Never run it with more than one replica.

## A minimal deployment

Three replicas is a good starting point: hand-over (below) needs somewhere for agents
to move to, and a rolling deploy can then replace one pod at a time without dropping
below two serving nodes. Treat that as guidance, not a requirement — two replicas
works, it just leaves less headroom during deploys.

```yaml
apiVersion: apps/v1
kind: Deployment
metadata:
  name: orders
spec:
  replicas: 3
  strategy:
    type: RollingUpdate
    rollingUpdate:
      maxUnavailable: 1
      maxSurge: 1
  selector:
    matchLabels:
      app: orders
  template:
    metadata:
      labels:
        app: orders
    spec:
      # Longer than HostOptions.ShutdownTimeout — see "Rolling deploys" below.
      terminationGracePeriodSeconds: 100
      containers:
        - name: orders
          image: your-registry/orders:latest
          ports:
            - containerPort: 8080
          env:
            - name: ASPNETCORE_URLS
              value: http://+:8080
            # Connection strings / broker settings via your usual secret mechanism.
          livenessProbe:
            httpGet:
              path: /health/live
              port: 8080
          readinessProbe:
            httpGet:
              path: /health/ready
              port: 8080
          resources:
            requests:
              cpu: "250m"
              memory: "256Mi"
```

When the pods start with a broker control queue, each one connects to the broker and
creates that queue first, then registers in `wolverine_nodes`, then starts its
listeners — in that order, so the leader's agent-start commands aren't dropped.
Database control queues need no such step because their table already exists. If all replicas start at once (a fresh deploy),
the first leader waits for peers to register before assigning a large agent set, so
you don't need to stagger pod starts yourself.

## Probes: liveness is not readiness

The [`WolverineFx.HealthChecks`](/guide/health-checks) package gives you checks for the bus, listeners, and
transports. The pattern that works well in Kubernetes is:

- **Bus check on both liveness and readiness** — if the bus itself is down, the pod
  should restart.
- **Listener checks on readiness only** — a disconnected or reconnecting listener
  should take the pod out of rotation, not kill it; brokers come back.
- **Transport checks on readiness only**, for the same reason: they tell you whether
  the connection to the broker is up.
- If you use actors or global partitioning, you can add `AddWolverineGlobalPartitions()` to
  the readiness checks. It keeps a new cluster out of rotation until every slot has an owner.
  Never put it on liveness: it's Unhealthy while a slot moves, and
  a liveness failure restarts the pod, which moves more slots.

<!-- snippet: sample_kubernetes_health_checks -->
<a id='snippet-sample_kubernetes_health_checks'></a>
```cs
builder.Services.AddHealthChecks()
    .AddWolverine(tags: ["live", "ready"])
    .AddWolverineListeners(tags: ["ready"])
    .AddWolverineTransports(tags: ["ready"]);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ClusteringOnKubernetes.cs#L40-L47' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_kubernetes_health_checks' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And the two endpoints that the probes in the manifest call:

<!-- snippet: sample_kubernetes_health_check_endpoints -->
<a id='snippet-sample_kubernetes_health_check_endpoints'></a>
```cs
app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("live")
});

app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready")
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ClusteringOnKubernetes.cs#L64-L76' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_kubernetes_health_check_endpoints' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Note: if you use the Aspire `WolverineFx.ServiceDefaults` package you'll see `/health`
and `/alive` instead — that's ServiceDefaults naming. In plain Kubernetes, the
`/health/live` + `/health/ready` pair above is the pattern.

## Rolling deploys

With the strategy above, a rolling deploy replaces pods while keeping at most one
unavailable. What happens to a terminating pod's agents depends on one setting.

**Default behaviour:** the stopping node stops its listeners, drains in-flight
messages, stops its agents at the end of shutdown, and the leader reassigns them once
the node is gone. Every agent on that node pauses for the gap. For many applications
that's acceptable — persisted messages wait in the store and are recovered — but
ordered listeners and projections stall on every deploy.

**With hand-over** <Badge type="tip" text="7.5" />: opt in with

<!-- snippet: sample_kubernetes_hand_over -->
<a id='snippet-sample_kubernetes_hand_over'></a>
```cs
// Give the node 90 seconds to stop. The hand-over may use two thirds of that
builder.Services.Configure<HostOptions>(x => x.ShutdownTimeout = 90.Seconds());

builder.Services.ConfigureWolverine(opts =>
{
    // Off by default: move this node's agents to the other nodes before it stops
    opts.Durability.HandOverAgentsOnShutdown = true;
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ClusteringOnKubernetes.cs#L49-L60' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_kubernetes_hand_over' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

On the stop signal the node marks itself leaving (the leader places nothing new on
it), gives up leadership if it held it, and its agents move to other nodes
group-by-group while the rest keep running. In an orderly hand-over, two copies of a
shard are not run at once, so a moving group pauses for stop + control message +
start. Only the
leaving node needs the setting; other 7.5 nodes cooperate. If there's nowhere for
agents to go — last node, or no node can run them — shutdown doesn't wait.

### The timeout math

Three timers stack up, and they must be ordered correctly:

1. `NodeHandOverTimeout` — how long hand-over may take. Defaults to two-thirds of
   `HostOptions.ShutdownTimeout` (20 seconds at the .NET default of 30).
2. `HostOptions.ShutdownTimeout` — the host's total shutdown budget. Raise it if your
   agents need longer to move; the 90 seconds above are a reasonable starting point.
3. `terminationGracePeriodSeconds` — Kubernetes' budget before SIGKILL. Must be
   **longer** than `ShutdownTimeout`, or the pod is killed mid-hand-over. The manifest
   above gives the 90 seconds of the host a 100-second grace period.

If a leaving node does get SIGKILLed, peers notice quickly: a leaving node heartbeats
several times as often as usual, and if it goes silent it's counted gone after
`LeavingNodeStaleTimeout` (20 seconds by default) and ejected after the usual stale
checks, with its envelopes released and agents reassigned.

### Pod disruption budget

A PodDisruptionBudget keeps voluntary disruptions (node drains, cluster upgrades)
from terminating too many replicas at once:

```yaml
apiVersion: policy/v1
kind: PodDisruptionBudget
metadata:
  name: orders
spec:
  maxUnavailable: 1
  selector:
    matchLabels:
      app: orders
```

With three healthy replicas and `maxUnavailable: 1`, a voluntary drain is held to
one unavailable pod at a time, so hand-over normally has somewhere to move agents.
A PDB does not constrain a Deployment's own rolling update; the strategy above does.

### Emptying a node before shutdown

If you want the node emptied while it still serves HTTP — for example, to drain it
before a deploy reaches it — `LeaveClusterAsync()` does the same leave on demand,
with or without the hand-over opt-in:

<!-- snippet: sample_kubernetes_leave_the_cluster -->
<a id='snippet-sample_kubernetes_leave_the_cluster'></a>
```cs
app.MapPost("/internal/leave", (IWolverineRuntime runtime, CancellationToken cancellation)
    => runtime.Agents.LeaveClusterAsync(cancellation));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ClusteringOnKubernetes.cs#L78-L83' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_kubernetes_leave_the_cluster' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wire it to a `preStop` hook if you prefer the leave to start before SIGTERM; the
hook's time counts towards `terminationGracePeriodSeconds`, and the endpoint should
not be exposed outside the pod. There is no way back: a node that has left takes
agents again only after a restart, which in Kubernetes means a new pod — usually
exactly what you want.

## Scaling up and down

**Scale up** is the easy direction. New pods register and heartbeat, and the leader
can redistribute agents onto them. Competing-consumer handling capacity grows once
the new pods are ready and listening.

More pods don't make everything faster, though. An agent runs on exactly one node, so a
projection shard, a strictly ordered listener or a single [actor](/guide/durability/actors)
is as fast as one node can run it, however many pods you have. What you gain is that each pod has
fewer of them to run, and that stops once there are as many pods as
agents, or as actor slots. If one projection is the slow part, look at
[splitting it into shards](https://martendb.io/events/projections/shards). If one actor is, split that
actor, or make its handler faster.

**Scale down** is a rolling deploy in miniature: terminating pods follow the same
leaving path above. With hand-over enabled, agents move before the pod exits; without
it, they pause and are reassigned. Either way, don't scale below two replicas if you
want hand-over to have a destination.

**Ungraceful death** (node failure, OOMKill, `kubectl delete pod --grace-period=0`)
skips all of that. The cluster falls back on heartbeats: routing to the dead node
stops after `StaleNodeTimeout` (1 minute), ejection and agent reassignment follow
after two stale checks, and stranded envelopes are released for recovery. Persisted work is not
lost, but agents on that node pause until ejection and reassignment — a little over
a minute with the defaults, plus the leader's next evaluation.

More replicas don't make that pause any shorter. Each pod then has fewer agents, so fewer of
them pause when it dies, but those wait just as long. The length comes from the timeouts, and
be careful with those: a node that is merely paused (GC, CPU starvation) looks identical to a
dead one, and ejecting live nodes causes duplicate agent starts. What helps is to have fewer
ungraceful deaths. Give the pods enough memory that they aren't OOMKilled, and let every
planned stop be an orderly one, with hand-over and a long enough grace period.

## Gotchas

- **Duplicate processing windows.** An orderly hand-over does not run two copies of a
  shard at once, but a node that is paused long enough to be ejected can come back
  still holding work its peers recovered. Durable inbox/outbox delivery is therefore
  at-least-once in that window, and a pod terminated mid-handler may have its message
  redelivered depending on the transport and inbox configuration. Handlers still need
  to be idempotent where the transaction does not already fence the duplicate;
  clustering doesn't change that.
- **Blue/green deploys.** `NodeRole.Warmup` nodes never lead and never handle
  application messages; they exist to warm new-release projections before cutover. See
  the node-roles guide if you're doing blue/green with Marten.
- **All pods starting at once** is handled (the first leader waits for peers), but a
  cold start against an empty message store still takes a few heartbeat cycles before
  agents settle. Don't judge a fresh deployment in its first minute.
- **Don't tune stale timeouts down** to make failover feel faster without thinking
  about paused nodes. The defaults include hysteresis for a reason.

## What this tutorial doesn't cover

Dynamic scaling signals — scaling on queue depth, projection lag, or unplaced agents,
for example via KEDA — and projection rollouts during a deploy are outside this
tutorial's scope. If you need scaling today, scale on CPU/memory like any other
workload and watch agent placement in `wolverine_node_assignments`.