# The Application Clock (TimeProvider) <Badge type="tip" text="7.3" />

Wolverine reads "what time is it now" from the application's `TimeProvider`. If the application registers one in its
container, Wolverine uses it. If it doesn't, Wolverine registers `TimeProvider.System` for it. A test can register a
`FakeTimeProvider` from `Microsoft.Extensions.TimeProvider.Testing`, and Bobcat registers its shared spec clock. In both
cases, moving that clock moves all of Wolverine's time at once.

```csharp
var clock = new FakeTimeProvider(new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero));

using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Every time Wolverine stamps, schedules or expires now comes from this clock
        opts.Services.AddSingleton<TimeProvider>(clock);
    }).StartAsync();

// Anything due within the next hour becomes due, expires or times out
clock.Advance(1.Hours());
```

Wolverine resolves the clock once, when the runtime is built. No message pays for a service lookup.

[Testing Time with the .NET TimeProvider](https://jasperfx.net/news/testing-time-with-timeprovider) walks a saga through an hour of timeouts in a test.

## What reads the application's clock

| Area | What uses the registered `TimeProvider` |
|------|------------------------------------------|
| Generated code | The `DateTimeOffset now` / `DateTime now` argument of message handlers, HTTP endpoints and middleware (`Before` / `After` methods), in C# and F#. The `Saga.LastModified` and `Saga.CompletedAt` stamps in the generated saga persistence code. |
| Outgoing messages | `Envelope.SentAt`, `DeliverWithin` (on `DeliveryOptions`, the envelope and `[DeliverWithin]`), and `ScheduleDelay` / `ScheduledTime` decisions |
| Incoming messages | Whether a message has expired (`DeliverBy`), and whether a received message is due or scheduled |
| Scheduling | Local and durable scheduled sends, the message stores' and database queues' scheduled message pollers, retries Wolverine schedules itself, saga timeouts (`TimeoutMessage`), and recurring schedules |
| Message stores | `keep_until` on handled envelopes and the sweep that deletes them, dead letter `failed_at` / `expires` / `replayed_at` and the dead letter expiry sweep, and the `keep_until` delete of the database queue transports |
| Deduplication | Logical deduplication claim windows and their expiry sweeps, deduplicated HTTP responses, and the in-memory idempotency generations |
| Sagas | `LastModified` (also the `last_modified` column of the lightweight saga tables, on all five relational stores), `CompletedAt` for retained sagas, saga history `RecordedAt`, and the completed-saga retention cutoff |
| Nodes and leadership | Node heartbeats (`health_check`, written as a parameter rather than the database's own clock), stale-node cutoffs, leader and durability lock leases in RavenDb, CosmosDb and SQLite, and the leader's pending-assignment ledger |
| Actors | Activity, passivation, purge, pause and resume times |
| Metrics and resilience | Metrics windows and effective time (`now - SentAt`), circuit breaker windows, rate limit windows, fault event times and dead letter `failed-at` headers on the broker transports |
| Transports | Native delays computed from a scheduled time (SQS, RabbitMQ TTL, Redis), broker dead letter recovery `SentAt`, and transport health check times. Pulsar judges deliver-at on its own real clock, so Wolverine hands it real now plus the delay the application asked for (scheduled time minus the application's now): a test clock ahead of or behind real time still delays by the intended amount |

::: tip Regenerate pre-generated code
Code that `codegen write` produced before 7.3 still compiles and runs, but its saga stamps call the older
`SagaLastModified.Stamp(action)` and `SagaRetention.MarkCompleted(saga)` overloads, which read the real clock. Run
`codegen write` again to pick up the `Stamp(action, clock)` and `MarkCompleted(saga, clock)` forms that read the
registered `TimeProvider`. `SagaTermination.MarkRetainedCompleted(saga, clock)` is the same choice for code that
completes a retained saga itself.
:::

## What deliberately stays on the real clock

Some times describe real I/O, or are compared with a clock Wolverine doesn't own. A frozen test clock must not stall
these, so they stay on real time:

* **Deadlines and budgets on real I/O**: broker start-up, agent confirmation waits, drain waits, retry budgets and
  cache lifetimes. These use the monotonic `TimeProvider.System.GetTimestamp()`, so a wall-clock jump can't move them
  either.
* **Receipt and liveness stamps**: `Envelope.ReceivedAt` (broker lease extension and receive-dwell tracing are measured
  against it), listener and sender activity times, and the idle-sender cleanup that reads them.
* **Times another system reads on its own clock**: node-to-node control message TTLs, SQS queue `last-active` tags,
  RabbitMQ credential refresh, Pulsar's broker-side deliver-at for its own retry tiers, Kafka's retry-tier comparison
  with the broker's record timestamp, and claim check payload ages.

## What the database's own clock decides <Badge type="tip" text="7.3" />

The relational stores (PostgreSQL, SQL Server, MySQL, Oracle and SQLite) write the incoming and outgoing tables'
`timestamp` columns on the database server's clock: the column default, and the restart of a row's stale clock when a
node claims it or still holds it. `wolverine_node_records.timestamp` is a database default too. One clock shared by
every node is the right reference for "has this row been stuck too long".

So the cutoffs compared with those columns are computed in SQL on that same clock, and no cutoff time is sent from the
application:

| Cutoff | Setting | SQL, roughly |
|---|---|---|
| Stale inbox rows released by the durability agent, and recovered by a `ServerlessWithOutbox` durability pass | `InboxStaleTime` | `timestamp <= now() - InboxStaleTime` |
| Stale outbox rows released by the durability agent, and recovered by a durability pass | `OutboxStaleTime` | `timestamp <= now() - OutboxStaleTime` |
| Node event record retention | `NodeEventRecordExpirationTime` | `timestamp < now() - NodeEventRecordExpirationTime` |

"now()" is each database's own form: `now()` on PostgreSQL, `GETUTCDATE()` on SQL Server, `UTC_TIMESTAMP(6)` on MySQL,
`SYSTIMESTAMP AT TIME ZONE 'UTC'` on Oracle and `datetime('now')` on SQLite. An application host whose clock disagrees
with the database server, or a test on a `FakeTimeProvider`, no longer makes a row look stale too early or too late.
To age a row in a test, move its `timestamp` back on the database's clock rather than moving the application's clock.

RavenDb and Cosmos DB write those times from the application, and still compare them on the application's side.

Every read of the real clock in Wolverine's own packages carries a comment that says why. A test
(`every_clock_read_goes_through_the_time_provider_6821`) fails the build when a new one doesn't have one.

::: warning One clock per message store
Hosts that share a message store, a database queue or a broker should share the same kind of clock. A host on a
`FakeTimeProvider` frozen in 2031 and another on the real clock disagree about every heartbeat, lease and expiry they
both write. Production applications use the real clock everywhere, so this only matters in tests that start several
hosts.
:::
