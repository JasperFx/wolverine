Marten 10.0.0-alpha.1 is the Marten half of the Critter Stack's .NET 11 release train: it targets `net10.0` and `net11.0`, drops `net9.0`, and moves to JasperFx 3.0.0, Weasel 10.0.0-alpha.1 and Npgsql 10. It is a pre-release: the shared lifts it adopts are still settling across Marten, Polecat and Fisher, the packages depend on pre-release Weasel, and two breaking changes already decided for 10.0 (marten#5861, marten#5863) are not in this alpha yet.

## Platform

- **Target frameworks `net10.0;net11.0`, `net9.0` dropped** (#5728, #5849). An application still on .NET 9 stays on Marten 9. On `net11.0` Marten references the `Microsoft.Extensions.*` 11.0.0-rc.3 packages that JasperFx 3.0's `net11.0` build depends on; an application on 11.x avoids NU1605 by referencing them too.
- **JasperFx 3.0.0 and Weasel 10.0.0-alpha.1** (#5849), including `Weasel.EntityFrameworkCore` 10.0.0-alpha.1. A 2.x JasperFx or a 9.x Weasel does not restore beside Marten 10.
- **Npgsql 10.0.3** and its NodaTime, Json.NET and NetTopologySuite plugins; `Npgsql.EntityFrameworkCore.PostgreSQL` and EF Core 10.0.0 for `Marten.EntityFrameworkCore` (#5849).
- **Dependency majors** (#5736, #5859): Roslyn 5.9, `Microsoft.Extensions.DependencyInjection.Abstractions` and `Logging.Abstractions` 10, Confluent.Kafka 2.16, OpenTelemetry 1.20, Alba 9.0.0-rc.3, NetTopologySuite 2.6, Newtonsoft.Json 13.0.4; the unused `Microsoft.AspNetCore.SignalR` 1.1.0 pin is gone.
- **Test projects on xunit.v3 4.0.2 and Microsoft Testing Platform 2** (#5849, #5859). Build: `Pack --version/--feed`, `TakeLocalUpstream`, the net9-only CI legs on net10 (#5727, #5848); NuGet.Frameworks 7.9.0 so Nuke's project parse works under the .NET 11 SDKs (#5870, #5873).

## Breaking changes

- **Synchronous connection access is gone** (#5729, #5855). `IConnectionLifetime` loses `Execute`, `ExecuteReader(NpgsqlCommand)` and `ExecuteReader(NpgsqlBatch)`; `QuerySession.ExecuteReader(NpgsqlBatch)` is deleted; `IDiagnostics.GetPostgresVersion()` is replaced by `GetPostgresVersionAsync(CancellationToken)`. Synchronous LINQ operators (`ToList`, `First`, `Count`, enumeration and the rest) throw `NotSupportedException` as they have since Marten 9. The remaining synchronous session surface (`IQuerySession.Connection`, `IDocumentSession.BeginTransaction()`, the synchronous `Serializable` session factories, synchronous `Dispose()`) is still present in this alpha; its deletion is marten#5861 (see Known gaps).
- **`StreamLockedException` is `JasperFx.Events.StreamLockedException`** (#5734, #5858). It derives from `JasperFx.ConcurrencyException`, not `MartenException`, so `catch (ConcurrencyException)` now also catches a lock timeout and `catch (MartenException)` no longer sees one. Shared with Polecat so Wolverine.Http maps both to one `409 Conflict`.
- **Marten throws the shared `JasperFx.Events` exception types directly** (#5847, #5865): `ExistingStreamIdCollisionException`, `NonExistentStreamException`, `UnknownEventTypeException`, `EventDeserializationFailureException`, `JasperFx.BadLinqExpressionException`, and `ArchivedStreamException` for an append to an archived stream (previously a generic `InvalidStreamOperationException`). Marten's own copies are deleted; none derive from `MartenException`; some message text changed to the shared wording. The obsolete, never-thrown `Marten.Exceptions.ApplyEventException` is removed.
- **Recompile against Marten 10** (#5733, #5857, #5766, #5853): `Marten.ITransactionParticipant` is now `Weasel.Storage.ITransactionParticipant<NpgsqlConnection, NpgsqlTransaction>` (same method signatures); `OpenTelemetryOptions` derives from JasperFx's `OpenTelemetryOptions<IChangeSet>` and Marten emits on the one process-wide `Marten` `ActivitySource`; `MartenActivator` derives from JasperFx's `StoreActivator` (a database that failed to migrate under `ContinueOnFailures` skips its seeders and rolling-partition pass, a cancelled startup is no longer logged as a failed migration); the `IReadOnlyEventStoreOptions` properties lost their setters; `Marten.Services.VersionTracker` and `Marten.Events.Dcb.TagValueStringifier` are deleted.
- **Default flips, with `StoreOptions.RestoreV9Defaults()` as the single opt-out** (#5762, #5850):
  - `EnableExtendedProgressionTracking` is on (#5763, #5851): the daemon writes `heartbeat`, `agent_status`, `pause_reason`, `running_on_node` and the `failure_*` columns of `mt_event_progression`. No DDL on a database migrated by 9.31 or later; the unused `mt_mark_event_progression_extended` function leaves the schema.
  - The side-effect gate (`GateSideEffectsBehindPriorVersion`, jasperfx#1075) is on from JasperFx 3.0; `RestoreV9Defaults()` turns it off for every registered projection (#5868, #5875).
  - `UseExclusiveLockOnConcurrentAppends` stays `false` in this alpha. The measurement under optimistic-concurrency contention (#5764, #5854: exclusive won all 12 interleaved pairs on throughput and left zero sequence gaps) led to the decision to flip it in 10.0; that flip is marten#5863 and is not shipped here.
- **Schema change: the cheap event-store objects are always created** (#5765, #5852). `mt_events.is_skipped`, the `correlation_id`, `causation_id`, `headers` and `user_name` columns, the `mt_high_water_skips` table and `mt_mark_progression_with_skip` function exist whatever the flags say, so two stores sharing a schema with different settings stop dropping each other's objects (#5309). The flags still govern behavior only. Tenant partitioning, fillfactor and the DCB `hstore` column stay conditional.

## Shared with Polecat and Fisher

- **Event lifts** (#5732, #5864): the event registry helpers (masking rules, binary serializer registry, alias and dotnet-name caches, tag registration), DCB `EventBoundary<T>` and `Tags`, masking and compaction bases, projection step-through (`RunProjectionAsync` and friends forward to `Projections.StepThrough`, the reflective `Apply` replay is gone), the aggregate write-cache session, the event operations base (`EventOperationsBase` owns every `StartStream`, `Append`, `FetchForWriting` and `WriteToAggregate` overload) and the public scoped subscription wrapper now come from `JasperFx.Events`. The write-cache adoption fixes three inline-cache bugs proved red-then-green: a stale aggregate served after an `Apply` that returns a new instance, an aggregate stored at fetch time before the decision, and a failed commit leaving its entry in the cache. `ProjectionStepThroughCompliance` is enrolled.
- **Storage lifts** (#5733, #5857): OTel base, `StoreActivator`, the generic transaction participant, `StorageCastingSelector`, `QueuedSqlOperation` and `DirtyTrackingSweep`. Deliberately kept Marten's: `Internal.VersionTracker` (throws on an id-type mismatch), the batch executor, `IChangeSet`, and the serializer (the Weasel System.Text.Json base is not a base-class swap).
- **Exceptions** (#5847, #5865): see Breaking changes.
- **Union-typed properties and events** (#5735, #5856), `net11.0` only: a document member or an event may be a C# 15 union; an appended union is recorded as its active case and `Apply(TUnion)` projections see every case. LINQ reaches a union member through `.Value` with a type test, a cast and `== null`; Marten refuses with `BadLinqExpressionException` a type no case is, indistinguishable cases, a nested case, ordering or grouping by the union, a union inside a child-collection predicate, the Newtonsoft serializer and a patch path through a case.

## Smaller changes

- .NET 11 corrected: the Newtonsoft reader parses fractional tokens as `decimal` so decimals stop losing precision (#5876, #5877); the dynamic-document decimal test tolerates .NET 11's double-to-decimal conversion (#5867, #5872); `Marten.AspNetCore.Testing` fixtures use a `WebApplicationBuilder` entrypoint for ASP.NET Core 11 (#5866, #5871).
- `UseListenNotifyForEventAppends` and `UseExclusiveLockOnConcurrentAppends` are documented for the first time; the rebuilding page's side-effect gate section matches JasperFx 3.0 (#5766, #5853; #5764, #5854).
- `EventSourcingIntro` and the docs `FreightShipping` samples move to `net10.0` (#5849).
- Local gate: a per-checkout lane database tag (#5874). The gate is green on master 18c62d9b1: every suite on `net10.0` and `net11.0`, multi-host and the AOT runtime smoke.

## Known gaps in this alpha

Open issues in the 10.0 milestone:

- marten#5861: delete the remaining synchronous session surface; every synchronous LINQ operator names the async operator in its `NotSupportedException`. Decided, not started.
- marten#5863: `UseExclusiveLockOnConcurrentAppends` defaults to `true`, with its `RestoreV9Defaults()` line and migration-guide row. Decided, not started.
- marten#5862: async HiLo id assignment, once Weasel ships `HiloSequenceBase.NextLongAsync` (weasel#808).
- marten#5869: `LinqTests` fails 232 `where_clauses` rows on `net11.0` under the 4-lane local gate but passes alone; the lane clash is not found.
- marten#5791: gap liveness probe should let an integration register advisory lock ids whose idle-in-transaction holders are never gap reservers.
- marten#5788: `Store()` on an `IRevisioned` document ignores its `Version`, so a stale writer silently wins.
- marten#5476, #5471, #5472, #5480: the shared exception types shipped in #5865 and #5858; the issues are still open.
- marten#5731: `JsonbPayload`, PostGIS `StringStream`, pooled `bdata`, `Queryable.FullJoin`, narrower IL2026/IL3050 suppressions. Not started.
- marten#5730: daemon command `Prepare`/`MaxAutoPrepare`, `EventTracing` `HasListeners` guard, frozen `ProviderGraph`, `ValueTask` postprocess, LISTEN wakeup channel. Not started.
- marten#5733: the serializer base and the closed-shape document storage family are left for after the Weasel bases are public; the rest shipped in #5857.
- marten#5729: the fully async RLS applier and async HiLo are the part left out of #5855.
- marten#5736, #5737, #5728, #5727, #5762, #5763, #5766: the work shipped (#5859, #5860, #5849, #5848, #5850, #5851, #5853); the issues are still open for the guide's remaining rows and the milestone sweep.
- `docs/support-policy.md` still says Marten 9 targets `net9.0` and `net10.0`; the Marten 10 row is not there yet.

Upgrading from 9.x: [Marten 10 migration guide](https://martendb.io/migration-guide#key-changes-in-10-0-0).
