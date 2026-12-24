Fisher 2.0.0-alpha.1 is the Fisher half of the Critter Stack's .NET 11 release train: it targets `net10.0` and `net11.0`, drops `net9.0`, and moves to JasperFx 3.0.0 and Weasel 10.0.0-alpha.1. It is a pre-release: the API below is what 2.0 will ship, but the shared lifts it adopts are still settling across Marten, Polecat and Fisher, and the packages depend on pre-release Weasel.

## Platform

- **Target frameworks `net10.0;net11.0`, `net9.0` dropped** (#460, #532). An application still on .NET 9 stays on Fisher 1.x. On `net11.0` an application has to reference the 11.x `Microsoft.Extensions.*` packages that JasperFx 3.0's `net11.0` build depends on.
- **JasperFx 3.0.1 and Weasel 10.0.0-alpha.1** (#532, #539, #549). Mixing a 2.x JasperFx with Fisher 2 does not restore; 3.0.1 is the floor because it carries the Native AOT fix for projection side effects (jasperfx#1173, #542).
- **The native SQLite build is unchanged** (#462, #534): `SQLitePCLRaw.bundle_e_sqlite3` 3.0.5, the bundle Microsoft.Data.Sqlite 11 depends on; Fisher asserts SQLite 3.44 or newer. No SQLite3MC swap.
- **Test projects on xunit.v3 4.x and Microsoft Testing Platform 2** (#532, #545).

## New package: `Fisher.Aspire.Hosting` (#468, #541)

AppHost-side `AddFisher(name, path)` publishes the SQLite file path as a connection-string resource, with `WithVolume` for the file's volume. The [Aspire](https://fisher.jasperfx.net/configuration/aspire) page covers the `CommunityToolkit` `AddSqliteConnection` path on the service side, OpenTelemetry registration and the high-water health check.

## Shared with Marten and Polecat

- **Event lifts** (#464, #537): the event loader, batch, tags, step-through, append planner and per-event base, masking and compaction, and the operations base now come from `JasperFx.Events`; Fisher keeps only its SQLite-specific seams.
- **Storage lifts** (#465, #538): `Weasel.Core.BulkInsertMode` replaces `Fisher.BulkInsertMode`; the shared JasperFx patch-expression contract replaces `Fisher.Patching.IPatchExpression<T>`; `IPagedList` and `CursorCodec`, one `ActivitySource` and `Meter`, `StoreActivator` and the batch executor are the shared ones. The closed-shape document storage family stays Fisher's until Weasel makes its bases public.
- **Exceptions** (#530, #544): Fisher throws the `JasperFx.Events` exception types directly and its derived copies are deleted, so a `catch` names the JasperFx type. `StreamLockedException` stays Fisher's until JasperFx.Events carries the streams that lost the lock (jasperfx#1172).
- **Union-typed properties and events** (#466, #536), `net11.0` only: LINQ over C# union-typed members through `json_extract` / `json_type`, with a type test and case access.

## Smaller changes

- The static `_migrating` `AsyncLocal` is gone; `ISerializer` gains span overloads (#461, #533).
- The writer-queue audit (#463, #535) found the `Lock`, `ReusedCommand` and HiLo items need no code change; the `Channel<T>` single-writer benchmark is commissioned as fisher#547.
- EF Core 10 is the floor for `Fisher.EntityFrameworkCore` on both frameworks (#467, #539).
- Compliance: `JasperFx.Events.ComplianceTests` 3.0.0 ships 65 suites and Fisher enrolls all 65, 811 tests, with `ProjectionStepThroughCompliance` new; 3041 tests on `net10.0` and 3068 on `net11.0` (the 27 extra are the union tests) are green ([HANDOFF.md](https://github.com/JasperFx/fisher/blob/main/HANDOFF.md)).

## Known gaps in this alpha

- `GateSideEffectsBehindPriorVersion` is on by default from JasperFx 3.0 (jasperfx#1075). Its effect on an existing Fisher file is not yet measured; the [migration guide](https://fisher.jasperfx.net/migration-guide) marks the entry pending.
- The closed-shape document storage adoption, the `Channel<T>` writer-queue decision and `Guid.TryParse` on text ids are follow-ups (fisher#546, fisher#547, and the Weasel issues weasel#809 to #811).
- The Native AOT consumer smoke runs on GitHub's runners, not on the local gate; it is green on JasperFx 3.0.1.

Upgrading from 1.x: [Upgrading from Fisher 1 to Fisher 2](https://fisher.jasperfx.net/migration-guide).
