# Cold storage vs. stream compaction: study, 2026-11-18

Stoat node `cold-storage-vs-compaction-study` (plan `critter-stack-net11`, unrealized, not claimed, no issue).
A study only: no code, no PR, nothing posted on GitHub. erdtsieck is a large client, so nothing here goes out
until Jeremy has read it.

**What I read**

- marten#5703 (overview), #5706 (proposal, plus erdtsieck's acceptance criteria of 11-16), #6048 (docs, open),
  #6049 (closed by PR #6077), #6050 (closed by PR #6065), polecat#1051, CritterWatch#1686, jasperfx#1211.
- PR marten#5710 at head `1cbfe87a4` (22 commits, last push 11-17 13:17, a master merge plus a lint fix), and
  Jeremy's three review comments (10-23, 10-26, 11-17 02:10).
- Marten `origin/master` at `940a0a58a` (Marten 10.0.0-alpha.4, JasperFx 3.7.1, Weasel 10.0.0-alpha.10).
- JasperFx `origin/main` at `245627f9`.
- The earlier note `~/code/marten-design-notes/COLD-STORAGE-VS-COMPACTION.md` (11-16). It still holds, and I do
  not repeat its side-by-side tables here. This report updates it for what landed on master since, and adds the
  conflict picture.
- A trial merge of `origin/master` into the PR head, in a throwaway worktree (since removed).

**One thing to know first:** Jeremy's 11-17 comment on #5710 already says, in public, that cold storage should not be
built on compaction, that the API stays, and that it goes into Marten 10.0 as experimental. erdtsieck merged
master eleven hours later but did not touch the two blocking gaps. Nothing in this study argues for reversing
that answer. What has changed is that master moved under the PR, and two of the new master features are fold
paths that #5710 does not know about.

---

## 1. Short answer

**Cold storage should not be a compaction mode. Merge #5710 with changes (option B below).**

- Compaction keeps a summary of one aggregate type and drops the history on purpose. Cold storage keeps the whole
  history and folds it for every projection, with today's upcasters. The two features only overlap where both
  delete a prefix of a stream from `mt_events`.
- Of #5710's 2,509 production lines, about **40 duplicate code that is now on master**: the tag-row delete CTEs
  (about 12 lines) and the async-shard lag guard (about 25 lines). Both can be reused cheaply without changing the
  design. Nothing else in compaction is reusable: the per-request archiver, the fold to `T` and the `Compacted<T>`
  fast-forward are exactly the parts erdtsieck can't use.
- A re-base on compaction would change shared JasperFx contracts (Marten, Polecat, Fisher, CritterWatch). It would
  also lose criterion 8 (500 streams per statement, 512 databases) and the raw payloads that let upcasters run at
  read time. Its read side would still be #5710's read side under another name. That is 1.5 to 3 weeks for a worse
  result.
- The real work is the **rebase**. It conflicts in 14 files, about 1,050 conflict lines, 10 of the files in
  the fetch plans that the aggregate write cache (#5225, #6086) rewrote on master. Fixing those
  conflicts is not mechanical. The write cache has a cold-storage hole of its own, described in §4.1.

---

## 2. How much of #5710 duplicates or could reuse compaction

| Concern | Compaction on master | #5710 | Verdict |
|---|---|---|---|
| **Selecting streams** | None in Marten: one stream per `CompactStreamAsync<T>` call (`EventStore.StreamCompacting.cs:39-81`). CritterWatch policies select with `QueryStreamStates` and `Version - CompactedVersion > N` (jasperfx `StreamQueryInput.cs:171`) | None: the application picks the streams (erdtsieck uses a service-date rule) and passes `(key, throughVersion)` pairs to `MarkStreamsCold` | Nothing to share. Selection is domain logic in both. The one shared piece is the stream-state query: JasperFx 3.6+ has `StreamState.ColdVersion` (jasperfx#1211, `StreamState.cs:112`), but Marten doesn't populate it yet (no `ColdVersion` in master's `src/Marten`), and #5710 doesn't populate it either. Add that in the merge. |
| **The move/delete** | `DeleteEventsOperation`, `delete … where seq_id = ANY(…)` after a .NET fold (`StreamCompacting.cs:364-411`), plus `ReplaceEventOperation` for the snapshot | One statement over `unnest(keys, versions)`, nothing deserialized (`MarkStreamColdOperation.cs:94-160`) | Different by design. Compaction needs the fold, and cold must not pay for one: 2.7bn events, and the PR measured 20 to 26 ms per 500 streams batched against about 360 ms unbatched. Keep both. |
| **Tag rows** | `EventTagRowDeletes.AppendCtes` (master `EventTagRowDeletes.cs:50-71`, #6049), used by compaction (`StreamCompacting.cs:380-392`) and the tombstone (`DeleteStreamOperation.cs:107`) | Its own copy of the same CTE loop (`MarkStreamColdOperation.cs:130-141`) | **Duplicate. Reuse.** The builder takes a caller-written `seqIdPredicate`, so the cold move can put its lag gate `(select shards from lagging) is null and t.seq_id in (…)` in that callback. About 12 lines go away. #6077's body already says "`MarkStreamColdOperation` … can use the builder when that lands". |
| **Daemon safety (lag guard)** | `ensureNoAsyncShardIsBehindAsync` (`StreamCompacting.cs:150-204`, #6050): a separate read before anything is queued; T's own single-stream projection is exempt; uses the tenant row when there is one, else the global row | In the statement: a `lagging` CTE over `ProgressionRowsToCheck()` (`MarkStreamColdOperation.cs:83-92, 116-128`); no exemption; tenant rows only under `UseTenantPartitionedEvents`, global otherwise | **Same rule, two implementations.** Keep the two execution forms: cold has to stay one round trip per batch, and compaction reads before it queues. Share the shard-name composition in one helper with an `exempt` parameter. The "tenant or global" choice differs on paper. In practice it is the same, because the daemon writes `{shard}:{tenant}` rows only per tenant. Make it one rule so the two can't drift. No exemption for cold is correct: a single-stream projection can't fast-forward over a cold boundary. |
| **Boundary on `mt_streams`** | `compacted_version`, NOT NULL, monotonic `greatest()` (`RecordCompactionWatermarkOperation`, `StreamCompacting.cs:318-362`) | `cold_version`, nullable, only when a cold store is configured, monotonic `greatest()` (`MarkStreamColdOperation.cs:147-149`) | Same pattern, different meaning. Keep two columns: there is still a row in `mt_events` at the compacted version, and there isn't one at the cold version. Reusing `compacted_version` would also change which streams the CritterWatch policies pick. |
| **Archived partitioning** | Not used. The delete is by `seq_id` across both partitions | Not used. The delete is by stream and version across both partitions | Nothing to share. `ArchiveStream` is the third, separate mechanism, and it is refused under `UseTenantPartitionedEvents`, so erdtsieck can't use it. **New:** Marten 10 now turns `UseArchivedStreamPartitioning` on by default, except under tenant-partitioned events (`787191659`). #5710 has never run with that default (see §4.5). |
| **Refusing on the other** | — | `assertNotColdAsync` refuses to compact a cold stream (PR `EventStore.StreamCompacting.cs:55-74`). It merges cleanly with the lag guard | Keep. Compact first and then move cold works with no extra code. The reverse order is refused, and that is the right asymmetry. |

**Total duplication:** about 40 of 2,509 production lines (1.5%), plus one shared column helper (`StreamState.ColdVersion`)
that is missing on both sides.

---

## 3. What "cold storage as a compaction mode" would look like, and what it costs erdtsieck

### The design

```csharp
// JasperFx: a reader joins the shared archiver contract, registered once per store, not per request
public interface IReadableEventsArchiver<TOperations> : IEventsArchiver<TOperations>
{
    IAsyncEnumerable<IEvent> ReadAsync(IQuerySession session, string streamKey, long throughVersion, CancellationToken token);
}
opts.Events.UseEventArchive(new ProvidedCareArchive());

// the move becomes a compaction "mode": no Compacted<T>, delete through Version, raise a readable boundary
await session.Events.CompactStreamAsync<ProvidedCare>(key, x =>
{
    x.Version = 5;
    x.Mode = CompactionMode.MoveToArchive;   // new on the shared StreamCompactingRequest<T>
});
```

Here is what it would take, with each item tied to the shared code:

1. `StreamCompactingExecution.ExecuteAsync` (jasperfx `StreamCompactingExecution.cs:39-86`) always folds to `T`, calls
   the archiver with deserialized `IEvent`s, then replaces the last event with `Compacted<T>`. A move mode has to
   skip the fold and the replace, so it shares only `DeleteEvents` and the watermark hook.
2. `StreamCompactingRequest<T>` is per stream and generic over an aggregate type (`StreamCompactingRequest.cs:71`).
   A batch of 500 streams has no `T`. That needs a new non-generic batch request, and at that point this is
   `MarkStreamsCold` in another namespace.
3. `IEventsArchiver.MaybeArchiveAsync` gets `IReadOnlyList<IEvent>` (`StreamCompactingRequest.cs:39`), so the
   events are deserialized and already upcast. To make the reader run today's upcasters, it has to store and return raw rows (type name, .NET type,
   `data`/`bdata`, headers, tags). That is `ColdEvent`.
4. The boundary column, the commit-time check (`AssertColdVersionsOperation`), the replay guard, `IgnoreColdStreams`,
   `ColdAggregationStart`, the raw reads and every fetch-plan change in #5710 would all still be needed, unchanged.
5. Shared contract churn: `IEventsArchiver<T>` is used by Marten, Polecat and Fisher, and CritterWatch compaction
   policies drive it. Each store would have to implement the reader or refuse it, and CritterWatch would have to
   tell a move-mode compaction apart from a summary.

### What it costs erdtsieck's API

| His API today (#5710) | As a compaction mode | Cost to him |
|---|---|---|
| `IColdEventStore.ReadAsync` returning `ColdEvent` (raw rows) | `IReadableEventsArchiver.ReadAsync` | A rename, if the reader keeps raw rows. If it returns `IEvent`, he loses read-time upcasting, which is criterion 1 |
| `TryLoadSnapshotAsync<TDoc>` (frozen document per projection) | Same member on the new reader | None |
| `ReadManyAsync` (hundreds of streams in one query, criterion 6) | Same member on the new reader | None |
| Copy with his own SQL (`insert … select from mt_events`), then `MarkStreamsCold(batch)` in one statement | The copy runs inside the archiver callback with deserialized objects, one stream per call | **Severe.** At 2.7bn events (74% of them cold candidates) and 512 databases, a .NET deserialize and re-serialize per event plus a round trip per stream is a different cost class. Criterion 8 is lost unless compaction grows a no-fold batch path, and then it is #5710 again |
| `ColdVersionOfAsync(streamAction)` for his session listener (criterion 2) | Unchanged | None |
| `IgnoreColdStreams()` (criterion 4) | Unchanged | None |
| `[Experimental("MARTEN001")]`, Marten-only extension methods | A shared JasperFx contract, which is no longer cheap to change | We lose the freedom to reshape it |

**Bottom line:** as a compaction mode, the only thing his API gains is a different registration name. He
loses the batch move and possibly the raw payloads, and we lose the experimental status.

---

## 4. Risks and gaps (current state, master `940a0a58a` vs PR `1cbfe87a4`)

Jeremy's rule from the 10-26 and 11-17 comments: **every operation that folds a stream includes the cold part or
refuses.** Four paths break it now. Two are the known blockers. Two are new on master since the PR's merge
base (`7bf6e2f93`).

### 4.1 New: the aggregate write cache folds onto a cached aggregate across a cold move (#5225, #6086)

`CacheAggregatesForWriting<T>()` now serves Live, Async and Inline fetches. Since #6086 that includes the
expected-version, batched and `FetchManyForWriting` forms, which Wolverine's aggregate handler workflow uses.
On a hit, the Live plan reads only `d.version > cachedVersion` (master `FetchLivePlan.ForUpdate.cs:73`). It
drops the cached aggregate only when the stream is archived or behind it (`:164`), or when the read came back
empty (`NeedsArchivalRefetch`, jasperfx `AggregateWriteCacheSession.cs:55`). The batched rule in
`CachedAggregateSql.WriteUsable` (`CachedAggregateSql.cs:26-67`) is the same.

The hole: say an aggregate is cached at version V, and another node then moves the stream cold through C > V.
The read returns warm events C+1..N, which is not empty, so the cache is "usable". The fold leaves out V+1..C.
That gives a **wrong aggregate on a write path, with no error**. On a cache hit the plan also doesn't read the
cold boundary, so the commit check (`RememberColdVersion` / `AssertColdVersionsOperation`) never sees the stream.

Fix (cheap, part of the rebase): add `cold_version` to the `select version, is_archived` statement the cache path
already runs (`FetchLivePlan.ForUpdate.cs:118`), treat `coalesce(cold_version, 0) > cachedVersion` as unusable, and
remember the cold version on a hit. Add the same predicate to `CachedAggregateSql.WriteUsable`. Do the same
on the Async and Inline plans.

### 4.2 New: per-identity rebuild and late-event recovery read `mt_events` only (#6071, #6007)

- `RebuildSingleStreamAsync<T>` (master `AdvancedOperations.cs:526`) and the daemon's `RebuildIdentityAsync` load
  the stream through `IdentityRebuildEventLoader` (`Daemon/Internals/IdentityRebuildEventLoader.cs:51-120`), which
  reads `mt_events` only.
- Late-event recovery calls the same rebuild automatically (`LateEventRecovery.cs:282`).
- On a cold stream it might still come out right. The rebuild clears the document and then re-folds from the
  first warm event, so #5710's `ColdAggregationStart` (hooked into `ProjectionStorage`'s missing-document load)
  might start from the cold part. Nobody has tested that. Path 3 of `RebuildSingleStreamAsync`
  (`AggregateStreamAsync`) does read the cold part once #5710 is merged.

What to do: add a test per path. If one is wrong, refuse it on a cold stream unless the projection ignores cold
streams. Add rows to the docs table.

### 4.3 Known blockers, still open on the PR head

1. **Natural-key `FetchForWriting`** folds `FetchStreamAsync`, which reads warm events only (master
   `FetchNaturalKeyPlan.cs:476, 543`). The PR doesn't touch that file. On a fully cold stream it returns a null
   aggregate with an append action at the stream's version, and it never records the cold version. Wolverine's
   `[WriteAggregate]` by natural key reaches this path.
2. **DCB tags.** `MarkStreamCold` deletes the tag rows (`MarkStreamColdOperation.cs:130-141`), so the tag queries
   no longer see cold events, and a consistency rule that spans a cold stream passes when it should fail.
   **New:** master now also keeps `mt_dcb_tag_version` (#6035), and archive, un-archive, `AssignTagWhere` and
   `DeleteSingleEventStreamAsync` all move tag versions (#6078, #6087). The cold move doesn't. A refusal is now
   clearly cheaper than doing it properly.

### 4.4 A hole shared by both lag guards: late events in a skipped high-water range (low probability)

Both guards treat "the shard's `last_seq_id` is at or past the highest deleted `seq_id`" as proof that the shard
processed the events. After a high-water skip (#6007), that isn't true. A transaction held past the cap can
commit an event with a `seq_id` the shard already moved past. Late-event recovery finds it by probing for up to
an hour (`ProjectionOptions.cs:93, 99`). If a compaction or a cold move deletes that event before the probe sees
it, it is never recorded, and multi-stream projections and subscriptions never see it. Late delivery to those is
10.1 work anyway.

For erdtsieck the odds are very low: he moves finished streams that are more than two years old. Both guards
could also refuse while an open skip in `mt_high_water_skips` (it now has `gaps` and `closed_at`) covers the range.
This one belongs to compaction as much as to #5710. It should be its own issue, not a #5710 blocker.

### 4.5 Defaults and interplay #5710 has never been tested against

- **Marten 10 default flips** (`787191659`). These are archived stream partitioning, strict stream identity, all
  event metadata, and event skipping, each on by default except under tenant-partitioned events. The PR's
  merge base predates them, so its 2,774 test lines have never run under them. erdtsieck's own store
  (tenant-partitioned) is unaffected, but every other user of cold storage would run with them.
- **`ArchiveStream` on a stream with a cold part.** The Live plan reads unarchived events only, so a fetch could
  fold the cold part plus nothing. This is untested. Simplest fix: refuse it, since erdtsieck can't use archiving
  anyway.
- **Paths that never reach cold events.** Event masking (#5642, restored in #6077), the stored-event rewrite
  (#5643) and `QueryAcrossAllDatabasesAsync` (`a90995366`, `6189d4f48`) all see `mt_events` only. None of them
  folds, so it's a row each in the "what does not read the cold part" table, not a refusal. Masking is worth a
  sentence: personal data in cold events is the application's job.

### 4.6 Async projections and subscriptions reading moved events (the #6050 family)

These are covered for the move itself. `MarkStreamCold` refuses while any async shard or subscription is behind,
in the same statement as the delete. Rebuilds, and projections that start from 0, are refused while any stream
is cold, unless the projection opts out (`ColdStreamReplayGuard`, wired in at `DocumentStore.EventStore.cs:324,
412, 634` and `EventLoader.cs:211` on the PR head). The leftovers are §4.2 and §4.4.

One minor point from the earlier note is still open: the replay guard's
`exists (… where cold_version is not null)` has no partial index.

### 4.7 Multi-tenancy

- Database per tenant and `ForTenant()` are settled (criterion 7). Marten's `ForTenant()` refuses a tenant in
  another database, so the parent's connection is the right one.
- `MarkStreamsCold` is per tenant session, and the lag rows are composed per tenant under
  `UseTenantPartitionedEvents`.
- The write cache key includes database and tenant (master `FetchLivePlan.cs`, `cacheKeyFor`), so §4.1's fix is
  per tenant too.
- No new tenancy risks.

### 4.8 The Polecat port (polecat#1051, milestone Polecat 6.0)

- **Re-basing on compaction would not make the port cheaper.** The read side lives in each store's fetch plans
  either way. The move would share only `StreamCompactingExecution`'s delete hook.
- **The move SQL can't be translated directly.** SQL Server has no data-modifying CTEs and no `unnest`, so
  `MarkStreamsCold` becomes a TVP or JSON input with `OUTPUT` and an `IF EXISTS … THROW` lag check.
- **`IgnoreColdStreams` is stored awkwardly.** It sits in a `ConditionalWeakTable` keyed on JasperFx's `AsyncOptions`
  (PR `ColdEventStorage.cs:148-166`), because `AsyncOptions` belongs to JasperFx. A real flag on `AsyncOptions`
  in JasperFx would serve both stores.
- **A shared compliance suite would help.** "Every fold includes the cold part or refuses" could be one suite in
  `JasperFx.Events.ComplianceTests`.
- **Don't lift `IColdEventStore` yet.** Moving it into JasperFx would make an experimental API a shared contract.

---

## 5. The conflict picture: #5710 vs master `940a0a58a`

Trial merge of `origin/master` into the PR head (merge base `7bf6e2f93`, 119 master commits since):
**14 conflicted files, about 1,050 lines inside conflict markers.** Every other file auto-merges, including
`EventStore.StreamCompacting.cs`, where #5710's cold refusal sits beside #6050's lag guard with no trouble.

| File | Hunks / lines in conflict | Master change it hits | How hard |
|---|---|---|---|
| `Events/Fetching/FetchLivePlan.ForUpdate.cs` | 7 / 204 | GH-5225 write cache (`7b1dccba4`), GH-6086 (`1d3789a49`) | **Hard.** Both sides replaced `ReadIntoStream` with their own read helper (`readAsync`/`buildStreamAsync` vs the baseline/`UnusableCachedAggregateException` path). Needs one helper that reads version, archived and cold together, plus §4.1 |
| `Events/Fetching/FetchLivePlan.cs` | 3 / 128 | GH-5225 | Hard, same reason (`LiveRead` and cold helpers vs `_cache` and `cacheKeyFor`) |
| `Events/Fetching/FetchAsyncPlan.ForUpdate.cs` | 7 / 129 | GH-6086, async fetch without the snapshot bracket (`02aa23eca`, merged via `c0a93a118`/`52500a7b3`) | **Hard.** The Async plan now reads events before the snapshot, and #5710's cold start (`startAsync`, PR `FetchAsyncPlan.cs:203-216`) assumes the old order |
| `Events/Fetching/FetchAsyncPlan.ExpectedVersion.cs` | 2 / 126 | GH-6086 (one handler now serves the expected-version and batched forms) | Hard |
| `Events/Fetching/FetchAsyncPlan.ForReading.cs` | 7 / 103 | `02aa23eca` | Medium |
| `Events/Fetching/FetchInlinedPlan.ExpectedVersion.cs` | 2 / 110 | GH-6086 | Medium to hard |
| `Events/Fetching/FetchLivePlan.ExpectedVersion.cs` | 3 / 99 | GH-6086 | Medium. The `StreamLockedException` mapping (Jeremy's review item 2) has to survive the merge |
| `Events/Fetching/FetchInlinedPlan.ForUpdate.cs` | 4 / 75 | GH-6086 | Medium |
| `Events/Fetching/FetchAsyncPlan.cs` | 2 / 11 | GH-6086 | Easy |
| `Services/BatchQuerying/BatchQueryItem.cs`, `IBatchQueryItem.cs` | 2 / 28 | #6034 `Fail()` (`fb145e8fb`) | Easy. Keep both #5710's `FinishAsync` (`IFinishesAfterTheReader`) and master's `Fail` |
| `Events/QueryEventStore.cs` | 1 / 6 | `SessionTenantScope` and `FromVersion` (`6189d4f48`) | Easy, but the raw multi-stream read has to keep the new tenant scope |
| `EventSourcingTests/FetchForWriting/fetch_for_writing_metrics.cs` | 1 / 27 | Marten 10 default flips (`787191659`: metrics on by default) | Easy. Keep the new test and the new default |
| `docs/.vitepress/config.mts` | 1 / 5 | Rewriting Stored Events page | Trivial |

The packages also moved: JasperFx 3.3.0 → 3.7.1 (write-cache contract, `StreamState.ColdVersion`) and Weasel
10.0.0-alpha.4 → alpha.10.

**Effort to resolve: about 1 to 1.5 agent-days for the fetch plans alone.** That includes re-running the 5799
stress matrix (it now has Live-with-write-cache shapes) and #5710's cold suites. The person resolving them needs to
know #6086's batched-cache SQL. That is why I'd have our side do it rather than ask erdtsieck to (decision 1).
`maintainerCanModify` is true on the PR, so a merge commit can go onto his branch and keep his authorship. Never
squash: that would take the authorship away from him.

---

## 6. Options, ranked

### A. Merge #5710 largely as is, after a rebase (conflict resolution only): **not recommended**

- About 1.5 to 2 days: conflicts, then the full local gate (`./build.sh LocalGate --framework all` under
  `stoat gate exec critter-stack-net11/gate-slot-marten`).
- It ships four known breaks of the fold-or-refuse rule: the write cache (§4.1, a wrong aggregate on a write
  path), natural-key fetches, DCB, and whatever §4.2 turns out to be.
- `[Experimental]` softens the API risk but not wrong data. It also contradicts what the 11-17 comment told
  erdtsieck were blockers.

### B. Merge with changes: **recommended**

About 3 to 5 agent-days plus Jeremy's review:

1. Resolve the conflicts as in §5, with the write cache made cold-aware (§4.1).
2. Natural-key fetch: prepend the cold part on the Live plan, as `FetchLivePlan` does. On Inline and Async,
   use `ColdAggregationStart` when the document is missing, and refuse otherwise.
3. DCB: refuse `UseColdEventStore` at startup when tag types are registered (decision 2).
4. Tests for per-identity rebuild and late-event recovery on a cold stream. Refuse if wrong (§4.2).
5. Reuse `EventTagRowDeletes` in `MarkStreamColdOperation`, and one shard-name helper for both lag guards (§2).
6. Fill `StreamState.ColdVersion` in Marten's stream-state query (jasperfx#1211 is already shipped in 3.6+).
7. Refuse `ArchiveStream` on a stream with a cold part, or test it (§4.5).
8. Re-run the cold suites under the Marten 10 defaults. Add the partial index `where cold_version is not null`.
9. Docs:
   - Add rows to "what does not read the cold part" for natural key (if refused), DCB, masking, the rewrite,
     `QueryAcrossAllDatabasesAsync` and the per-identity rebuild.
   - Add a test plus a sentence saying that compacting first and then moving cold works.
   - #6048 stays Jeremy's prose.
10. Separate issues, after Jeremy reads this: §4.4 (both lag guards and high-water skips), and the JasperFx
    `AsyncOptions` flag for `IgnoreColdStreams` (for the Polecat port).

### C. Re-base #5710 on compaction: **not recommended**

- 1.5 to 3 weeks.
- Shared JasperFx contract changes (`IEventsArchiver`, `StreamCompactingRequest<T>`, `StreamCompactingExecution`)
  with consequences for Polecat, Fisher and CritterWatch.
- Loses criterion 8 and possibly criterion 1 (§3).
- Keeps every read-side line of #5710.
- The fold rule gets harder: "prepend the archive unless `TDoc` has a `Compacted<TDoc>` at the boundary".
- It would also reverse what Jeremy told erdtsieck on 11-17.

---

## 7. Questions only Jeremy can decide

1. **Who rebases #5710: us or erdtsieck?** *Recommendation: us.* The conflicts come from our write-cache work, and
   the cold fix for the cache needs that knowledge. Push a merge commit onto his branch (allowed:
   `maintainerCanModify`), never squash, and tell him first in a comment so he doesn't push over it.
2. **DCB rule: refuse at startup, or refuse per move?** *Recommendation: refuse `UseColdEventStore` when tag types
   are registered.* A per-move refusal needs a tag lookup per batch. Doing it properly also means moving
   `mt_dcb_tag_version` the way #6078 does for archive. Ask erdtsieck whether he uses DCB tags at all. If he
   doesn't, the startup refusal costs nobody anything.
3. **Natural-key fetch on a cold stream: fold or refuse?** *Recommendation: fold on the Live plan, and start from the
   cold part or refuse on Inline/Async.* Wolverine's `[WriteAggregate]` by natural key is a real path.
4. **The write cache with a cold store: make the cache cold-aware, or refuse the combination?** *Recommendation:
   cold-aware.* It is one more column on a statement that already runs, plus one predicate. erdtsieck's
   Wolverine handlers are exactly the users the cache is for.
5. **Milestone.** The 11-17 comment says Marten 10.0, experimental. *Recommendation: keep 10.0.* The column is
   additive and only exists when a cold store is configured. Move the Polecat port (polecat#1051) from 6.0 to
   6.1, since no Polecat user has asked for it. That is an exception to the "Marten 10 enhancement also lands in
   Polecat 6" rule, so it is Jeremy's call.
6. **The high-water-skip hole in both lag guards (§4.4): file it now (it needs a public issue), or wait?**
   *Recommendation: file it as a compaction-and-cold issue after this is read, not as a #5710 blocker.*
7. **What to tell erdtsieck, and when.** Nothing from this report has been posted. *Recommendation:* tell him the
   decision is unchanged and list the new items (the write cache, the per-identity rebuild, the Marten 10
   defaults, `ArchiveStream`) with the two known blockers. Then either decision 1 (we rebase) or a request that
   he does.

---

## Evidence index

- Master `940a0a58a`:
  - `src/Marten/Events/EventStore.StreamCompacting.cs` (39-81 entry points, 121-134 fold plus guard call,
    150-204 lag guard, 318-362 watermark, 364-411 delete)
  - `src/Marten/Events/Operations/EventTagRowDeletes.cs` (24-71)
  - `src/Marten/Events/Fetching/FetchLivePlan.ForUpdate.cs` (73, 118, 164, 176)
  - `src/Marten/Events/Fetching/CachedAggregateSql.cs` (26-67)
  - `src/Marten/Events/Fetching/FetchNaturalKeyPlan.cs` (476, 543)
  - `src/Marten/Events/Daemon/Internals/IdentityRebuildEventLoader.cs` (51-120)
  - `src/Marten/Events/Daemon/HighWater/LateEventRecovery.cs` (282)
  - `src/Marten/AdvancedOperations.cs` (484-528)
  - `src/Marten/Events/Projections/ProjectionOptions.cs` (93, 99)
- PR head `1cbfe87a4`:
  - `src/Marten/Events/Operations/MarkStreamColdOperation.cs` (83-92, 94-160, 130-141, 200-250)
  - `src/Marten/Events/Cold/IColdEventStore.cs`
  - `src/Marten/Events/Cold/ColdEventStorage.cs` (148-166)
  - `src/Marten/Events/Cold/ColdStreamReplayGuard.cs`
  - `src/Marten/Events/Cold/ColdAggregationStart.cs`
  - `src/Marten/Events/Fetching/FetchLivePlan.cs` (70-178)
  - `src/Marten/Events/Fetching/FetchAsyncPlan.cs` (203-216)
  - `src/Marten/Events/EventStore.StreamCompacting.cs` (55-74)
  - `docs/events/cold-storage.md` (201-214)
- JasperFx `245627f9`:
  - `src/JasperFx.Events/Protected/StreamCompactingExecution.cs` (39-185)
  - `src/JasperFx.Events/Protected/StreamCompactingRequest.cs` (15-41, 71-133)
  - `src/JasperFx.Events/StreamState.cs` (102-112)
  - `src/JasperFx.Events/Fetching/AggregateWriteCacheSession.cs` (55)
  - `src/JasperFx.Events/CommandLine/StreamQueryInput.cs` (171)
- PRs: #6065 (closed #6050: compaction lag guard), #6077 (closed #6049: `EventTagRowDeletes`). Commits `7b1dccba4`
  (GH-5225), `1d3789a49` (GH-6086), `787191659` (Marten 10 defaults).
