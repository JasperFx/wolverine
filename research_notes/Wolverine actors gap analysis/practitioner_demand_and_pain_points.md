# Practitioner demand and pain points in actor frameworks (Orleans, Akka.NET, Akka/Pekko, Proto.Actor, Dapr Actors, OTP, Durable Objects, Temporal/Restate)

Evidence labels used throughout:

- **[DOC]** maintainer documentation or guidance, read in full from the fetched page.
- **[CASE]** first-party engineering post or vendor-published case study, read in full.
- **[VENDOR]** vendor positioning or marketing claim (not independently verified).
- **[ANECDOTE]** individual report (GitHub issue/discussion, forum).
- **[SNIPPET]** seen only in a search-result summary; the page itself was not fetched. Treat as (unverified) until re-read.

Research date: 2026-12-23. About 40 search/fetch calls were made. Hacker News, Reddit and Stack Overflow searches returned almost nothing usable (see Gaps in each section); community sentiment in these notes is therefore thin and mostly comes from GitHub and maintainer posts.

---

## 1. Which features do production case studies say were essential, and at what scale?

### Takeaway
The capabilities that case studies credit are consistently the same four: a stable identity that routes any message to the single owner of the state, single-threaded ownership that removes locks, automatic recovery of that owner on another node, and passivation/timers. Supervision trees, streams and cross-actor transactions are almost never the headline; the published numbers are about concurrent entities and fan-out, and the hardest production problems were hot single actors, not the count of actors.

### Cited Findings
- **[DOC]** Orleans positions itself for "hundreds, millions, billions, and even trillions" of loosely coupled entities where only a subset is active, entities "small enough to be single-threaded", and an *interactive* workload ("request-response, start/monitor/complete"). It lists as unsuitable: shared memory, a small number of large entities, global coordination, and long-running operations (batch jobs), with the caveat "may be a fit". — [Orleans best practices, updated 2026-03-30](https://learn.microsoft.com/en-us/dotnet/orleans/resources/best-practices)
- **[SNIPPET]** Halo 4 services were built on Azure + Orleans; Halo 4 went from 0 to 1 million users on day 1 and 4 million in the first week (figures from Caitie McCaffrey's SREcon15 slides). A 343 Industries engineer is quoted that Orleans let them build and run "dozens of services" with a relatively small team. No grain counts or per-grain throughput were found. — [Microsoft Research blog](https://www.microsoft.com/en-us/research/blog/orleans-simplifies-development-scalable-apps-cloud/); [SREcon15 slides](https://usenix.org/sites/default/files/conference/protected-files/srecon15_slides_mccaffrey.pdf)
- **[CASE]** Discord, July 2017: nearly 5 million concurrent users, millions of events per second; one GenServer per connected session and one per guild. What broke was (a) guild processes falling behind their mailboxes at up to 30,000 concurrent users per guild, (b) `send/2` costing 30-70 µs so one large-guild publish took 900 ms to 2.1 s, (c) about 5 million session processes stampeding roughly ten guild-registry processes, with timed-out requests retried until the VM ran out of memory and outages cascaded. Fixes were custom libraries: Manifold (fan-out batching per node), FastGlobal (read-only shared data, lookups 0.3 µs), Semaphore (callers refuse to call when the callee is overloaded). Discord rejected a circuit breaker for this case. — [How Discord Scaled Elixir to 5,000,000 Concurrent Users](https://discord.com/blog/how-discord-scaled-elixir-to-5-000-000-concurrent-users)
- **[CASE]** Discord, October 2023: single guilds grew from tens of thousands to nearly two million concurrent users (Midjourney: over 10 million members, over 1 million online). Techniques: passive sessions (about 90% of user-guild connections in large servers were passive, making fan-out about 90% cheaper); relays that each handle up to 15,000 sessions so one guild can use several processes; member data in ETS so *other processes can read it without going through the guild process*; worker processes for expensive iterations; worker-based handoff of multi-GB state while the old guild keeps running. Per-actor observability they needed: repeated stack-trace sampling of one process (about 1,000 samples 100 ms apart), per-message-type timing in the guild event loop (count, min/max/avg, total), per-process memory sizing, and GC tracing. Lesson stated: optimising for high per-call duration, not just total time, mattered most for responsiveness. — [Maxjourney: Pushing Discord's Limits](https://discord.com/blog/maxjourney-pushing-discords-limits-with-a-million-plus-online-users-in-a-single-server)
- **[SNIPPET]** Later Discord figures: 11 million concurrent users (2019, Rust NIF work) and more than 12 million concurrent users with more than 26 million WebSocket events per second to clients (elixir-lang.org case study, 2020). — [elixir-lang.org case study](https://elixir-lang.org/blog/2020/10/08/real-time-communication-at-scale-with-elixir-at-discord/)
- **[CASE]** Luware Nimbus on Akka.NET (Petabridge case study, published 2026-05-13): millions of calling minutes per month, over 1,000 customers, 24/7. Essential features named: cluster sharding (a deterministic identity so webhook callbacks reach the owning call-session actor on any node), event sourcing/persistence (recover on another node after a pod dies), single-owner state (removes distributed locks), `Become` behaviour switching, passivation and scheduled messages (dead-call detection). Supervision is not mentioned. What they replaced: distributed locking, a custom solution, and Dapr "did not fully solve the problem". Tracing (Phobos) was called essential for diagnosing failures across nodes. They rejected Orleans because it "felt like it was getting stale" (quote attributed to Jason Shave) and chose Akka.NET for direct access to the authors. No actor/node/throughput numbers given. — [Luware Akka.NET case study](https://petabridge.com/blog/luware-akkadotnet-case-study/)
- **[DOC]** Cloudflare Agents (each agent is one Durable Object): "tens of millions or more" concurrent agents per account, 10 GB state per agent, 8 MB per row/value, 30 s CPU per invocation (resets per request/message/scheduled task), unlimited wall-clock per step. — [Cloudflare Agents limits](https://developers.cloudflare.com/agents/platform/limits/)
- **[DOC]** Durable Objects: documented soft limit of about 1,000 requests per second per object, not guaranteed; the guidance is to load-test and shard by `ceil(peak req/s for one unit / target req/s per shard)`. — [Rules of Durable Objects](https://developers.cloudflare.com/durable-objects/best-practices/rules-of-durable-objects/)
- **[VENDOR]** Dapr: Schréder manages "millions" of street lights with actors; actors number "in the thousands per process". — [Diagrid, Understanding Dapr Actors, 2025-12-08](https://www.diagrid.io/blog/understanding-dapr-actors-for-scalable-workflows-and-ai-agents)
- **[SNIPPET]** Dapr's own actor-activation performance test (v1.13 docs, Java SDK): about 500 qps, p90 about 3 ms, p99 about 6.2 ms, sidecar limited to 0.5 vCPU with mTLS. — [Dapr perf: actors activation](https://v1-13-1.docs.dapr.io/operations/performance-and-scalability/perf-actors-activation)
- **[SNIPPET]** Live Tech Games used Orleans to absorb demand spikes during the 2022 World Cup. — [Microsoft customer story](https://www.microsoft.com/en/customers/story/1660597148686808572-live-tech-games-azure-gaming-fifa-world-cup-uk)

### Inferences
- The "identity + single owner + recover elsewhere + passivate" core that Wolverine already has is exactly what Luware, Dapr and Orleans material credit. Wolverine's baseline covers the most-cited value.
- The production stories that involve real pain are all about **one hot actor** (Discord guild, DO single-object limit, Orleans "bottleneck grains"). The remedies are: reads that bypass the mailbox (ETS, `[ReadOnly]`), offloading fan-out to helpers, caller-side load shedding, and moving large state while the old instance keeps serving. That ranks Wolverine's gaps "no read from the in-memory copy / no read-only handlers", "no per-actor back pressure" and "cannot move one actor" above supervision, streams and transactions.
- Per-actor observability (what is this one actor doing, per-message-type timings, mailbox depth) is called essential in both Discord and Luware; it is a demand signal even though it is not on the Wolverine gap list as given.
- Orleans' own doc describes the workload as request-response. A virtual-actor product without a cheap request/reply answered by the live actor is missing the default interaction style of that audience.

### Gaps
- Could not extract the Orleans technical report (MSR-TR-2014-41) text: the PDF downloaded but no PDF text tool is installed on this machine. Halo presence/statistics grain counts, requests per second and the paper's "cache hit rate over 90%" context are therefore (unverified). The file is at the tool-results path noted by WebFetch if someone wants to read it.
- No fetched numbers for PlayFab, Xbox, Azure services on Orleans, Tesla/LinkedIn/PayPal on Akka, DigiOutsource, or WhatsApp. Those names are widely cited but nothing was confirmed in a fetched source here.
- No Proto.Actor production case study was found.

---

## 2. Recurring pain points in issues, discussions and maintainer posts

### Takeaway
The best-documented pains are reentrancy deadlocks from request/reply cycles, hot/bottleneck actors, at-most-once delivery plus missed reminder ticks, duplicate activations during failures, hard version upgrades and serialization compatibility, and state that is lost because it was only in memory. For most of these the evidence is the maintainers' own documentation and roadmap, which is stronger than forum anecdote.

### Cited Findings

**Reentrancy and deadlocks**
- **[DOC]** Orleans: grains are non-reentrant by default; "Deadlock can occur due to call cycles" (self-call, A→B→A, A→B→C→A); "Timeouts are used to automatically break deadlocks." — [Orleans best practices](https://learn.microsoft.com/en-us/dotnet/orleans/resources/best-practices)
- **[DOC]** Orleans: "Often, it's difficult to write code that is cycle-free and guaranteed not to deadlock." The doc shows two grains calling each other deadlocking non-deterministically and ending in a timeout exception. Reentrancy carries a warning box: incorrect use "can lead to race conditions, state corruption, or subtle bugs". Five escape hatches exist: `[Reentrant]`, `[AlwaysInterleave]`, `[ReadOnly]`, `[MayInterleave]` predicate, and call-site `AllowCallChainReentrancy()`. — [Orleans request scheduling, updated 2026-03-11](https://learn.microsoft.com/en-us/dotnet/orleans/grains/request-scheduling)
- **[DOC]** Petabridge (Aaron Stannard, 2024-12-08): request/response is an "inherently blocking communication pattern"; making Ask the norm spreads blocking so groups of actors wait on each other; the post says this is a common Orleans problem and relatively rare in Akka.NET. — [Why IActorRef.Tell Doesn't Return a Task](https://petabridge.com/blog/actorref-tell-ask/)
- **[SNIPPET]** Dapr: without reentrancy the runtime locks on all actor requests; reentrancy is opt-in per actor type with a max stack depth; the runtime times out calls to interrupt possible deadlocks. — [Dapr actor reentrancy](https://docs.dapr.io/developing-applications/building-blocks/actors/actor-reentrancy)

**Duplicate activations / split brain**
- **[ANECDOTE/maintainer]** dotnet/orleans #2428 "Support for stronger single-activation guarantee", opened 2016-11-21 by Sergey Bykov: Orleans can briefly violate single activation during failures because it favours availability. In 2022 Reuben Bond said storage writes already guarantee one winner and it was "not currently top-of-mind". Closed as implemented 2026-10-11 via a strongly consistent in-cluster grain directory (`AddDistributedGrainDirectory`, marked experimental ORLEANSEXP003). 15 comments, about 11 reactions. — [dotnet/orleans#2428](https://github.com/dotnet/orleans/issues/2428)

**Reminders: scalability and missed ticks**
- **[DOC]** Orleans: reminder definitions are stored but individual occurrences are not, so "if the cluster is down when a specific reminder tick is due, it will be missed". "You shouldn't use reminders for high-frequency timers; their period should be measured in minutes, hours, or days." Recommended pattern for fine-grained durable timing: a reminder every five minutes that re-arms a local timer. — [Orleans timers and reminders, updated 2026-06-29](https://learn.microsoft.com/en-us/dotnet/orleans/grains/timers-and-reminders)
- **[VENDOR]** Dapr moved actor reminders out of the actor state store into a dedicated Scheduler service (Jobs API in 1.14, reminders default to Scheduler in 1.15) "improving their reliability and scalability". The Scheduler brings its own operations burden: 3-node embedded etcd, the 1 GB default storage is "insufficient for most production workloads" (start at 16 Gi), SSD needed, OOM kills and eviction disrupt all scheduled work, backups required. — [Diagrid, Tuning Dapr Scheduler for Production, 2025-05-19](https://www.diagrid.io/blog/tuning-dapr-scheduler-for-production)
- **[SNIPPET]** Before the Scheduler, Dapr needed reminder partitioning for high reminder counts (partitions can be increased, never decreased); dapr/dapr#6517 reported a memory leak with actor timers. — [Dapr reminder partitioning](https://docs.dapr.io/developing-applications/building-blocks/actors/howto-actors-partitioning); [dapr/dapr#6517](https://github.com/dapr/dapr/issues/6517)
- **[DOC]** Durable Objects alarms: do not repeat (must reschedule), "may fire more than once" so handlers must be idempotent. — [Rules of Durable Objects](https://developers.cloudflare.com/durable-objects/best-practices/rules-of-durable-objects/)

**Hot actors / bottleneck actors**
- **[DOC]** Orleans: "Avoid bottleneck grains. Single coordinator/Registry/Monitor. Do staged aggregation if required." — [Orleans best practices](https://learn.microsoft.com/en-us/dotnet/orleans/resources/best-practices)
- **[DOC]** Durable Objects: do not route everything through one global object; about 1,000 req/s soft limit; holding `blockConcurrencyWhile()` for 5 ms caps an object at roughly 200 req/s. — [Rules of Durable Objects](https://developers.cloudflare.com/durable-objects/best-practices/rules-of-durable-objects/)
- **[VENDOR]** Dapr: single-threaded processing makes hot endpoints a bottleneck; long computation or external I/O blocks other calls to the same actor and should move to background services or queues. — [Diagrid, Understanding Dapr Actors](https://www.diagrid.io/blog/understanding-dapr-actors-for-scalable-workflows-and-ai-agents)
- **[CASE]** Discord: see section 1; the registry stampede shows the "bottleneck registry" failure in production. — [Discord 2017](https://discord.com/blog/how-discord-scaled-elixir-to-5-000-000-concurrent-users)

**Large state**
- **[DOC]** Orleans Azure Table provider: 64 KB limit per cell, a community extension raises it to 1 MB; "Optimal throughput is achieved by using multiple smaller grains rather than a few larger grains." — [Orleans best practices](https://learn.microsoft.com/en-us/dotnet/orleans/resources/best-practices)
- **[VENDOR]** Dapr: "Large state inflates latency, and every state write is a remote call." — [Diagrid, Understanding Dapr Actors](https://www.diagrid.io/blog/understanding-dapr-actors-for-scalable-workflows-and-ai-agents)
- **[CASE]** Discord moved multi-GB guild state between processes with background workers because a naive handoff stalled the guild for minutes. — [Maxjourney](https://discord.com/blog/maxjourney-pushing-discords-limits-with-a-million-plus-online-users-in-a-single-server)

**Rolling upgrades and serialization versioning**
- **[SNIPPET]** Orleans migration guide: a rolling upgrade to Orleans 7.0 "isn't possible"; deploy a new cluster and decommission the old. The Orleans 10 guide says rolling upgrades from 7.x to 10.0 are not recommended. Serialization docs: changing parameter order or renaming fields breaks compatibility with running nodes and with stored state. — [Orleans migration guide](https://learn.microsoft.com/dotnet/orleans/migration-guide); [Orleans serialization](https://learn.microsoft.com/dotnet/orleans/host/configuration-guide/serialization)
- **[ANECDOTE, SNIPPET]** dotnet/orleans discussion #8457: a production system was slower after moving from 3.4 to 7.1 and silos needed restarting after about six hours. — [dotnet/orleans discussion #8457](https://github.com/dotnet/orleans/discussions/8457)
- **[DOC]** Durable Objects: objects shut down on code updates and runtime deploys, with no shutdown hooks; "Write progress incrementally rather than at the end." — [Rules of Durable Objects](https://developers.cloudflare.com/durable-objects/best-practices/rules-of-durable-objects/)

**Rebalancing, placement and cold start**
- **[DOC]** Orleans: "activated grains are not rebalanced when a new silo is added to the cluster" (historical default). — [Orleans best practices](https://learn.microsoft.com/en-us/dotnet/orleans/resources/best-practices)
- **[SNIPPET]** Orleans has since added exactly the missing pieces: activation repartitioning that co-locates grains by observed communication (experimental in 8.2, listed as stable in 9.x), ResourceOptimized placement as the default in 9.2, live grain migration, and memory-based activation shedding in 9.x (polls every 5 s, starts shedding at 80% memory, targets 75%). A community package, OrleansContrib.ActivationShedding (2021), existed before the built-in feature. — [Orleans activation collection](https://learn.microsoft.com/dotnet/orleans/host/configuration-guide/activation-collection); [What's new in Orleans 8](https://devblogs.microsoft.com/dotnet/whats-new-in-orleans-8/); [dotnet/orleans releases](https://github.com/dotnet/orleans/releases); [OrleansContrib.ActivationShedding](https://www.github.com/oising/OrleansContrib.ActivationShedding)
- **[SNIPPET, third-party]** Dapr: if the placement service is unavailable, actors cannot be activated or redistributed; uneven distribution creates hot nodes; rolling updates cause placement churn. A Microsoft Q&A thread reports Dapr errors during Container Apps scaling. — [oneuptime on Dapr placement rebalancing](https://oneuptime.com/blog/post/2026-03-31-dapr-placement-rebalancing/view); [Microsoft Q&A](https://learn.microsoft.com/en-us/answers/questions/5488454/container-apps-dapr-errors-during-scaling)

**Delivery guarantees and retries**
- **[DOC]** Orleans: "each message is delivered at-most-once"; "It is the responsibility of the caller to retry"; common practice is end-to-end retry from the client; storage failures are not retried by the built-in providers. — [Orleans best practices](https://learn.microsoft.com/en-us/dotnet/orleans/resources/best-practices)

**Blocking, long-running work, async confusion (Akka.NET)**
- **[DOC]** Petabridge's seven stumbling blocks (2015-09-07): treating actors as procedural async/await; over-reliance on DI; ActorSelection instead of IActorRef; long-running work inside Receive (blocks system messages too); huge messages over remoting; alarm at Disassociated log noise; mutable messages. — [Top 7 Akka.NET stumbling blocks](https://petabridge.com/blog/top-7-akkadotnet-stumbling-blocks/)

**Streams reliability**
- **[ANECDOTE, SNIPPET]** An Orleans 2.0.x report that implicit stream subscriptions stopped being delivered for one grain (Redis provider, no confirmed root cause); a separate repro suspects explicit subscriptions are silently dropped when they match an implicit one. Docs: delivery guarantee depends on the stream provider (at-most-once or at-least-once). — [lightrun mirror of the Orleans issue](https://lightrun.com/answers/dotnet-orleans-implicit-stream-subscriptions-seem-to-stop-being-called-after-some-time); [Orleans streaming APIs](https://learn.microsoft.com/dotnet/orleans/streaming/streams-programming-apis)

**Licensing**
- **[SNIPPET]** Lightbend moved Akka 2.7+ from Apache 2.0 to BSL 1.1 in September 2022 (production use needs a commercial licence; code reverts to open source after a 3-year change date). Apache Pekko (fork of Akka 2.6) released 1.0 on 2023-07-13. SoftwareMill describes three responses: move to Pekko, buy a subscription, or move to "a different, simpler tech stack". GetYourGuide reported a mostly mechanical migration with a config-naming snag. Restate's server is also BSL (SDKs MIT). — [InfoQ, Akka no longer open source](https://www.infoq.com/news/2022/09/akka-no-longer-open-source/); [SoftwareMill](https://softwaremill.com/what-to-do-with-your-end-of-life-akka/); [GetYourGuide](https://careers.getyourguide.com/posts/getyourguides-clickstream-data-collector-a-move-from-akka-to-pekko); [Thoughtworks Radar, Restate](https://www.thoughtworks.com/radar/platforms/restate)

### Inferences
- Mapping to Wolverine's gap list by strength of evidence:
  - **Request/reply deadlock**: the single most documented design hazard in Orleans and Dapr; both ship multiple mitigations and a timeout. Wolverine having the hazard with no mitigation is the gap most likely to bite the Orleans-migrating audience.
  - **Read-only/concurrent handlers**: Orleans has first-class `[ReadOnly]`/`[AlwaysInterleave]`; Discord built ETS side-reads for the same reason. Strong signal.
  - **Hot actor / back pressure**: universal. Discord's Semaphore (caller refuses when callee is saturated) is the concrete pattern.
  - **Memory-pressure eviction and load-aware placement / moving one actor**: Orleans shipped all three between 8.2 and 9.2 after a community package filled the hole, which is evidence of sustained demand at scale. Medium-high.
  - **Duplicate activation**: Orleans lived with it for ten years by leaning on storage etags. Wolverine's durable-first, write-every-message design already gives the "storage picks one winner" property; this is a relative strength to state, not a gap.
  - **Missed reminder ticks / reminder scalability**: both Orleans and Dapr have weak spots here (missed ticks; a whole new control-plane service). Durable, database-backed reminders are a place Wolverine can claim to be better, provided it publishes numbers.
  - **Streams**: little demand evidence, some reliability complaints. Low priority.
  - **Supervision**: absent from every case study read. Low priority outside the Akka/OTP audience.
- Rolling upgrades and serialization versioning are a top complaint and are not on Wolverine's gap list; Wolverine's state-in-database model should make rolling deploys easier, which is worth testing and documenting.

### Gaps
- No usable Hacker News, Reddit (r/dotnet, r/elixir, r/scala) or Stack Overflow threads surfaced; two targeted searches returned only Microsoft pages. Community sentiment on "debugging individual actors", "testing difficulty" and "cold start after deploy" is therefore not evidenced here beyond the Discord and Luware posts.
- No fetched evidence on Akka.NET remember-entities or shard-rebalance storms, or on Proto.Actor issues.
- No direct, fetched complaint about Dapr sidecar latency; only Dapr's own benchmark and the Luware remark that Dapr "did not fully solve the problem".

---

## 3. How often, and for what, teams use ask vs tell, read-only calls, in-memory actors, streams, supervision, transactions, timers vs reminders

### Takeaway
Usage splits by lineage: virtual-actor users (Orleans, Dapr, Durable Objects) live on request/reply and need interleaving controls to survive it, while Akka/OTP users default to one-way messages and treat ask as an edge-of-system tool. Both camps use volatile timers for short periods and durable reminders only for coarse ones. No source gives usage percentages.

### Cited Findings
- **[DOC]** Orleans describes its fit as interactive "request-response" workloads; its whole API is awaited method calls. — [Orleans best practices](https://learn.microsoft.com/en-us/dotnet/orleans/resources/best-practices)
- **[DOC]** Petabridge: `Ask<T>` "shouldn't be the default" but is fine at the boundary, for example from ASP.NET Core controllers. Measured cost: roughly 500k msg/s for Ask versus 7-8 million msg/s for Tell (Petabridge's own numbers, in-process). Tell also makes "one request, a stream of replies" simple. — [Petabridge Tell vs Ask](https://petabridge.com/blog/actorref-tell-ask/)
- **[DOC]** Orleans read-only calls: marking methods `[ReadOnly]` "can significantly improve your app's performance"; `[AlwaysInterleave]` example turns 30 s of serial calls into about 10 s. — [Orleans request scheduling](https://learn.microsoft.com/en-us/dotnet/orleans/grains/request-scheduling)
- **[DOC]** Orleans advice on reentrant vs non-reentrant: for complex code, "a larger number of non-reentrant grains, even if slightly less efficient overall, might save you significant trouble in debugging non-obvious interleaving issues." — [Orleans request scheduling](https://learn.microsoft.com/en-us/dotnet/orleans/grains/request-scheduling)
- **[DOC]** Orleans chatty-call guidance: "Avoid chatty communication between grains"; "Highly chatty grains may be better combined as a single grain." — [Orleans best practices](https://learn.microsoft.com/en-us/dotnet/orleans/resources/best-practices)
- **[DOC]** In-memory-only state: Orleans `MemoryStorage` is "only for debugging and unit testing", but grains with no persistent state at all, and `[StatelessWorker]` grains (for functional operations such as decryption/decompression and local staged aggregation), are first-class. — [Orleans best practices](https://learn.microsoft.com/en-us/dotnet/orleans/resources/best-practices)
- **[DOC]** Durable Objects: in-memory class properties are a cache only; "Persist important state to SQLite first." — [Rules of Durable Objects](https://developers.cloudflare.com/durable-objects/best-practices/rules-of-durable-objects/)
- **[DOC]** Timers vs reminders, Orleans: use timers when it is acceptable that they stop on deactivation/failure and the resolution is seconds to minutes; use reminders when behaviour must survive failures and the period is minutes, hours or days; combine them when both are needed. Orleans 8.2 changed timer callbacks to *not* interleave by default and added `KeepAlive` so a timer can hold the activation in memory. — [Orleans timers and reminders](https://learn.microsoft.com/en-us/dotnet/orleans/grains/timers-and-reminders)
- **[VENDOR]** Dapr describes the same split: timers are ephemeral and tied to the in-memory lifetime, reminders are durable. — [Diagrid, Understanding Dapr Actors](https://www.diagrid.io/blog/understanding-dapr-actors-for-scalable-workflows-and-ai-agents)
- **[VENDOR]** Dapr guidance on actors versus workflows: use actors for many independent stateful entities; for orchestration, "in nearly all cases Dapr workflows are better and certainly easier to use". Long actor-to-actor call chains are called out as creating tight coupling. — [Diagrid, Understanding Dapr Actors](https://www.diagrid.io/blog/understanding-dapr-actors-for-scalable-workflows-and-ai-agents)
- **[CASE]** Supervision: not mentioned in the Luware case study's list of essential features; Discord's posts discuss overload protection, not supervisor trees. — [Luware](https://petabridge.com/blog/luware-akkadotnet-case-study/); [Discord 2017](https://discord.com/blog/how-discord-scaled-elixir-to-5-000-000-concurrent-users)
- **[SNIPPET]** Streams: Orleans offers streams and broadcast channels; implicit subscriptions are limited to one per namespace with no unsubscribe. — [Orleans streaming APIs](https://learn.microsoft.com/dotnet/orleans/streaming/streams-programming-apis)

### Inferences
- For a .NET audience arriving from Orleans or Dapr, **request/reply is the norm and must be safe**: answered from the live actor, with a timeout, and with a documented way to avoid cycles (read-only calls that bypass the mailbox are the cheapest high-value form).
- For an audience arriving from Akka.NET, Wolverine's message-first, tell-style model is already the recommended default; they will ask for `Become`-style behaviour switching, scheduled self-messages and tracing before they ask for ask.
- **Volatile timers are heavily relied on** (every framework documents them as the tool for sub-minute periodic work, with reminders reserved for coarse periods). Wolverine having only durable reminders forces a database round trip for something every competitor does in memory. High-value, low-cost gap.
- **Stateless/in-memory-only actors** are a mainstream documented use (Orleans stateless workers, cache grains, Akka plain actors). The demand is real, but the durable-first positioning means this is an opt-in mode, not a default.
- Cross-actor transactions: nothing in the material read shows practitioners relying on them; Orleans guidance instead says to avoid global coordination.

### Gaps
- No quantitative data on the ratio of ask to tell, the share of grains using `[ReadOnly]`, stream adoption, or Orleans transaction adoption. Any ranking here is from guidance emphasis, not measurement.
- Dapr's official "when to use actors" checklist was not located on docs.dapr.io; the guidance above is from Diagrid (Dapr's main vendor).

---

## 4. Write patterns for hot actors and accepted data-loss windows

### Takeaway
Every framework except Durable Objects leaves write timing to the developer and documents a spectrum: write at the end of each call, write on a timer (explicitly trading consistency), or journal events with periodic snapshots. Durable Objects is the outlier that makes write-per-turn cheap through automatic coalescing and "output gates", so callers never see an unpersisted confirmation.

### Cited Findings
- **[DOC]** Orleans: "Typically, grains call `State.WriteStateAsync()` at the end of grain method"; "A timer is an alternative method to write updates periodically. The timer allows the application to determine the amount of 'eventual consistency'/statelessness allowed. Timing (immediate/none/minutes) can also be controlled." A storage provider "could try to batch Writes". Failed writes surface to the caller as a broken promise and are not retried by built-in providers. — [Orleans best practices](https://learn.microsoft.com/en-us/dotnet/orleans/resources/best-practices)
- **[DOC]** Durable Objects: storage writes with no intervening `await` are coalesced into one atomic implicit transaction; output gates hold outgoing responses until pending writes are durable; input gates block new events during storage operations; guidance is to write progress incrementally because eviction can happen at any time with no shutdown hook. — [Rules of Durable Objects](https://developers.cloudflare.com/durable-objects/best-practices/rules-of-durable-objects/)
- **[SNIPPET]** Akka/Pekko persistence: event-sourced actors snapshot every N events or on a predicate (docs example uses 100 events); recovery loads the latest snapshot and replays later events. — [Pekko persistence snapshots](https://pekko.apache.org/docs/pekko/2.0/typed/persistence-snapshot.html)
- **[CASE]** Luware uses event sourcing so a call-session actor can be rebuilt on another node by replaying its journal. — [Luware](https://petabridge.com/blog/luware-akkadotnet-case-study/)
- **[VENDOR]** Dapr: "every state write is a remote call" and large state inflates latency; actors can deactivate or move at any time so important data must be persisted and logic idempotent. — [Diagrid, Understanding Dapr Actors](https://www.diagrid.io/blog/understanding-dapr-actors-for-scalable-workflows-and-ai-agents)
- **[VENDOR]** Restate claims Replit Agent runs "thousands of durable steps, each persisting in milliseconds" after moving from Temporal. — [Restate vs Temporal, updated 2026-11-09](https://www.restate.dev/vs/temporal)
- **[CASE]** Discord keeps guild state in memory (ETS plus process heap) and rebuilds on failure; in the 2017 incident presence services crashed and "rebuilt within minutes". — [Discord 2017](https://discord.com/blog/how-discord-scaled-elixir-to-5-000-000-concurrent-users)

### Inferences
- Orleans' maintainers explicitly bless timer-based (write-behind) persistence and describe it as the application choosing its own consistency window. That is direct evidence that write-behind is an expected capability, and the framing ("you decide how much eventual consistency") is the way the trade-off is signalled: by an explicit opt-in, not a default.
- The Durable Objects design shows a second way to cut write cost without a loss window: coalesce all writes in a turn into one transaction and hold replies until it commits. Wolverine's transactional outbox per message is already close to this; the remaining cost is one commit per message. Batching several queued messages for the same actor into one commit would reduce writes with **no** data-loss window and fits "durable-first" better than a timer.
- So two distinct extensions, with different risk: (a) group commit across a mailbox batch (safe), (b) opt-in write-behind with a stated maximum loss window (matches Orleans practice; needs loud signalling).
- Event sourcing with snapshots is what Akka-lineage users expect; Wolverine already has this path through Marten aggregates, which is worth stating in comparisons.

### Gaps
- No source quantified an accepted loss window (for example "we flush every N seconds") for a named production system.
- No fetched Orleans issue or discussion about storage cost from write-per-call; the search found nothing specific.

---

## 5. AI agent and LLM workloads, 2025-2026: what they ask of the actor layer

### Takeaway
Three of the agent stacks are literally actor products (Cloudflare Agents on Durable Objects, Dapr Agents on Dapr actors via workflows, Akka Agents on Akka actors). What they take from the actor layer is per-session identity and state, a held-open client connection for streaming, scheduling/wake-up, long waits without burning compute, and scale-to-zero. Microsoft Agent Framework was **not** found to be built on Orleans.

### Cited Findings
- **[DOC]** Cloudflare Agents: one agent = one Durable Object; the `Agent` class gives state management, WebSockets, scheduling and RPC; limits are 30 s CPU per invocation but unlimited wall-clock per step ("steps can wait on databases or LLM responses"), 10 GB state per agent, tens of millions of concurrent agents. — [Cloudflare Agents limits](https://developers.cloudflare.com/agents/platform/limits/)
- **[DOC]** Durable Objects WebSocket hibernation: the object sleeps while sockets stay open and wakes on a message; per-connection state must be saved with `serializeAttachment()`. Non-storage I/O such as `fetch()` (an LLM call) lets other requests interleave, so check-and-set is needed around it. — [Rules of Durable Objects](https://developers.cloudflare.com/durable-objects/best-practices/rules-of-durable-objects/)
- **[SNIPPET]** Agent state is persisted automatically (a `cf_agents_state` SQL table); scheduling uses DO alarms; max WebSocket message raised from 1 MiB to 32 MiB. — [Cloudflare Agent class docs](https://developers.cloudflare.com/agents/runtime/lifecycle/agent-class/)
- **[VENDOR]** Dapr Agents are built on Dapr Workflow, which is built on actors: each workflow instance is a "workflow actor" with an event-sourced history, each activity a short-lived "activity actor". Claims: thousands of agents on a single core with double-digit-millisecond latency when scaling from zero; unused agents are reclaimed but keep their state. Yaron Schneider (via InfoQ): agents as actors "can scale to the millions". — [Diagrid, Understanding Dapr Actors](https://www.diagrid.io/blog/understanding-dapr-actors-for-scalable-workflows-and-ai-agents); [Why Dapr Agents](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-why/); [InfoQ, Dapr Agents, 2025-03](https://infoq.com/news/2025/03/dapr-agents)
- **[VENDOR, SNIPPET]** Akka Agentic Platform (2025): Orchestration, Agents, Memory, Streaming. The Agent component "automatically manages session memory" (user messages, tool interactions and responses saved automatically as durable event history that survives restarts), with long-term memory shareable across agents and sessions; built on the actor model. — [Announcing the Akka Agentic Platform](https://akka.io/blog/announcing-akkas-agentic-ai-release); [Akka Agent component](https://akka.io/blog/introducing-akkas-new-agent-component)
- **[SNIPPET]** Microsoft Agent Framework (announced 2025-10-01): the AutoGen migration guide says Agent Framework focuses on single-process composition with distributed execution planned; AutoGen had an experimental distributed runtime. No evidence found that either ships on Orleans. Community posts do build agents as Orleans grains. — [From AutoGen migration guide](https://learn.microsoft.com/agent-framework/migration-guide/from-autogen); [Introducing Microsoft Agent Framework](https://devblogs.microsoft.com/foundry/introducing-microsoft-agent-framework-the-open-source-engine-for-agentic-ai-apps/); [community Orleans agents post](https://dev.to/sreeni5018/building-stateful-ai-agents-at-scale-with-microsoft-orleans-4n14)
- **[VENDOR]** Restate: Virtual Objects (stateful entities with built-in concurrency control) alongside workflows; reports Replit Agent moved from Temporal to Restate. Thoughtworks moved both Restate and Temporal to "Trial" in April 2025. — [Restate vs Temporal](https://www.restate.dev/vs/temporal); [Thoughtworks Radar](https://www.thoughtworks.com/radar/platforms/restate)

### Inferences
- The agent requirement list, in the order these stacks emphasise it: (1) per-session identity with automatically persisted conversation state, (2) streaming tokens to a connected client from the actor that owns the session, (3) a long tool/LLM call that does not block the mailbox and does not hold a database transaction, (4) cheap long waits for a human or an external callback, (5) scheduling/wake-ups, (6) scale-to-zero with fast reactivation.
- Wolverine already covers (1), (4), (5) and long-running steps with progress/cancel. The weak points for agent workloads are **(2) streaming from the live actor** (needs reply-from-memory or an observer/stream channel; this is the one place the "streams/observers" gap has real 2025-2026 demand), and **(3) write cost per message** when an agent emits many small steps (Restate sells exactly "thousands of durable steps, each in milliseconds").
- Durable Objects' interleaving during `fetch()` shows that agent stacks accept reentrancy around LLM calls and put the burden on the developer; Wolverine's long-running-step model is a cleaner answer and worth presenting that way.

### Gaps
- The claim in the task brief that Orleans underlies Microsoft Agent Framework / AutoGen's distributed runtime could not be confirmed in any fetched or surfaced source; mark as (unverified). The AutoGen .NET distributed runtime's use of Orleans may exist in the AutoGen repository but was not checked.
- No independent (non-vendor) agent workload numbers were found for any of these stacks.
- Temporal's own agent patterns were not fetched.

---

## 6. Why teams move away from actors (to services + database, or durable workflows), and the reverse

### Takeaway
Documented moves in this pass are mostly driven by non-technical factors (licence, perceived project momentum, vendor support) and by a mismatch between orchestration problems and entity problems. The one concrete "toward actors" story (Luware) was a move away from stateless pods plus distributed locks.

### Cited Findings
- **[CASE]** Toward actors: Luware moved from stateless services with distributed locking (race conditions, coordination overhead growing with scale, webhooks unable to find the owning session) to Akka.NET sharded, event-sourced actors. They note the cost: adoption "requires studying, prototyping, and learning the paradigm"; reusable actor templates let other teams contribute without becoming experts. — [Luware](https://petabridge.com/blog/luware-akkadotnet-case-study/)
- **[CASE]** Framework choice on momentum and support: Luware rejected Orleans as "getting stale" and found Dapr insufficient. — [Luware](https://petabridge.com/blog/luware-akkadotnet-case-study/)
- **[SNIPPET]** Away from Akka on licence: after the 2022 BSL change some teams went to Pekko, some paid, and "others move to a different, simpler tech stack" (SoftwareMill); libraries such as rediscala dropped Akka; Play documented how to avoid triggering BSL terms. — [SoftwareMill](https://softwaremill.com/what-to-do-with-your-end-of-life-akka/); [Play and Akka's licence change](https://www.playframework.com/documentation/2.9.x/General)
- **[VENDOR]** Toward workflows for orchestration: Dapr's own vendor says workflows are better "in nearly all cases" for multi-step processes, and that actors are a poor fit for mostly stateless systems, cross-entity strong consistency, large-scale streaming, and long-running computation. — [Diagrid, Understanding Dapr Actors](https://www.diagrid.io/blog/understanding-dapr-actors-for-scalable-workflows-and-ai-agents)
- **[SNIPPET]** Temporal's framing: a workflow is "a durable actor with all its state fully preserved", but Temporal "has a different paradigm". Sergey Bykov (Orleans designer, later at Temporal) wrote "The curse of the A-word" on the reception of virtual actors. — [Temporal forum](https://community.temporal.io/t/temporal-vs-akka-and-lagom/2589); [The curse of the A-word](https://temporal.io/blog/sergey-the-curse-of-the-a-word)
- **[DOC]** Orleans itself lists long-running operations and global coordination as poor fits. — [Orleans best practices](https://learn.microsoft.com/en-us/dotnet/orleans/resources/best-practices)

### Inferences
- The recurring boundary is: **actors for entities, workflows for processes**. Frameworks that offer both on one substrate (Dapr, Restate, Akka's platform, Cloudflare with Workflows) are converging. Wolverine has sagas, actors-as-sagas and long-running steps on one substrate, which matches where the market has landed.
- Governance and licence are adoption drivers as strong as features. An MIT-licensed, actively maintained actor option in .NET benefits from both the Akka BSL fallout and any perception that Orleans is slow-moving (the latter is one customer's opinion, and Orleans shipped substantial work in 8.2 through 10).
- "Learning the paradigm" is the stated cost of Akka.NET; a model where an actor is just a handler class with state lowers that cost.

### Gaps
- No first-hand post was found from a team that left Orleans or Dapr actors for plain services plus a database, or that said what they missed afterwards. The Replit Temporal-to-Restate move is known only through Restate's page.
- No fetched post from a team that chose Temporal over actors with their reasons.

---

## 7. Comparisons of actor frameworks with message-bus-plus-saga frameworks

### Takeaway
No published comparison of virtual actors against NServiceBus/MassTransit/Wolverine sagas was found. The difference has to be inferred from what actor documentation says actors provide.

### Cited Findings
- **[SNIPPET]** A targeted search returned only Orleans-vs-Service-Fabric, Orleans-vs-Dapr and actor-vs-actor comparisons; nothing comparing sagas with virtual actors. — [Etteplan, Comparing .NET virtual actor frameworks](https://etteplan.com/stories/comparing-net-virtual-actor-frameworks); [Dapr vs Orleans, dev.to](https://dev.to/aaronblondeau/virtual-actors-dapr-vs-orleans-30f0)
- **[DOC]** What actor docs say the model gives: state kept in memory by a single owner so calls are served without loading ("Direct memory use is significantly less expensive than message passing"), single-threaded turns, automatic activation/deactivation, and location-transparent calls by identity. — [Orleans best practices](https://learn.microsoft.com/en-us/dotnet/orleans/resources/best-practices)
- **[CASE]** Luware's stated reason for actors over stateless handlers plus locks: one owner of state removes distributed locking, and deterministic identity routes callbacks to the owner. — [Luware](https://petabridge.com/blog/luware-akkadotnet-case-study/)

### Inferences
- From the cited material, what an actor gives beyond a durable saga is: (1) reads and decisions against a warm in-memory copy with no load per message, (2) a serialised mailbox instead of optimistic-concurrency retries, (3) low-latency request/reply to the entity, (4) volatile timers and in-memory-only fields, (5) holding a live connection or stream. What a durable saga gives that classic actors do not: at-least-once delivery with an outbox, durable inbox, no lost messages on crash (Orleans is at-most-once with caller retry), and no duplicate-activation window that matters.
- Wolverine's durable-first actors already deliver (2) plus the saga guarantees. Gaps (1, in part), (3), (4) and (5) are precisely the items on the known-gaps list, which suggests that list is the right one.
- Since no one has published this comparison, a clear "saga vs actor vs Orleans grain" page with numbers would be original content.

### Gaps
- No source at all from Particular, MassTransit or the Wolverine community comparing sagas with actors was located in this pass.

---

## 8. Published benchmarks comparing virtual actor frameworks

### Takeaway
Two comparisons exist: Etteplan (2022, all four .NET options, authors linked to Proto.Actor, numbers only in charts) and a 2024 peer-reviewed paper (Proto.Actor at least 2x Orleans on Kubernetes). Both measure framework overhead with no persistence, so neither says anything about durable-actor throughput, which is the number Wolverine would need to publish.

### Cited Findings
- **[CASE]** Etteplan benchmark, published 2022-06-21, updated 2022-06-30 after Orleans was rerun with community input. Versions: Orleans 3.6.0, Proto.Actor 0.32, Akka.NET 1.4.36, Dapr 1.7.0, .NET 6 with full PGO. Setup: AKS, 3 actor machines and 3 test-runner machines at 4 cores/16 GB each. Tests: 5-minute request-response ping-pong against pre-activated actors; and an activation test with many unique ids. Qualitative results (exact figures are in chart images only): Proto.Actor leads messaging; Dapr is "definitely an outlier"; activation is slowest on Dapr and Orleans, with Akka.NET and Proto.Actor similar; Orleans uses the least memory and Dapr the most. — [Etteplan benchmark](https://www.etteplan.com/stories/benchmark-net-virtual-actor-frameworks)
- **[CASE]** Etteplan caveats, as stated by the authors: they were "involved to some extent" in developing Proto.Actor; only framework performance is measured and business logic, persistence and external APIs "will likely dominate"; no state was written (Dapr had Redis configured but unused, with tracing, metrics and mTLS off); Akka.NET used the beta Hyperion serializer because the default Newtonsoft.Json was much slower; results varied after recreating the AKS cluster (suspected noisy neighbours); p99 activation latency varied widely. — [Etteplan benchmark](https://www.etteplan.com/stories/benchmark-net-virtual-actor-frameworks)
- **[SNIPPET]** Sykes and DiVito, 2024, "An objective comparison of two prominent virtual actor frameworks: Proto.Actor and Orleans" (Inderscience): Proto.Actor is at least two times faster than Orleans on Kubernetes but harder to learn. — [Inderscience abstract](https://inderscience.com/offers.php?id=138217)
- **[DOC]** Petabridge in-process figures for Akka.NET: about 7-8 million msg/s Tell, about 500k msg/s Ask. — [Petabridge Tell vs Ask](https://petabridge.com/blog/actorref-tell-ask/)
- **[DOC]** Cloudflare: about 1,000 req/s soft limit per Durable Object (with storage). — [Rules of Durable Objects](https://developers.cloudflare.com/durable-objects/best-practices/rules-of-durable-objects/)
- **[SNIPPET]** Dapr's own activation test: about 500 qps, p90 3 ms, p99 6.2 ms. — [Dapr perf: actors activation](https://v1-13-1.docs.dapr.io/operations/performance-and-scalability/perf-actors-activation)
- **[VENDOR, SNIPPET]** protoactor-go README claims to be 30 times faster than Akka.NET; methodology not verified. — [protoactor-go](https://github.com/HaileyStorm/protoactor-go)

### Inferences
- All cross-framework numbers are four or more years old (Orleans 3.6 predates the 7.0 rewrite) and exclude persistence. There is no public, current benchmark of *durable* per-message throughput for any .NET actor framework.
- The comparable published yardsticks for a write-per-message actor are therefore Durable Objects' roughly 1,000 req/s per object and Restate's "milliseconds per durable step". A Wolverine number for messages per second per actor and per node with a Postgres commit per message, plus activation latency and a kill-the-node chaos result, would be measured against those and would fill an empty space.
- The Etteplan caveats are a template for what to disclose: serializer, whether state is written, hardware, client count, and variance between runs.

### Gaps
- Exact Etteplan figures were not extractable (chart images).
- The Sykes and DiVito paper was not fetched; only the abstract-level claim is recorded.
- No benchmark including Dapr actors newer than 1.7, Orleans 8-10, or any durable-write workload was found.

### Inferences across all questions: ranking Wolverine's gaps by evidence of reliance elsewhere

| Wolverine gap | Evidence of reliance elsewhere | Strength |
| --- | --- | --- |
| Request/reply answered from the live actor; deadlock on cycles | Orleans' stated workload is request-response; Orleans and Dapr each ship multiple reentrancy controls plus a timeout; Petabridge calls ask-deadlock a common Orleans problem | Very strong |
| Read-only / concurrent handlers | Orleans `[ReadOnly]`, `[AlwaysInterleave]`; Discord ETS side-reads; DO guidance | Strong |
| Per-actor back pressure, priorities | Discord mailbox overflow and Semaphore; DO per-object limit and sharding formula; Orleans/Dapr hot-actor warnings | Strong |
| Volatile timers and in-memory-only state | Every framework documents timers as the sub-minute tool; Orleans added `KeepAlive`; stateless workers are first-class | Strong, cheap |
| Write-behind / fewer writes | Orleans blesses timer-based writes; DO coalesces writes per turn; Dapr and Restate treat write latency as the key cost | Strong; group commit first, opt-in write-behind second |
| Memory-pressure eviction | Orleans added it in 9.x after a community package | Medium-high |
| Load-aware placement, moving one actor, elastic slots | Orleans added repartitioning, ResourceOptimized default and migration (8.2-9.2); Discord built live handoff | Medium-high at scale |
| Published perf and chaos numbers | No current durable benchmark exists for any competitor | High value, low competition |
| Streams / observers | Low general evidence; real demand only for streaming to a client in agent workloads | Medium, agent-driven |
| Supervision | Not cited in any case study read | Low |
| Cross-actor transactions | Not cited | Low |
