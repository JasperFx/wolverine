The eighth release candidate for Wolverine 7.0, on JasperFx 3.22.0, Weasel 10.0.1, Marten 10.0.0-rc.6, Polecat 6.0.0-rc.6, Fisher 2.0.0-rc.6 and Bobcat 1.3.4.

## Store release candidates

- **Pins Marten 10.0.0-rc.6,** which closes a cross-tenant leak in single-server multi-tenancy: a session opened without a tenant is refused instead of landing in a default database (marten#6244, #6245, #6241).
- **Pins Polecat 6.0.0-rc.6 and Fisher 2.0.0-rc.6,** which add projection-lag health checks, `CompareTo()` in LINQ and typed `TagWith` overloads. Fisher also gets dynamic-tenancy fixes. All three stores now share JasperFx 3.22.0's projection-lag health check.
- **Pins Weasel 10.0.1,** whose SQLite fix (weasel#928) rebuilds a table when a new column has a non-constant default. Wolverine.Sqlite's own `RebuildingTableDelta` workaround is gone (#6262, #6264).

## RavenDB

- **Durable inbox acknowledgements are confirmed by document id.** Before, an acknowledgement batch that reached RavenDB before one of its inbox documents could leave that message `Incoming`, so it was delivered again. Each id is now patched exactly, and only the unresolved ids are retried (#6254, thanks @danielwinkler).

## Kafka

- **Retry tiers are no longer send targets.** Before this, a message type whose handler was sticky to a Kafka listener with retry tiers was published to every `{topic}.retry.{delay}` topic as well as the source topic (#6225, #6230, thanks @lahma).
- **A sender recovering from an outage no longer writes a "ping" record into your topic.** It checks the broker with a topic metadata request instead, and only counts as resumed when the cluster actually answers (#6229, #6244).
- **A rebalance waits for records that are still running** before it lets the partition go, so the next owner doesn't run the same record again. The wait is capped at 30 seconds so the broker doesn't fence the member (#6228, #6244).
- **Consumer rebuild (GH-6128):**
  - back-off is counted per cluster;
  - under broker-per-tenant, only the failing cluster's listener is rebuilt;
  - per-partition errors no longer count as a consumer that ended;
  - the transport reports Degraded while a listener waits for its rebuild (#6227, #6244).
- **`kafka-replay` beside a running application:**
  - On a Solo application it no longer clears the node table or releases inbox/outbox ownership (#6226, #6244).
  - On a Balanced application it joins as a node with no workloads, so it is never assigned agents or exclusive listeners and never becomes leader (#6242, #6251).
- **`DisableAllExternalListeners`:**
  - A process with this set refuses to start external listeners.
  - A Balanced node that sets it without `Durability.RunAsHttpOnlyNode()` now logs a startup warning that points to `RunAsHttpOnlyNode()` (#6250, #6252).

## Bobcat

- **Tag steps after a store-only act now work.** `ThenEventsOn(EventTagQuery, …)` and `.Tagged(…)` on Marten, Polecat and Fisher used to refuse in that case; the read-back now asks the store for tags (#6238, #6239).

## Sagas and scheduled messages

- **Saga timeouts:** a saga can return `CancelScheduled` and `RescheduleScheduled` for its own timeouts, by `SagaId` or `GroupId`, applied after the saga's transaction commits. These are now tested on PostgreSQL and Marten and documented (#6237, #6247).

## Docs

- **The 7.0 migration guide lists the inbox `group_id` column and its index** as a schema change the first 7.0 node always makes, including under `RestoreV6Defaults()` (#6236, #6247).
- **A test for Azure Service Bus native scheduled cancellation against real Azure** is in the ASB test project. It skips unless a real namespace is configured (#6240, #6241).

## Test fixes

- **Test isolation:** the Polecat parked-identities test runs in its own schema (#6233, #6235).
- **Allocation check:** the plain `InvokeAsync` allocation test only runs on optimized builds; Release is still under 12 bytes per call (#6243, #6245).
- **Ordering test:** `BatchedSenderTests` waits for every message instead of a fixed deadline (#6246, #6248).
