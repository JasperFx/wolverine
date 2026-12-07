# InvalidListenerConfigurationException

`Wolverine.Configuration.InvalidListenerConfigurationException` in the `WolverineFx` package.

A listening endpoint asked for a processing guarantee that its endpoint mode cannot deliver, so Wolverine refused to start rather than quietly not honoring it. The message names the endpoint, the setting and the way out. The usual causes:

- **`PartitionProcessingByGroupId()` on an `Inline` endpoint.** Partitioned processing lives in Wolverine's local execution block, and an `Inline` endpoint has none. Sometimes nothing on the listening side asked for `Inline`: a `SendInline()` on the publishing side of the same endpoint overwrote the listener's mode, because one `EndpointMode` covers both directions.
- **`ProcessInline()` on a local queue**, reached through `LocalQueueFor<T>()` or `IConfigureLocalQueue`. A local queue has no transport listener to be inline with.
- **`CircuitBreaker()` on a buffered local queue.** Only a durable local queue can pause.
- **A transport-specific combination**, for example `UseReceiveTransaction()` on a PostgreSQL or SQL Server queue in any mode other than `ProcessInline()`.

## What to do

Follow the remedy in the message. For the common cases:

- Partitioned processing with native broker acks: use `ProcessInParallelWithNativeAcks()` instead of `ProcessInline()`. Otherwise use `BufferedInMemory()` or `UseDurableInbox()`, or remove `PartitionProcessingByGroupId()`.
- A `SendInline()` overwrote the listener: remove it from the publishing rule, or split publishing and listening onto separate endpoints.
- A local queue: use `BufferedInMemory()` (the default) or `UseDurableInbox()`, plus `Sequential()` if you wanted one message at a time.
- A circuit breaker on a local queue: add `UseDurableInbox()` to the queue, or `opts.Policies.UseDurableLocalQueues()` for all of them, or remove `CircuitBreaker()`.

Settings an `Inline` endpoint merely ignores, such as `MaximumParallelMessages()`, only log a warning at startup.

## Related

- [Which settings apply in which mode](/guide/messaging/listeners)
- [Local queues](/guide/messaging/transports/local)

<AiSkillCallout covers="Wolverine.Configuration.InvalidListenerConfigurationException" />
