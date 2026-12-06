# ProjectionCatchUpTimeoutException

`Bobcat.CritterStack.ProjectionCatchUpTimeoutException` in the `WolverineFx.Bobcat` package.

A Bobcat specification step waited for the async projections to catch up before it read a document, an aggregate or a read model, and the wait ran out of time. Every step that reads a projection waits first, up to `ProjectionTimeout` (20 seconds by default).

This is an error, not a failed specification. A daemon that is behind, stopped or not running says nothing about whether the document is right. The message names the wait, the projection shards that were behind when the store can say (`'WalletSummary:All' at 7 of 12`), the timeout, and the type and id being read. The store's own exception is the `InnerException`. It is a `TimeoutException`, so code that caught the store's timeout still catches it.

The usual causes:

- **No async daemon is running** for the store in the test host, so nothing ever catches up.
- **A projection is failing** and keeps retrying, or was paused, so its shard never reaches the high water mark.
- **The daemon is slow** under a heavy suite, a cold database or a large backlog, and needs longer than the timeout.

## What to do

- Make sure the test host runs the async daemon, for example `AddAsyncDaemon(DaemonMode.Solo)` on the store, or Wolverine-managed projection distribution.
- Read the application log for the projection's own errors, and fix the projection that is behind.
- Give a slow environment more time through the scenario's `ProjectionTimeout`.
- `at N of M` counts event sequence numbers, not events. After deleting event data the sequence carries on, so a few events can read as `at 0 of 461`.
- For your own waits outside the vocabulary, `EventStores.DiagnoseCatchUpTimeoutAsync` builds the same exception from the store's `TimeoutException`.

## Related

- [Assert: aggregates, documents and read models](/guide/testing-with-bobcat#assert-aggregates-documents-and-read-models)

<AiSkillCallout covers="Bobcat.CritterStack.ProjectionCatchUpTimeoutException" />
