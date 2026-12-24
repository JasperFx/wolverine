Seventh release candidate for Wolverine 7.0, on JasperFx 3.21.2, Marten 10.0.0-rc.5, Polecat 6.0.0-rc.5, Fisher 2.0.0-rc.5 and Bobcat 1.3.3.

## Listing scheduled messages

- **`QueryScheduledAsync`:** new on `IMessageBus` and `IWolverineRuntime`. It lists scheduled messages from every place that holds them, which are also the places the cancel and reschedule calls reach: every message store (tenanted and ancillary), the in-memory scheduler, the durable outbox, and natively scheduled sends (#6222, #6231).
  - Each row gives its `Source` (`Store`, `InMemory`, `Outbox` or `Native`) and whether it can still be cancelled (`IsCancellable`).
  - The results include `CountsBySource`.
  - No message is listed twice.
  - A row's id works with `CancelScheduledAsync` and `RescheduleScheduledAsync`.
  - In-memory and native rows are per process and not durable.
- **`TestMessageContext`** records scheduled-message queries.

## DCB

- **The derived Event Model now reports tags added by typed tag rules,** `TagWith<TEvent, TTag>` (jasperfx#1356). Tags from untyped rules are still left out (#6224).

## Fixes

- **Outbox recovery on relational stores** claims only rows no node owns, so two nodes recovering the same destination no longer both send the same rows. This covers PostgreSQL, SQL Server, MySQL, SQLite and Oracle, and with them Marten, Polecat and Fisher (#6215, #6220).
- **SQL Server:** a statement cancelled during shutdown now stops quietly, instead of being logged as an error or counted as a failed poll. This applies to the durability agent, database operation batches, the node-record sweep and the SQL Server queue listener (#6218, #6224).
- **Scheduled messages that come due at the same time** are now read in a deterministic order (`execution_time, id`) (#6231).
- **Test isolation:** the flaky parked-identities health check test now uses its own schema (#6223, #6232).
