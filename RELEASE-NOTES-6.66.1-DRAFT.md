A bug fix release for the 6.x line, covering issues the community reported this past week. Thanks to everyone who sent detailed reproductions; they made these quick to pin down.

## Fixes

### Durability and the outbox

- **Outbox recovery no longer re-sends a message forever** (#6014, thanks @MinaKadis). A message type that a node publishes through conventional routing but doesn't handle could be recovered from the outbox before the node had published it itself. The endpoint was then built non-durable: the recovered row was sent but never deleted, so it was sent again on every later recovery, and later publishes of that type skipped the outbox. Recovery now builds that endpoint durable, and a recovered row handed to a non-durable agent is deleted after the send. Endpoints you configured explicitly keep their mode.
- **A replayed dead letter can no longer be lost to a late completion** (#6015, thanks @jordangor). Under database load, the completion for an envelope that had just been dead-lettered could land after the dead letter was replayed, marking the replay handled before it ran. A dead-lettered envelope's completion no longer writes to the inbox.

### SQL Server

- **Host shutdown no longer deadlocks listener releases** (#6027, thanks @dnapoleon). The inbox owner index `idx_wolverine_incoming_envelopes_owner` is now keyed on `(owner_id, received_at)`, so each listener's release on shutdown touches only its own rows. The reporter saw a deadlock per listener and 15–20 seconds per shutdown. **Weasel recreates this index on your next migration**, which on a very large inbox is a noticeable one-time cost.
- **`DeleteAllHandledAsync` works** instead of throwing `NotSupportedException`. This also fixes the `clear-handled` command.

### MySQL

- **Reading a dead letter by id no longer throws `InvalidCastException`** (#6016, thanks @jordangor) when the dead letter has an execution time, which happens when a message is dead-lettered after a scheduled retry.

### Oracle and RavenDB

- **`DeleteAllHandledAsync` works on both.** Oracle's statement failed with `ORA-00907`, and RavenDB threw `NotSupportedException`.

### RabbitMQ

- **Listeners recover from a broker-initiated `basic.cancel`** (#6028, thanks @narqosh). When the broker cancels a consumer but leaves the channel open (a quorum queue acknowledgement timeout on RabbitMQ 4.3+, or a deleted queue), the listener now registers a new consumer instead of sitting idle until a restart. Stopping, pausing or shutting down a listener still leaves it stopped.

## Also

#5979 (an inline RabbitMQ `ScheduleRetry` never acking the original delivery) was fixed by #5995 in 6.66.0. If you're running a workaround for it, it can come out.

**Full changelog:** https://github.com/JasperFx/wolverine/compare/V6.66.0...V6.66.1
