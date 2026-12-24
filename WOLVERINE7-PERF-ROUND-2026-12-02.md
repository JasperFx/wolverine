# Wolverine 7 pre-GA performance round (wolverine#6093), run 2026-12-04

Box: M5 Max, 18 cores, macOS 26.4.1. CritterStackScalability branch `perf-after-lane-alphas` (lanes at 2cc4400; harness
fixes committed after). Lanes:
- `ga-before` = Wolverine 6.67.0 / JasperFx 2.102.0 / Marten 9.58.0 / Polecat 5.49.0 / Fisher 1.28.0 / Npgsql 9.0.4 / .NET 10.0.14 (nuget.org).
- `ga-main` = Wolverine origin/main 2efca34dd (7.0.0-rc.5 + 43: #6141-#6165, #6160, CI switch #6159), packed locally as
  7.0.0-perf6093.1 / JasperFx 3.20.1 / Marten, Polecat, Fisher rc.4 / Npgsql 11.0.0 / .NET 11.0.0. Main pins exactly these
  store and JasperFx versions, so only Wolverine differs from `ga-after` (rc.4 from nuget.org, built and smoke-tested, not
  measured in the round). Asked for by the release-train session in place of rc.4.
- Diagnostics: `ga-before-net11` (6.67.0 packages on .NET 11, splits the runtime from Wolverine 7), `bis-<prerelease>` (each
  7.0 prerelease from nuget.org on its own JasperFx floor), and per-commit packs for `git bisect`.

Every harness sets `TypeLoadMode.Dynamic` explicitly. Round: `perf-round.sh`, 3 rounds, lanes interleaved and the order
flipped each round, `docker compose down -v` before every run, medians. 01:17-12:34 under `caffeinate -dimsu`.

Conditions, honestly: `BTLEServer` held one core all day (both lanes equally). The lid was closed from 05:29, so round 3
ran in clamshell DarkWake: Docker stalled twice for ~2.5 h between units (no measurement in flight), and the measured
units agree with rounds 1-2 within a few percent (plain, http, Marten/Polecat append, micro Plain/FanOut8), so round 3 is
kept. The diagnostics after the round shared the box with other sessions' test suites (AlertTests, SignalRTests,
DlqTests, Polecat.LinqTests, compiler bursts); each run logs the top three CPU users, and those numbers are A/Bs
interleaved within minutes, not absolutes. The idle dotnet processes on the box (Rider/ReSharperHost, MSBuild nodes,
VBCSCompiler, HelpDesk.Api and HelpDesk.Notifications `dotnet run`) never showed in a reset's top-CPU line.

## 1. Headline: 6.67.0 vs main

Main is faster than 6.67.0 on 24 of 27 invoke shapes (16 callers), mostly by +35% to +65%; HTTP +2-4%; Marten and Polecat
persistence +2% to +16% in caller throughput; transports flat; Wolverine cold start 8% faster. Three things came from
Wolverine and have issues:

| issue | what | size |
|---|---|---|
| **#6176** | PostgreSQL inbox partitioning (7.0 default, #5519) makes durable local queues fall behind | inbox e2e p50 1.2 ms -> 1.3-1.6 s, outbox 1.4 ms -> 2.1 s; up to 20% unhandled 90 s after the window |
| #6177 | Cancellation shards (74acfad9a, the 11/13 C1 experiment) | single-caller local publish 10-13x slower; plain/graph -11-13% vs its parent under load; buys fanout +49%, send-local +64% |
| #6178 | GH-5962 put `PersistOutgoingBeforeCompletionAsync` on the hot path (option off) | plain InvokeAsync 24 -> 48 B |

## 2. wolverine-invoke (16 callers, 5 s + 20 s, 3 rounds, medians; handled/s for local-queue shapes)

```
shape               6.67.0      main        Δ      alloc B/op  note
async                3517k     5335k   +51.7%     104 ->    48  spread 4%
cascade              2842k     2913k    +2.5%    1339 ->  1245  handled/s; spread 7%   (caller ops -14%, see 4)
compound             2785k     2247k   -19.3%    1450 ->  1367  handled/s; spread 8%   (runtime, see 4)
context              3612k     5276k   +46.0%      27 ->    48  spread 2%
deep-middleware      3510k     5260k   +49.9%     104 ->    48  spread 1%
fanout               1312k     2474k   +88.5%    9348 ->  9609  handled/s; spread 19%
graph                3449k     3524k    +2.2%     386 ->   340  handled/s; spread 17%
headers              3493k     4861k   +39.1%     240 ->   264  spread 5%
middleware           3550k     5236k   +47.5%      24 ->    48  spread 1%
plain                3574k     5413k   +51.5%      24 ->    48  spread 2%
publish-local        1462k     2408k   +64.7%     769 ->   812  handled/s; spread 19%
publish-stub         3767k     5549k   +47.3%      56 ->    56  spread 8%
queued               3546k     5191k   +46.4%      24 ->    48  spread 2%
remote-grpc           110k       87k   -20.7%   21034 -> 20437  spread 47%  (.NET 11, see 4)
remote-tcp             6.3       8.1   +28.6%   14306 -> 15278  spread 63%  (250 ms batch timeout; noise)
reply                3460k     5077k   +46.7%     216 ->   152  spread 2%
retry                  66k       70k    +6.1%   16432 -> 13321  spread 5%
saga                 2374k     2296k    -3.3%    1176 ->  1280  handled/s; spread 3%
schedule             1975k     1983k    +0.4%    2530 ->  2541  spread 23%
send-local           1484k     2395k   +61.4%     765 ->   812  handled/s; spread 6%
send-stub            3721k     5508k   +48.0%      56 ->    56  spread 12%
sequential           3601k     5233k   +45.3%      24 ->    48  spread 2%
service              3564k     5242k   +47.1%     129 ->    72  spread 3%
stream               3589k     4850k   +35.1%    1248 ->  1200  spread 2%
tenant               3461k     5029k   +45.3%     248 ->   280  spread 1%
timeout              3551k     5244k   +47.7%      24 ->    48  spread 2%
valuetask            3496k     5339k   +52.7%     104 ->    48  spread 3%
main faster than 6.67.0 on 24/27 shapes
```

The +24 B on plain/context/middleware/queued/sequential/timeout is #6178.

## 3. wolverine-micro (BenchmarkDotNet ShortRun, one caller, 3 rounds)

| benchmark | 6.67.0 | main | |
|---|---:|---:|---|
| Plain | 152 ns / 24 B | 134 ns / 48 B | -12% time, +24 B (#6178) |
| Async / ValueTask | 176 ns / 104 B | 139 ns / 48 B | -21% |
| Reply | 229 ns / 216 B | 178 ns / 152 B | -22% |
| Cascade | 11.0 us / 2143 B | 7.7 us / 1842 B | -29% |
| Compound | 11.6 us / 2248 B | 7.7 us / 1965 B | -34% |
| Graph | 3.1 us | 2.1 us | -34% |
| **FanOut8** | 3.2 us / 9.7 KB | **44 us** / 13 KB | **13x (#6177)** |
| **PublishToLocalQueue** | 244 ns / 741 B | **3.2 us** / 1062 B | **13x (#6177)** |
| Publish/SendToStub | 162-166 ns | 143-150 ns | -10% |
| ScheduleLocal | 2.7-2.9 us | 2.5-2.7 us | -7% |
| Envelope serialize/deserialize 64K | 7.6-16 us | 11-22 us | +34-43%: .NET 11, as on 11/13 (small envelopes flat) |
| WriteBodyLarge64K STJ | 10 us | 14 us | +34%: .NET 11 System.Text.Json |
| ReadBody Newtonsoft | 26 / 183 us | 21 / 120 us | -21% / -35% |

## 4. Where the slowdowns come from

| shape / benchmark | 6.67 net10 | 6.67 net11 | main net11 | verdict |
|---|---:|---:|---:|---|
| compound caller ops | 1,740k | 1,501k | 1,439k | .NET 11 runtime (-14%); Wolverine -4% on ops, +9% on handled/s |
| compound handled/s | 2,865k | 2,636k | 2,877k | main = 6.67 on net10 |
| cascade caller ops | 1,763k | 1,554k | 1,331k | runtime -12%, Wolverine -14% more (part of it the shards, #6177) |
| cascade handled/s | 2,875k | 2,724k | 2,661k | -2% Wolverine |
| remote-grpc | | | | .NET 11 (-11% on 11/13); main's three runs 87k / 104k / 63k, the 63k one in DarkWake |
| FanOut8 / PublishToLocalQueue | 3.2 us / 244 ns | | 44 us / 3.2 us | Wolverine: 74acfad9a (bisected, #6177) |
| Plain +24 B | 24 B | | 48 B | Wolverine: f726019d9 (bisected, #6178) |
| Marten/Postgres durable inbox e2e | 1.2 ms | | 1.4 s | Wolverine default: EnableInboxPartitioning (#6176) |

Bisect trail (micro, published prereleases, each on its own JasperFx floor, 2 interleaved passes):

```
               Plain ns/B   FanOut8 ns      PublishToLocalQueue ns
alpha.2        128-130/24   3227-3232       203-242
alpha.3        130-137/24   39659-41690     1813-2107     <- local publish step
beta.1 .. rc.1        /24   34806-47689     1794-3045
rc.2 .. main          /48   33772-47312     1404-2946     <- +24 B step
alpha.2 on JasperFx 3.8.0:  FanOut8 2760-2882, PubLocal 223  (so not JasperFx)
rc.1 on JasperFx 3.20.0:    Plain 24 B                     (so not JasperFx)
git bisect alpha.2..alpha.3 (FanOut8 > 10 us = bad): first bad 74acfad9a, parent 8a2089e53 3.3 us
git bisect rc.1..rc.2 (Plain > 24 B = bad): first bad f726019d9 (GH-5962)
```

Two bisect traps worth knowing for next time: the user NuGet config's `packageSourceMapping` is exhaustive (nuget.org and
`~/code/local-nuget` only), so a scratch feed is silently ignored, and NuGet then resolves the next-higher prerelease
(`7.0.0-perf.1`, the 11/13 experiment) with only an NU1603 warning. The first bisect measured that package at every
step and was thrown away; the step script now refuses to measure unless `deps.json` names the exact packed version.

## 5. Persistence (3 rounds; caller ops/s; e2e = publish to far handler)

| store / shape | 6.67.0 | main | Δ | note |
|---|---:|---:|---:|---|
| Marten start-trip / append / read | 6.0k / 5.6k / 26k | 6.5k / 6.1k / 27k | +8% / +8% / +4% | |
| Marten outbox-document | 8.1k | 8.9k | +9% | drain 9 s -> 27 s, e2e 1.6 s -> 30 s (#6176) |
| Marten outbox / inbox | 13k / 13k | 14k / 14k | +8% / +13% | **e2e p50 1.4 ms -> 2.1 s / 1.3 ms -> 1.3 s; 35% unhandled at the 90 s drain timeout** (#6176) |
| Marten saga | 3.8k | 4.2k | +10% | |
| Marten scheduled | 17k | 12k | -30% | but 6.67.0 delivered only 2,200 of ~330k within the drain window and main delivered all (likely #6002's ScheduledJobMaxBatchesPerPoll and #5519's durable scheduled messages; not split); allocation 4.3 -> 8.5 KB/op |
| Polecat (all shapes) | | | +2% to +16% | inbox/outbox drain 40-60 s on both lanes; no regression |
| Fisher read | 165k | 88k | -47% | Fisher 2 rc.4 itself (Marten +4%, Polecat +8% on the same shape); not filed against Wolverine |
| Fisher inbox/outbox/scheduled | | | | SQLite with 16 writers: both lanes miss the drain timeout, and 6.67.0 crashed twice (`database is locked` in `StoreIncomingAsync`, scheduled shape, rounds 2 and 3). Not comparable |

Inbox split on PostgreSQL (2 interleaved reps each, inbox shape, fresh container per run):

| configuration | handled / published | drain | e2e p50 |
|---|---:|---:|---:|
| 6.67.0 Marten / PostgreSQL store | 100% / 100% | 0 s | 1.2 ms / 1.2-1.3 ms |
| main Marten / PostgreSQL store | 81-100% / 84-100% | 28-90 s / 68-90 s | 1.36-1.55 s / 1.41-1.42 s |
| main, `EnableInboxPartitioning = false` | 100% | 0 s | 1.0-1.4 ms |
| main, `RestoreV6Defaults()` | 100% | 0 s | 1.0 ms |
| main, `MessageIdentity.IdOnly` | 85-100% | 57-90 s | 1.25-1.44 s |

`pg_stat_activity` sampled at 200 ms (details in #6176): with partitioning on, `TryClaimIncomingAsync`'s claim CTE and
mark-as-handled's extra `DELETE ... exists (...)` are the two most frequent active statements; with it off neither
appears. The PostgreSQL-store persistence unit itself crashed on both lanes in the round (a harness bug: the
aggregate handlers were discovered without an event store); fixed after the round, and the inbox split above is the
PostgreSQL-store data.

## 6. HTTP, transports, cold start

- **HTTP** (Kestrel, 32 workers): +2-4% req/s on every endpoint, cascade/enqueue -2.6%. Allocations +11-15% everywhere
  including the plain Minimal API control, so ASP.NET Core 11, not Wolverine.
- **Transports** (rate-controlled latency): RabbitMQ and Kafka at 2,000/s, PostgreSQL queue at 500/s, consumed rate flat
  (+-0.4%). Kafka e2e p50 32 -> 27 ms, publish CPU/op -43%, alloc -23%. PostgreSQL queue: both lanes deliver ~79/s and
  leave ~12k undelivered at 500/s (same on both).
- **Cold start** (30 runs x 3): Wolverine build 97 -> 51 ms, process wall 624 -> 574 ms (-8%); wolverine-http -4%,
  wolverine-marten -3% (start +11%); Polecat store build 37 -> 65 ms (Polecat 6, not Wolverine).

## 7. Not covered

- The KafkaPerfRig dead-letter-recovery check (optional).
- SQL Server and SQLite as message-store-only persistence (harness supports them now).
- The 6.67.0 vs rc.4 comparison as such: rc.4 is built (`ga-after`) but the round ran on main at the release-train
  session's request.

Results (gitignored, on the box): `results/rounds/20261204-0117/` (round), `results/ga-diag-20261204/` (inbox split,
pgprofile), `results/ga-bisect-20261204/` (micro bisect, cts-ab, compound-split), `results/rounds/20261202-1145-PARTIAL-STOPPED/`
(the stopped 12/02 attempt; not data).
