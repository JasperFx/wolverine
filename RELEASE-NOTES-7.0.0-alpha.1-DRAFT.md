The first alpha of Wolverine 7.0, the .NET 11 release of the Critter Stack. It is a major version: Wolverine targets `net10.0` and `net11.0`, many opt-ins become defaults, and one handler chain per handler type replaces the old multiple-handler behaviour. Read the [7.0 migration guide](https://wolverinefx.net/guide/migration) before upgrading.

**Every 7.0 default flip can be turned back with one call: `opts.RestoreV6Defaults()`.**

It builds on the matching alphas of the rest of the stack: JasperFx 3.0.1, JasperFx.Events 3.0.1, Weasel 10.0.0-alpha.1, Marten 10.0.0-alpha.1, Polecat 6.0.0-alpha.1, Fisher 2.0.0-alpha.1 and Alba 9.0.0.

## Platform

- **`net10.0` and `net11.0`**, net9.0 dropped (#5134).
- **Runtime-async on by default for net11.0** (#5150): Wolverine's net11.0 assemblies are built with the C# runtime-async feature, and runtime-compiled handler code uses it (`CodeGeneration.UseRuntimeAsync`). In-process benchmarks showed 38–84% fewer allocations per message and up to 17% more throughput. To opt out: build with `-p:WolverineRuntimeAsync=false`, and set `opts.CodeGeneration.UseRuntimeAsync = false`.
- **Pre-generated code by default in the Production profile** (#5523).
- Dependency moves: Npgsql 10, SqlClient 7.1, Swashbuckle 10 and Microsoft.OpenApi per target framework (#5149, #5132), NATS.Net 3 (#5517), MQTTnet 5 with `WolverineFx.Mqtt5` retired (#5495).

## One handler chain per handler type

A message type handled by several handler classes now gets one chain per handler type, each with its own local queue, instead of one combined chain. `MultipleHandlerBehavior` is gone, `ChainsFor`/`ChainFor(message, handler)` replace the old lookups, and `MessageIdentity` stays `IdOnly` by default (#5136–#5140, #5501). New opt-in: `opts.Policies.ConfigureConventionalLocalRouting().NameQueuesByHandlerType()` names every local queue for its handler type from the start, so queue names don't move when a second handler appears (#5518).

## Defaults that changed

All reversible with `opts.RestoreV6Defaults()` (#5191, #5511):

- **Core:** compressed agent commands, `GroupByGroupId()` for partitioned batches, in-memory idempotency on `NativeAck` endpoints (#5200); GuidV7 envelope ids, SQL Server keeps `NewIdSqlServerOrder` (#5197); `RejectUnparseableHeaderValues`, automatic FluentValidation ProblemDetails and `EnableRelayOfUserName` (#5520).
- **Durability:** durable scheduled messages, PostgreSQL inbox partitioning, dead-letter expiration, inbox/outbox stale times (#5519); deterministic ordering and SQL Server's throughput layout for **new** queue tables only, existing tables are never rebuilt (#5192); the cheap schema objects are always created (#5193); deduplication tables are created only when deduplication is used (#5194).
- **Transports:** SQS `ExtendVisibilityWhileHandling`, Kafka `UseIdempotentProducer`, RabbitMQ `DrainWaitForPrefetch` (#5201).
- **Wolverine.Http:** `RejectUnparseableQueryValues`, 409 on concurrency failures, 404 for an unknown tenant, correlation id on all endpoints, push-receiver inbox deduplication (#5195), one 409 mapping over the JasperFx.Events exception types (#5459), CSRF on form endpoints and the async DataAnnotations executor (#5147). Forms are now read asynchronously (#5463, thanks to @uniquelau).
- **Strict tenancy by default:** brokers are a trust boundary and unknown tenant ids dead-letter (#5196, partially; more in 7.1).
- **OpenTelemetry:** the meter is named `Wolverine`, `ServiceName` honours `OTEL_SERVICE_NAME` (#5128), and the `message.type` metric tag no longer collides with a semantic-convention name (#5450).

## Removed and renamed

- Dead and obsolete flags deleted (#5198); `EnableAutomaticFailureAcks` removed and `EnableRecurringMessages` made internal (#5521); `RestoreV5Defaults()` deleted (#5191).
- Store integration consolidation across Marten, Polecat and Fisher: shared event forwarding, aggregate frames, outbox enlistment, subscriptions, `[DocumentExists]` and the tenanted message-database source now live in Wolverine core; the per-store duplicate public types are `[Obsolete]` and go away in 8.0 (#5141–#5145, #5514).

## New

- `Saga.LastModified`, set by every saga store (#5345).
- `AddCritterStackServiceDefaults()` / `UseWolverineFromAspire()` (#5152).
- Find and manage scheduled messages by business identifier (#5167).
- Kafka replay accepts a caller-supplied consumer group id (#5306).
- `IAsyncStartupValidator` for connection budgets and a `JsonSerializerContext` option for the default serializer (#5148).

## Fixes

- Native-ack listeners: the in-memory idempotency guard no longer acknowledges a redelivery that is still in flight (#5533).
- Inline retries end the failed attempt's span before the next attempt starts, so a retry is linked to, not contained by, the attempt before it (#5547).
- Advisory-lock `HasLock` is async across PostgreSQL, SQL Server, MySQL, Oracle and SQLite (#5135).
- `codegen-preview`, `describe-routing` and `describe` work on apps with a recurring schedule (#5456).
- Solo mode on Polecat/SQL Server: a paused event-subscription agent no longer keeps advancing (#5458).
- F# code generation covers the `[DocumentExists<T>]` check, and message members render as F# downcasts (#5541).
