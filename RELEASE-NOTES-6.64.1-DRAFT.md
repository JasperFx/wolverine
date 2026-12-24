Wolverine 6.64.1 is a patch release on the 6.x maintenance line (the `6.0` branch). It backports four bug fixes from 7.0 and adds no public API.

## Fixes

- **#5456**: the `codegen-preview`, `describe-routing` and `describe` commands no longer fail on an application that has a recurring schedule.
- **#5458**: in Solo mode on Polecat / SQL Server, a paused event-subscription agent now stops and stays stopped, instead of advancing although its pause is persisted.
- **#5533**: on native-ack listeners, the in-memory idempotency guard no longer acknowledges a redelivery that is still in flight. An in-flight duplicate is held unsettled, and only one that has already been processed is acknowledged.
- **#5547**: with inline retries, a failed attempt's tracing span now ends before the next attempt runs, instead of staying open across the retry and the dead-letter move.
- **#5498** (already on `6.0` through #5566): MySQL node-record housekeeping no longer deadlocks.

## Build and CI

- CI now runs on the `6.0` branch, so 6.x releases are gated like `main`.
- The Native AOT smoke projects no longer pin `Microsoft.DotNet.ILCompiler`. The pin conflicted with the .NET 11 SDK's runtime pack (a backport of the fix on `main`).
- The Aspire sample AppHosts moved to Aspire 13.6.5 for GHSA-f7vh-h5g3-7jrh. This affects the samples only, not any published package.

**Not included:** #5562 (`[DeduplicatedWithResponse]` with multipart and form bodies). It depends on 7.0's async form-read rework.

Full change list: #5571.
