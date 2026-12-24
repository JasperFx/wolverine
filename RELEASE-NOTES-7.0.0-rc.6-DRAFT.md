Sixth release candidate for Wolverine 7.0, on JasperFx 3.21.1, Marten 10.0.0-rc.5, Polecat 6.0.0-rc.5, Fisher 2.0.0-rc.5 and Bobcat 1.3.3.

## Cancelling and rescheduling scheduled messages

- **From the bus:** `CancelScheduledAsync` / `RescheduleScheduledAsync` by envelope id, query or `GroupId`. Each change reports `Cancelled`, `Rescheduled`, `TooLate` and `NotCancellable`, across every message store (tenanted and ancillary), the in-memory scheduler and natively scheduled sends (#6187, #5602, #6195).
- **A handle when you schedule:** `ScheduleWithCancellationAsync` returns an `IScheduledMessage` handle (#6195).
- **Handler and HTTP side effects:** `CancelScheduled` and `RescheduleScheduled` work from handlers and endpoints, and apply after the handler's transaction commits (#6195).
- **Non-durable scheduled messages:** cancel and reschedule work on these too. Before, they silently did nothing (#6195).
- **Keeping scheduled sends cancellable:** `DisableNativeScheduledSend()` keeps an endpoint's scheduled sends in Wolverine's store, where they can still be cancelled (#6195).
- **Azure Service Bus native cancellation,** opt-in with `EnableNativeScheduledCancellation()`. The sequence number is persisted in `wolverine_native_scheduled`, so cancel and reschedule work across nodes, after a restart, and in a tenant's own namespace (#3475, #6198).
- **Scheduled messages still waiting in the durable outbox** can be cancelled and rescheduled, with owner-conditional changes and a recovery read-back (#6200, #6213).
  - RavenDB and Cosmos DB outbox recovery only claims unowned rows (#6204, #6205, #6216).
- **The scheduled-message poller** only runs the rows its promotion actually claimed, so a cancel during a poll sticks (#6190, #6201). Held sends are found by message type (#6191).

## The application's clock

- **The registered `TimeProvider` drives scheduling:** when one is registered, it decides when scheduled messages and delays come due, across the in-memory scheduler and every store's durable poller, along with Wolverine's own retry times. Housekeeping timers stay on the real clock. Nothing changes when no `TimeProvider` is registered (#6174, #6181, #6192).
- **Recurring schedules** follow the application clock too (#6185, #6201).

## Upgrading from 6.x

- **New migration guide section, "Upgrading a 6.x message store":** what the first 7.0 node adds, the NULL `group_id` limit on 6.x scheduled messages, the index cost per store with pre-create DDL, and running 6.x and 7.0 nodes on one store (#6209, #6212, #6217).
- **Run 6.67.1 or later on every 6.x node that shares a store with 7.0.** Older 6.x nodes that migrate the store drop what 7.0 added (#6211; 6.67.1 has the add-only migrations from #6137).
- **SQLite:** 7.0 now starts against a 6.x SQLite store that has rows (#6210).
- **New CI target `CIMessageStoreUpgrade`:** it upgrades a real WolverineFx 6.67.0 store on PostgreSQL, Marten, SQL Server, MySQL, Oracle and SQLite.

## DCB

- **The derived Event Model reports `[DcbTag]` members** as an event's tags (#6189).
- **Implied tags are tested** through handlers, HTTP, retries, event forwarding and Bobcat specs, on Marten, Polecat and Fisher: tags from `[DcbTag]`, tag rules and discovered tag types (#6207, #6219).
- **Bobcat:** `ThenAConcurrentEventWouldConflict` / `...WouldNotConflict` accept an event with no explicit tags, using the tags the store would add (#6219).

## Errors that tell you where to read next

- **Error reference pages:** 36 Wolverine exceptions link to an error reference page that names the AI skill covering it (#6186). The link stays out of ProblemDetails and gRPC status details (#6202).
- **New `LightweightSagaStorageException`** for a saga with no id under lightweight saga storage. It derives from `ArgumentOutOfRangeException` (#6203).

## Samples

- **The sample apps moved to JasperFx/CritterStackSamples,** modernized. The docs keep their snippets in `DocumentationSamples` and link to the full samples (#6188, #6197).

## Performance

- **Cancellation shards are out of 7.0:** single-publisher local queues are 5-9x faster again (#6177, #6184).
- **Plain `InvokeAsync`** is back to 24 bytes (#6178, #6179).
- **PostgreSQL inbox partitioning is opt-in again** for 7.0 (#6176, #6182). Small partitions are counted exactly (#6175).

## Fixes

- **Kafka:** fixes for #6109, #6126, #6128 and #6132; describe routes under ServerlessWithOutbox (#6122, #6145); retry tiers run their source listener's sticky handlers (#6169, #6173); Dekaf 1.32.1 (#6101, #6171).
- **Forwarded events** route through partitioned topologies (#6115, #6116, thanks @carcer).
- **Message store migrations are add-only** (#6137, #6138, thanks @cyclr-adrian).
- **Owner releases and the stale-inbox sweep** no longer deadlock with mark-as-handled on MySQL and SQL Server (#6142, #6148). The outbox stale sweep releases by key (#6151, #6164).
- **The dead-letter move commits atomically** (#6149, #6152). Plus Oracle dead-letter and scheduling fixes, and a Cosmos DB replay fix (#6160).
- **RabbitMQ:** listeners don't declare externally owned queues (#6172).
- **HTTP:** ASP.NET Core 11's `oneOf [null, T]` wrapping is undone for `Task<T?>` endpoints (#6113, #6147).
- **Diagnostics:** `[ReadAggregate]` with no argument name says what it tried (#6194). `UseFluentValidation()` under Alba finds the right application assembly (#6193). `scaffold` says to register a single-stream view (#6124, #6125).
