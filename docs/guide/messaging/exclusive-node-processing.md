# Exclusive Node Processing

Sometimes you need to ensure that only one node in your cluster processes messages from a specific queue or topic, but you still want to take advantage of parallel processing for better throughput. This is different from strict ordering, which processes messages one at a time.

[Yes, You Can Have Ordered Messaging in a Cluster](https://jasperfx.net/news/wolverine-ordered-messaging-across-the-cluster) compares this with Wolverine's other ordering options.

## When to Use Exclusive Node Processing

Use exclusive node processing when you need:

- **Singleton processing**: Background jobs or scheduled tasks that should only run on one node
- **Resource constraints**: Operations that access limited resources that can't be shared across nodes
- **Stateful processing**: When maintaining in-memory state that shouldn't be distributed
- **Ordered event streams**: Processing events in order while still maintaining throughput

## Basic Configuration

### Exclusive Node with Parallelism

Configure a listener to run exclusively on one node while processing multiple messages in parallel:

```cs
var builder = Host.CreateDefaultBuilder();
builder.UseWolverine(opts =>
{
    opts.ListenToRabbitQueue("important-jobs")
        .ExclusiveNodeWithParallelism(maxParallelism: 5);
});
```

This configuration ensures:
- Only one node in the cluster will process this queue
- Up to 5 messages can be processed in parallel on that node
- If the exclusive node fails, another node will take over

### Default Parallelism

If you don't specify the parallelism level, it defaults to 10:

```csharp
opts.ListenToRabbitQueue("background-tasks")
    .ExclusiveNodeWithParallelism(); // Defaults to 10 parallel messages
```

## Session-Based Ordering

For scenarios where you need to maintain ordering within specific groups (like Azure Service Bus sessions), use exclusive node with session ordering:

```cs
opts.ListenToAzureServiceBusQueue("ordered-events")
    .ExclusiveNodeWithSessionOrdering(maxParallelSessions: 5);
```

This ensures:
- Only one node processes the queue
- Multiple sessions can be processed in parallel (up to 5 in this example)
- Messages within each session are processed in order
- Different sessions can be processed concurrently

## Azure Service Bus Specific Configuration

Azure Service Bus has special support for exclusive node processing with sessions:

```cs
opts.ListenToAzureServiceBusQueue("user-events")
    .ExclusiveNodeWithSessions(maxParallelSessions: 8);
```

This is a convenience method that:
1. Enables session support with the specified parallelism
2. Configures exclusive node processing
3. Ensures proper session handling

For topic subscriptions without sessions:

```cs
opts.ListenToAzureServiceBusSubscription("notifications", "email-sender")
    .ExclusiveNodeWithParallelism(maxParallelism: 3);
```

## Combining with Other Options

Exclusive node processing can be combined with other listener configurations:

```cs
opts.ListenToRabbitQueue("critical-tasks")
    .ExclusiveNodeWithParallelism(maxParallelism: 5)
    .UseDurableInbox()              // Use durable inbox for reliability
    .TelemetryEnabled(true)         // Enable telemetry
    .Named("CriticalTaskProcessor"); // Give it a friendly name
```

## Comparison with Other Modes

| Mode | Nodes | Parallelism | Ordering | Use Case |
|------|-------|-------------|----------|----------|
| **Default (Competing Consumers)** | All nodes | Configurable | No guarantee | High throughput, load balancing |
| **Sequential** | Current node | 1 | Yes (local) | Local ordering, single thread |
| **ListenWithStrictOrdering** | One (exclusive) | 1 | Yes (global) | Global ordering, single thread |
| **ExclusiveNodeWithParallelism** | One (exclusive) | Configurable | No | Singleton with throughput |
| **ExclusiveNodeWithSessionOrdering** | One (exclusive) | Configurable | Yes (per session) | Singleton with session ordering |

## Implementation Notes

### Leader Election

When using exclusive node processing, Wolverine uses its [leader election and agent assignment](/tutorials/leader-election)
mechanism to ensure only one node claims the exclusive listener. There is nothing extra to turn on: leader election
is enabled by default (`DurabilityMode.Balanced`) as soon as your application has any kind of
[message persistence](/guide/durability/) configured, because that's where Wolverine persists node records and agent
assignments.

```cs
// Any message persistence enables leader election and agent assignment
opts.PersistMessagesWithSqlServer(connectionString);

opts.ListenToRabbitQueue("singleton-queue")
    .ExclusiveNodeWithParallelism(5);
```

::: warning
Without message persistence there is nowhere to coordinate node ownership. A host with no message store runs in
`DurabilityMode.Solo`, where *every* node starts *every* listener, so an exclusive listener is no longer exclusive
across a multi-node deployment. Single node deployments are unaffected.
:::

### Failover Behavior

If the node running an exclusive listener fails:

1. Other nodes detect the failure through the persistence layer
2. A new node is elected to take over the exclusive listener
3. Processing resumes on the new node
4. Any in-flight messages are handled according to your durability settings

### Inbox Recovery Ownership <Badge type="tip" text="6.22" />

For an endpoint using the durable inbox, ordinary "competing consumers" listeners have their dormant inbox
messages recovered by the [durability agent](/guide/durability/). That agent is assigned **per message
database** and distributed across the cluster independently of your listeners, so on any given node it might
be running for a database whose exclusive listener lives somewhere else entirely.

That does not work for a single node listener. Recovery has to happen on the one node that actually holds the
listener, otherwise recovered messages would be handed to a node that is not listening. So for endpoints using
`ExclusiveNodeWithParallelism()`, `ListenWithStrictOrdering()`, or `ListenOnlyAtLeader()`:

* The per-database **durability agents never claim** those endpoints' inbox messages. They keep doing
  everything else for them -- releasing a dead node's ownership back to the cluster, bumping stale inbox rows,
  expiring messages -- they just stop claiming.
* The **node currently hosting the listener** recovers them itself, starting as soon as the listener reaches
  `Accepting` and then polling on the `Durability.ScheduledJobPollingTime` cadence for as long as it stays
  `Accepting`. The poll matters: a dead node's messages are released back to `owner_id = 0` later, on whichever
  node holds that database's durability agent, which is usually *after* the exclusive listener has restarted
  somewhere else.
* The sweep covers **every database that can hold inbox rows for the listener** -- the main store, every tenant
  database when you use a separate database per tenant (including tenant databases added at runtime), and any
  ancillary stores. For a SQL Server, MySQL, Oracle or SQLite queue with a database per tenant, the listener for
  each database stamps that database's own address on the messages it receives, so in each database the sweep
  looks at that address as well as the queue's. (Before 7.5, those messages were never recovered.) <!-- Jeremy to review --> On PostgreSQL, such a queue listens through one agent per database, and that agent's listener recovers the messages at its database's address on whichever node runs it; the durability agent leaves them to it. (Before 7.5, the listener for each database ignored the queue's settings, such as the durable inbox and `ListenWithStrictOrdering()`, and a node that did not run it could recover its messages into a local queue.) <!-- Jeremy to review -->
* A listener that is latched, paused, or already at its `BufferingLimits` recovers nothing, exactly like the
  durability agent's own recovery. Circuit breaking still behaves the way it always has.

This all happens automatically; there is nothing to configure. It applies in `Solo` mode as well as `Balanced`.

::: tip
If you see inbox messages sitting at `owner_id = 0` for an exclusive endpoint, check that the listener is
actually running (and `Accepting`) somewhere in the cluster. Nothing else will pick them up by design.
:::

### Fencing Exclusive Database Queues <Badge type="tip" text="7.0" /> {#fencing-exclusive-database-queues}

<!-- Jeremy to review -->
An exclusive listener runs on one node because the leader assigned it there. On a **database queue** (PostgreSQL,
SQL Server, MySQL or Oracle) the leader's assignment is the only thing in the way, and a node
can lose track of it. <!-- Jeremy to review --> (The same is true of Wolverine's RabbitMQ queues, which don't
declare a single active consumer by default, apart from actor slot queues since 7.5: a second node listening to the
same queue gets some of its messages.
For sharded RabbitMQ queues, `UseShardedRabbitQueues(..., queues => queues.SingleActiveConsumer())` has the broker keep
a second reader off <Badge type="tip" text="7.5" />; see
[A Single Active Consumer on RabbitMQ](/guide/durability/actors#a-single-active-consumer-on-rabbitmq) and
[what each transport does](/guide/durability/actors#what-keeps-a-second-node-off-a-slot). See also [Single Active Consumer](/guide/messaging/transports/rabbitmq/object-management#single-active-consumer)
for listeners and publish-only nodes. This fence is for database queues only.) A node that is hung (a long garbage collection, a starved thread pool, a paused VM), or
cut off from the leader but not from the database, never hears that the leader moved its listener. When it
wakes up, it goes on polling the queue beside the new owner, and for that window ordering within a group and
one-at-a-time processing are both gone. A graceful handover is safe already; this is about the node that never
gets told to stop.

Turn on the database fence to close that window:

```cs
opts.Durability.FenceExclusiveDatabaseQueueListeners = true;
```

With the fence on, every listener on a database queue that runs on one node at a time
(`ListenWithStrictOrdering()`, `ExclusiveNodeWithParallelism()`, `ListenOnlyAtLeader()`, and global partitioning
slots over database queues) holds a lock for its queue that the database itself enforces, and only polls while
it holds it:

* **PostgreSQL** takes a session-level advisory lock, keyed by the queue table, on a dedicated connection.
* **SQL Server** takes an exclusive `sp_getapplock` owned by the session, named after the queue table, on a
  dedicated connection that is kept out of the connection pool.
* **MySQL** takes a named lock with `GET_LOCK`, named after the queue table, on a dedicated connection.
  <!-- Jeremy to review -->
* **Oracle** takes an exclusive `DBMS_LOCK` lock with `release_on_commit => FALSE`, so it belongs to the session
  and survives every pop's commit, on a dedicated connection that is kept out of the connection pool. This needs
  a grant, see below. <!-- Jeremy to review -->
* The listener **polls through that same connection**. If the session dies, its lock dies with it, and so does
  any chance of a pop running on it. There is no gap between "checked the lock" and "read the queue".
* **A new owner that can't get the lock waits.** It keeps trying on the listener's polling interval and does
  not poll. A stale node that still holds the lock blocks the takeover instead of running beside it, and the
  new owner starts as soon as the stale node stops or its connection goes away.
* **A listener that loses its lock stops polling.** When the connection holding the lock fails, the listener
  stops at once and reports itself `Unhealthy` in the agent health checks until it gets the lock back. A
  listener waiting for a lock that another session holds reports `Degraded`. On PostgreSQL that health check also
  names the node holding the lock; the other databases report the holder as unknown. See
  [Who Holds the Lock](/guide/durability/actors#who-holds-the-lock). <Badge type="tip" text="7.5" /> <!-- Jeremy to review -->
* While a listener does not hold its lock, it does none of the other work only an owner may do: it recovers no
  [inbox messages](#inbox-recovery-ownership), and global partitioning sends messages for its slot through the
  slot's queue rather than taking the local shortcut.

The fence is opt-in, with one exception: <Badge type="tip" text="7.5" /> the slots of an
[actor topology](/guide/durability/actors#a-node-that-hangs) on PostgreSQL, SQL Server, MySQL or Oracle queues are
fenced by default in `Balanced` mode, unless you set `FenceExclusiveDatabaseQueueListeners = false`. <!-- Jeremy to review -->
The setting itself reads `false` when you haven't set it, even though those slots are fenced.
It costs **one database connection per fenced queue**, held by the node that owns the
queue, plus a connection attempt per polling interval while a new owner waits. With many partitions or slots,
or a separate database per tenant (one lock per queue per tenant database), count those connections against
your [connection budget](/guide/durability/connection-budgets).

What the fence does not cover: messages a node had already taken off the queue before it lost its lock are
still handled on that node. The fence stops the next read, not work in progress.

| Database   | Fenced?                                                                  |
|------------|--------------------------------------------------------------------------|
| PostgreSQL | Yes, a session-level advisory lock                                       |
| SQL Server | Yes, a session-owned `sp_getapplock`                                     |
| MySQL      | Yes, a session-scoped named lock (`GET_LOCK`)                            |
| Oracle     | Yes, a session-scoped `DBMS_LOCK` lock. Needs `EXECUTE` on `SYS.DBMS_LOCK` |
| SQLite     | No. A SQLite database file is not shared between machines to begin with |

<!-- Jeremy to review -->
On Oracle, `DBMS_LOCK` belongs to `SYS`, and `EXECUTE ANY PROCEDURE` does not reach it, so the application's
database user needs its own grant before the fence can work:

```sql
GRANT EXECUTE ON SYS.DBMS_LOCK TO your_application_user;
```

Wolverine's Oracle leader election uses a row lock in its `wolverine_locks` table instead, which needs no grant,
but a row lock cannot fence a queue: it lives in an open transaction, and the first pop to commit on the same
connection would release it. Without the grant, a fenced Oracle listener could never get its lock or poll, so
<Badge type="tip" text="7.5" /> the Oracle transport checks the grant when it connects, and a node with any fenced
Oracle queue listener fails at startup, with an error naming the database user, the `GRANT` to run, and
`FenceExclusiveDatabaseQueueListeners = false` for turning the fence off instead. (Before 7.5 the node started, and the
fenced listener sat idle, logging the missing grant.) A tenant database of a multi-tenanted store is not checked at
startup: a tenant user without the grant still shows up in that listener's health check and log. <!-- Jeremy to review -->

::: warning
A session-level advisory lock needs a real session. Behind PgBouncer in **transaction** pooling mode, the lock
and the next query can land on different server connections, and the fence protects nothing. Point the
application at PostgreSQL directly, or use session pooling, before you turn the fence on.
:::

To see who holds a fence, look for the advisory lock in `pg_locks` (`locktype = 'advisory'`) on PostgreSQL; on
SQL Server the application lock is named `wolverine-queue-fence:{schema}.{queue table}`. On MySQL, ask
`IS_USED_LOCK('wolverine_qf:{database}.{queue table}')` (names past 64 characters are hashed). On Oracle, the lock
is allocated as `wolverine-queue-fence:{schema}.{queue table}` in `DBMS_LOCK_ALLOCATED`.
<!-- Jeremy to review -->

### Local Queues

Exclusive node processing is not supported for local queues since they are inherently single-node:

```cs
// This will throw NotSupportedException
opts.LocalQueue("local")
    .ExclusiveNodeWithParallelism(5); // ❌ Not supported
```

## Testing Exclusive Node Processing

When testing exclusive node processing:

1. **Unit Tests**: Test the configuration separately from the execution
2. **Integration Tests**: Use `DurabilityMode.Solo` to simplify testing
3. **Load Tests**: Verify that parallelism improves throughput as expected

```cs
// In tests, use Solo mode to avoid leader election complexity
opts.Durability.Mode = DurabilityMode.Solo;

opts.ListenToRabbitQueue("test-queue")
    .ExclusiveNodeWithParallelism(5);
```

## Performance Considerations

- **Parallelism Level**: Set based on your message processing time and resource constraints
- **Session Count**: For session-based ordering, balance between parallelism and memory usage
- **Failover Time**: Leader election typically takes a few seconds; plan accordingly
- **Message Distribution**: Ensure your message grouping (sessions) distributes evenly for best performance
- **Resource Implications**: Higher parallelism values increase memory usage and thread pool consumption. Each parallel message processor maintains its own execution context. For CPU-bound operations, setting parallelism higher than available CPU cores may decrease performance. For I/O-bound operations, higher values can improve throughput but monitor memory usage carefully.

## Troubleshooting

### Messages Not Processing

If messages aren't being processed:
1. Check that node agents are enabled
2. Verify the persistence layer is configured
3. Look for leader election errors in logs
4. Ensure only one node is claiming the exclusive listener

### Lower Than Expected Throughput

If throughput is lower than expected:
1. Increase the parallelism level
2. Check for blocking operations in message handlers
3. Verify that sessions (if used) are well-distributed
4. Monitor CPU and memory usage on the exclusive node

### Failover Not Working

If failover isn't working properly:
1. Check network connectivity between nodes
2. Verify all nodes can access the persistence layer
3. Look for timeout or deadlock issues in logs
4. Ensure node agent support is enabled on all nodes
