# Actor runtimes outside .NET and the JVM (BEAM, Ray, Rust, Swift, Go, Pony, CAF, Rivet) compared against Wolverine actors

Notes on method. Fetched December 23, 2026. Versions seen in the fetched pages: Elixir 1.20.5, Phoenix 1.8.19, Horde 0.10.0,
Commanded 1.4.12, Oban 2.24.3, Broadway 1.3.1, gleam_otp 1.3.0, RabbitMQ 4.4 docs, ractor 0.16, kameo 0.22, Ray "latest" docs
(no version number on the pages). Every bullet under "Cited Findings" comes from a page I fetched. Anything I know only from
memory is in "Gaps" and marked (unverified). Wolverine's stated gaps, read from `docs/guide/durability/actors.md` ("What Actors
Don't Do (Yet)") and `docs/introduction/from-orleans-and-akka.md` ("What's Not Here"): request/reply between actors can deadlock
(shared slot or call cycle); no read-only handlers beside the mailbox; a message type handled by an actor can't be handled by
anything else; no streams; no supervision trees; presence, game lobbies and millisecond request/reply to an in-memory entity are
called out as poor fits.

## 1. OTP supervision: strategies, restart intensity, child specs, links and monitors, "let it crash", hot code upgrade

### Takeaway
Supervision answers a different question than per-message retry: not "what do I do with this message" but "what do I do with
this process and the processes that depend on it", with a built-in circuit breaker (restart intensity) that turns a restart
storm into an escalation. Wolverine already does the "throw away the in-memory copy and reload from storage" half; what it
lacks is dependency-ordered group restart, a restart budget per actor that escalates, and a first-class "this actor is
poisoned, park it" outcome.

### Cited Findings
- Restart strategies: `one_for_one` (default, only the terminated child restarts), `one_for_all` (all remaining children are terminated, then all restarted), `rest_for_one` (children started after the terminated child are terminated, then it and they are restarted), `simple_one_for_one` (dynamically added instances of one child type) — [Erlang supervisor principles](https://www.erlang.org/doc/system/sup_princ.html)
- Maximum restart intensity: defaults are `intensity` 1 and `period` 5 seconds. When more than MaxR restarts happen within MaxT seconds, "the supervisor terminates all the child processes and then itself", with reason `shutdown`, which hands the problem to the next supervisor up — [Erlang supervisor principles](https://www.erlang.org/doc/system/sup_princ.html)
- Tuning guidance in the docs: pick intensity for the burst you tolerate and period for the sustained rate (intensity 5 over 30 s means at most one restart per 6 s long-term); don't pair a short period with high intensity; 5 to 10 minutes is a more reasonable period than an hour; restarts multiply across levels of a hierarchy, so don't give every level the same values — [Erlang supervisor principles](https://www.erlang.org/doc/system/sup_princ.html)
- Child spec fields: `id` and `start` ({M,F,A}) mandatory; `restart` default `permanent` (always restart), `transient` (restart only on abnormal exit, not `normal`, `shutdown`, `{shutdown,Term}`), `temporary` (never); `shutdown` is `brutal_kill` or a timeout, default 5000 ms for workers and `infinity` for supervisors; `type` default `worker`; `significant` plus supervisor flag `auto_shutdown` (`never` default, `any_significant`, `all_significant`) lets a supervisor shut itself down when key children finish — [Erlang supervisor principles](https://www.erlang.org/doc/system/sup_princ.html)
- Ordering: "The child processes are started in the order specified by this list, and are terminated in the reverse order." — [Erlang supervisor principles](https://www.erlang.org/doc/system/sup_princ.html)
- `terminate/2` is "not guaranteed" to run when a GenServer exits (not after `:brutal_kill`, not when an untrapped non-normal exit signal arrives); the docs say critical cleanup should use links and/or monitors from another process instead — [Elixir GenServer](https://elixir.hexdocs.pm/GenServer.html)
- Hot code upgrade: each application ships an `.appup`; `systools:make_relup` builds a `relup`. For a behaviour whose state shape changed, the instruction `{update, Module, {advanced, Extra}}` makes the release handler find affected processes through the `Modules` field of supervisor child specs, then call `sys:suspend`, `sys:change_code` (which calls the module's `code_change/3` to convert state) and `sys:resume`. Documented caveats: keep changes small and backward compatible; processes created in the suspend/load window can run old code; time-outs can occur while processes are suspended; a reboot returns to the old version until `release_handler:make_permanent/1` — [Erlang release handling](https://www.erlang.org/doc/system/release_handling.html)
- `code_change/3` in Elixir: returning `{:ok, new_state}` swaps state, `{:error, reason}` or a raise fails the change and the loop continues with the previous state — [Elixir GenServer](https://elixir.hexdocs.pm/GenServer.html)
- Supervision is copied widely outside the BEAM: ergo (Go) has One For One, All For One, Rest For One and Simple One For One with Transient/Temporary/Permanent restart policies — [ergo](https://github.com/ergo-services/ergo); ractor (Rust) has supervision trees by linking plus an optional Erlang-style `monitors` feature — [ractor](https://github.com/slawlor/ractor); kameo documents "Erlang/OTP-style supervision trees" and links — [kameo docs index](https://docs.page/tqwewe/kameo/llms.txt); Hollywood (Go) has `WithMaxRestarts` — [Hollywood](https://github.com/anthdm/hollywood); Broadway runs its own topology under supervisors with `max_restarts` 3 in `max_seconds` 5 — [Broadway](https://broadway.hexdocs.pm/Broadway.html); gleam_otp has `static_supervisor` and `factory_supervisor` — [gleam_otp](https://gleam-otp.hexdocs.pm/index.html)
- Ray's weaker equivalent: `max_restarts` (default 0, -1 unlimited) restarts the actor process by rerunning the constructor; after the limit, calls raise `RayActorError`; a "tree of actors (supervisor actor)" is a documented pattern, not a runtime feature — [Ray actor fault tolerance](https://docs.ray.io/en/latest/ray-core/fault_tolerance/actors.html), [Ray patterns](https://docs.ray.io/en/latest/ray-core/patterns/index.html)

### Inferences
- Concrete operational problems supervision solves that retry/dead-letter per message does not:
  1. **Corrupt state not caused by the current message.** A retry policy replays the message against whatever state exists. A supervisor discards the process and starts it from `init`. Wolverine's "discard the in-memory copy and reload from storage" already covers this when the database copy is good; it does not cover a persisted state that is itself poisoned (every message fails forever, each one burning its own retry budget and each landing in the dead letter queue separately).
  2. **Restart storms.** Intensity/period is a per-process (really per-supervisor) circuit breaker over time, independent of which message failed. Wolverine's budget is per message. An actor that fails 500 different messages in a minute has no aggregate budget. Candidate feature: a per-actor failure budget ("N failures across any messages in T seconds") whose exhaustion parks the actor: pause its mailbox, mark it in the registry, raise an alert, expose resume/reset in CritterWatch.
  3. **Dependency ordering.** `rest_for_one` and `one_for_all` encode "B is meaningless without A". Wolverine parent/child sagas have no "if the parent is parked, park the children" rule.
  4. **Ordered start and reverse-ordered stop** with a per-child shutdown grace (5000 ms default). Useful as a model for node drain: passivate actors in a defined order with a bounded grace period.
  5. **Completion semantics.** `transient` and `significant`/`auto_shutdown` say "when this child finishes normally, the group is done". That maps to a parent saga completing when significant children complete.
- A full supervision tree is probably the wrong shape for Wolverine, whose actors are durable and addressed by identity rather than spawned by a parent. The transferable pieces are (a) the restart-intensity breaker, (b) group policies keyed on the existing parent/child saga relationship, (c) an explicit "parked/quarantined" actor state, and (d) an `init`-like hook that can rebuild or repair state.
- `code_change/3` is the BEAM's answer to "the shape of actor state changed while instances are live". Wolverine's equivalent problem is a deploy that changes the saga document shape while old state sits in the database; a versioned state-upcast hook (compare Commanded's `snapshot_version`, section 3) is the analogous feature.

### Gaps
- The exact semantics of links versus monitors (bidirectional exit signal versus one-way `DOWN` message, `trap_exit`) were not in the visible part of the `erlang` module page I fetched (it is 419k characters and only the first 100k were read). Standard knowledge, but (unverified) here.
- "Let it crash" as a phrase and its rationale (Armstrong's thesis) was not fetched (unverified).
- What happens to processes still running old code when a module is loaded a third time (they are killed) is standard knowledge but the release handling page did not state it (unverified).
- No source fetched on how often teams actually use hot code upgrade in production; common knowledge is that most Elixir teams do rolling deploys instead (unverified).

## 2. GenServer and gen_statem mechanics; hot keys, mailbox overflow and back pressure in process-per-entity systems

### Takeaway
The BEAM gives each process a small menu of message kinds (call, cast, info, internal, timeouts) and gen_statem adds three
ideas Wolverine has no counterpart for: state timeouts that cancel themselves on a state change, postponing an event until
the state changes, and state-enter actions. Mailboxes are unbounded by default, so production systems (Discord, RabbitMQ)
bolt on semaphores, credit-based flow control and length limits; a default 5 s call timeout is what stops deadlocks from
hanging forever.

### Cited Findings
- `call/3` is synchronous (handled by `handle_call/3`), `cast/2` asynchronous (`handle_cast/2`), everything else (`send/2`, `Process.send_after/4`, monitor messages) goes to `handle_info/2`. `cast/2` "always returns `:ok` regardless of whether the destination server (or node) exists" — [Elixir GenServer](https://elixir.hexdocs.pm/GenServer.html)
- Call timeout default 5000 ms: "If no reply is received within the specified time, the function call fails and the caller exits." A late reply "may arrive at any time later into the caller's message queue" and must be discarded by the caller — [Elixir GenServer](https://elixir.hexdocs.pm/GenServer.html)
- `GenServer.reply/2` lets any process reply later if it was handed the `from` value, so a server can return `{:noreply, state}`, keep serving its mailbox, and answer when the work finishes — [Elixir GenServer](https://elixir.hexdocs.pm/GenServer.html)
- `{:continue, term}` returned from `init/1` or any `handle_*` runs `handle_continue/2` immediately after, before any other mailbox message; documented for post-init work and for splitting a callback into steps — [Elixir GenServer](https://elixir.hexdocs.pm/GenServer.html)
- Idle timeout as a return value: if no message arrives in the given time, `handle_info(:timeout, state)` runs; any arriving message clears it — [Elixir GenServer](https://elixir.hexdocs.pm/GenServer.html)
- `:hibernate` garbage-collects and shrinks the heap; the docs warn it "should not be used aggressively as too much time could be spent garbage collecting" — [Elixir GenServer](https://elixir.hexdocs.pm/GenServer.html)
- Naming: local atom, `{:global, term}`, or `{:via, module, term}` (module exports `register_name/2`, `unregister_name/1`, `whereis_name/1`, `send/2`); `Registry` is suggested for dynamic local names; dynamic atoms are never garbage collected — [Elixir GenServer](https://elixir.hexdocs.pm/GenServer.html)
- Design guidance: "A GenServer must never be used for code organization purposes"; a process models runtime characteristics, and wrapping pure functions in one creates a bottleneck — [Elixir GenServer](https://elixir.hexdocs.pm/GenServer.html)
- `multi_call/4` sends to a named server on many nodes and returns `{replies, bad_nodes}`; `abcast/3` casts to all nodes — [Elixir GenServer](https://elixir.hexdocs.pm/GenServer.html)
- gen_statem callback modes: `state_functions` (one function per state, atom states) or `handle_event_function` (one handler, any term as state) — [Erlang gen_statem](https://www.erlang.org/doc/system/statem.html)
- State enter calls: add `state_enter` to `callback_mode/0`; the handler is called as `(enter, OldState, Data)` on each state change and may not change state, postpone or insert events — [Erlang gen_statem](https://www.erlang.org/doc/system/statem.html)
- Postponing: transition action `{postpone, true}`; the event is retried after a state change. This does for one event what a selective `receive` does implicitly — [Erlang gen_statem](https://www.erlang.org/doc/system/statem.html)
- Inserted events: `{next_event, EventType, EventContent}` queues an event to self, handled before external events not yet received; event type `internal` can only come from this — [Erlang gen_statem](https://www.erlang.org/doc/system/statem.html)
- Three timeout kinds: state timeout `{state_timeout, Time, Content}` (cancelled by any state change); generic `{{timeout, Name}, Time, Content}` (named, many at once, never auto-cancelled); event timeout `{timeout, Time, Content}` (cancelled by any event). Each has `update` and `cancel` forms; options allow absolute time — [Erlang gen_statem](https://www.erlang.org/doc/system/statem.html)
- `hibernate_after` start option hibernates automatically after inactivity — [Erlang gen_statem](https://www.erlang.org/doc/system/statem.html)
- Discord (2017): one GenServer per connected session and one per guild; nearly 5 million concurrent users; one VM hosted up to 500,000 sessions; some guilds had about 30,000 concurrent users — [Discord engineering](https://discord.com/blog/how-discord-scaled-elixir-to-5-000-000-concurrent-users)
- Discord hot key cost: a single `send/2` took 30 to 70 μs because the caller was descheduled, so fan-out from a large guild took 900 ms to 2.1 s at peak. Fix was Manifold: group pids by node, one send per remote node to a partitioner that fans out locally across cores — [Discord engineering](https://discord.com/blog/how-discord-scaled-elixir-to-5-000-000-concurrent-users)
- Discord overload: about 5 million sessions calling about ten guild-registry processes; timed-out calls stayed queued and were retried until message queues ballooned and the VM ran out of memory. They rejected a circuit breaker and used a Semaphore on `:ets.update_counter/4` so callers bail out early when too many requests are outstanding — [Discord engineering](https://discord.com/blog/how-discord-scaled-elixir-to-5-000-000-concurrent-users)
- Discord read path: hash-ring lookups through a process cost about 12 μs each; ETS reads about 7 μs; moving the ring into a compiled module constant (FastGlobal) cut lookups to 0.3 μs — [Discord engineering](https://discord.com/blog/how-discord-scaled-elixir-to-5-000-000-concurrent-users)
- RabbitMQ quorum queues (one Raft group per queue, RabbitMQ 4.4 docs): poison-message `delivery-limit` defaults to 20 since 4.0, after which the message is dropped or dead-lettered; `quorum_commands_soft_limit` (default 32) caps unconfirmed messages per channel before flow control applies; overflow modes `drop-head` and `reject-publish`; each message costs at least 32 bytes of in-memory index; default group size 3, not recommended beyond 7 members — [RabbitMQ quorum queues](https://www.rabbitmq.com/docs/quorum-queues)
- WhatsApp: reported over 2 million TCP connections on one server in 2012 and later ran about 1 million per server to keep headroom — [WhatsApp blog](https://blog.whatsapp.com/1-million-is-so-2011), [High Scalability summary](https://highscalability.com/how-whatsapp-grew-to-nearly-500-million-users-11000-cores-an/)
- Bounded-mailbox alternatives elsewhere: kameo offers bounded and unbounded channels "with backpressure management" — [kameo](https://github.com/tqwewe/kameo); Hollywood's `WithInboxSize` blocks senders when full — [Hollywood](https://github.com/anthdm/hollywood); ergo gives each mailbox four priority queues — [ergo](https://github.com/ergo-services/ergo); ractor has four priority channels (signals, stop, supervision events, regular messages) — [ractor](https://github.com/slawlor/ractor)

### Inferences
- Ideas Wolverine could take, in rough order of value:
  1. **Deferred reply (`GenServer.reply/2` with `{:noreply, ...}`).** The actor accepts a request, records the reply address, releases its mailbox, and replies when a later message arrives. This removes most actor-to-actor request/reply deadlocks without reentrancy: the caller actor is not blocked inside a handler; the reply comes back as an ordinary message. Wolverine could offer this as "ask as two messages": `Ask<T>` captures a reply token persisted with the saga, and the reply is a message correlated back.
  2. **A mandatory, short default timeout on actor-to-actor `InvokeAsync`** (BEAM: 5 s, Commanded: 5 s) plus cycle detection through a call-chain header, so a deadlock becomes a fast, named error instead of a hang.
  3. **State timeouts.** A timer that is cancelled automatically when the saga's state/status changes. Today a Wolverine saga has to handle a `TimeoutMessage` and check "am I still in that state". A `StateTimeout` keyed to a state member would remove a whole class of stale-timeout bugs.
  4. **Postpone.** "I can't handle this message in my current state; give it back to me after my state changes" is how gen_statem handles out-of-order arrivals. Wolverine's closest tools are requeue/scheduled retry, which poll rather than wake on state change.
  5. **`handle_continue`.** Reply or commit first, then run a follow-up step before the next mailbox message. Wolverine's cascading message to self goes to the back of the mailbox, behind anything already queued.
  6. **Idle timeout as a first-class return** is already close to Wolverine's idle passivation; **hibernate** (keep the actor registered but drop its memory) is a middle state between resident and passivated that Wolverine may not need because reload from the database is the passivation model.
- Hot keys: every process-per-entity system eventually needs (a) fan-out off the entity's own thread (Manifold), (b) caller-side admission control (Discord's semaphore), and (c) a mailbox length limit with a defined overflow policy (RabbitMQ `reject-publish` / `drop-head`). Wolverine's per-actor mailboxes should have a visible depth metric and a configurable overflow behaviour (reject to sender, shed oldest, or spill to the durable queue), and a per-actor poison-message limit like `delivery-limit` 20.
- The GenServer anti-pattern guidance ("never for code organization") is worth echoing in Wolverine docs: an actor is for serialising access to one identity's state, not a way to structure handlers.

### Gaps
- Process dictionary and selective receive details were not in fetched text beyond gen_statem's comparison of `postpone` with selective receive.
- `max_heap_size`, `message_queue_data: off_heap`, and distribution buffer busy limit (`+zdbbl`) defaults could not be read from the truncated `erlang` module page. From memory (unverified): mailboxes are unbounded by default; `max_heap_size` can kill a process whose heap (optionally including its message queue) grows past a limit; `off_heap` message queues keep a long mailbox out of the process's GC.
- Discord's later posts (11 million users, relays for very large guilds, ZenMonitor, GenStage for push back pressure) were not fetched (unverified).
- WhatsApp mailbox-overload practices (Rick Reed's talks on `gen_server` backlog and pg2 contention) were not confirmed in any fetched source.
- RabbitMQ's credit-based flow control between Erlang processes was not described on the fetched page.

## 3. Distribution: registries, distributed supervisors, netsplits, and how Elixir teams persist process state

### Takeaway
The BEAM's distributed registries are eventually consistent and admit duplicates during a partition (Horde, `:pg`), which is
the opposite trade to Wolverine's database-backed slot ownership; the durable-state story in Elixir is not OTP at all but
libraries, and Commanded is the closest thing anywhere in this survey to Wolverine's event-sourced actors, with three
features Wolverine lacks: per-command lifespan decisions, snapshot versioning, and per-dispatch "strong consistency" that
waits for named read models.

### Cited Findings
- Horde 0.10.0: `Horde.DynamicSupervisor` (distributed supervisor) and `Horde.Registry` (distributed registry), built on DeltaCrdt; eventually consistent, "Horde cannot guarantee consistency" — [Horde](https://horde.hexdocs.pm/readme.html)
- Horde on node failure: the supervisor "will redistribute processes among the remaining nodes". On a partition "both sides of the partition will continue to operate", which can produce duplicate processes; `Horde.Registry` "terminates duplicate processes as soon as they are discovered with a special exit code" — [Horde](https://horde.hexdocs.pm/readme.html)
- Horde placement: `Horde.UniformDistribution` (default, hash among reachable nodes) or `Horde.UniformQuorumDistribution`, which shuts processes down if less than half of the cluster is reachable. `Horde.DynamicSupervisor.stop/3` on a node hands its processes to the remaining nodes (graceful drain) — [Horde](https://horde.hexdocs.pm/readme.html)
- `:pg` (process groups): distributed named groups with "strong eventual consistency"; membership views can diverge temporarily and are not transitive across nodes that are not directly connected; members are removed automatically when they terminate; `monitor_scope/1` and `monitor/2` (OTP 25.1) deliver `{Ref, join | leave, Group, Pids}` change events; scopes partition the membership traffic — [Erlang pg](https://www.erlang.org/doc/apps/kernel/pg.html)
- Oban uses both worlds for coordination: leadership via `Oban.Peers.Database` (an `oban_peers` table) by default or `Oban.Peers.Global` (distributed Erlang global locks); notifications via Postgres PubSub by default or `Oban.Notifiers.PG` — [Oban](https://oban.hexdocs.pm/Oban.html)
- Commanded 1.4.12 aggregates: state is a struct built only from events through `apply/2` (which must not fail); `execute/2` returns events, `:ok`, `nil`, `[]` or `{:error, term}` — [Commanded aggregates](https://commanded.hexdocs.pm/aggregates.html)
- Commanded snapshots: `snapshot_every: N` (off by default) and `snapshot_version`; incrementing the version makes older snapshots ignored, and the docs say to increment whenever the state struct changes — [Commanded aggregates](https://commanded.hexdocs.pm/aggregates.html)
- Commanded lifespan: "By default an aggregate instance process will run indefinitely once started." A router `lifespan:` module implements `Commanded.Aggregates.AggregateLifespan` with `after_event`, `after_command`, `after_error`, each returning a timeout in ms, `:infinity`, `:hibernate`, `:stop` or `{:stop, reason}` — [Commanded commands](https://commanded.hexdocs.pm/commands.html)
- Commanded dispatch consistency: default `:eventual`; `consistency: :strong` blocks the dispatch until strongly consistent handlers and process managers have processed the command's events; a list of handler modules waits for just those. Timeout `dispatch_consistency_timeout` defaults to five seconds and returns `{:error, :consistency_timeout}` (the command still succeeded) — [Commanded commands](https://commanded.hexdocs.pm/commands.html)
- Commanded dispatch: command timeout defaults to 5 seconds, settable per command in the router or per dispatch; `include_execution_result: true` returns aggregate uuid, version, events and metadata; `include_aggregate_version: true` returns the version; middleware has `before_dispatch`, `after_dispatch`, `after_failure` — [Commanded commands](https://commanded.hexdocs.pm/commands.html)
- Commanded process managers (the saga equivalent): `interested?/1` returns `{:start, id}`, `{:start!, id}`, `{:continue, id}`, `{:continue!, id}`, `{:stop, id}` or `false`, and may return a list of ids to route one event to many instances; `handle/2` returns commands, `apply/2` mutates state; state is saved after each event as a snapshot keyed by the process id; `{:stop, id}` deletes it — [Commanded process managers](https://commanded.hexdocs.pm/process-managers.html)
- Commanded process manager `error/3` outcomes: `{:retry, context}`, `{:retry, delay, context}`, `{:stop, reason}`, `:skip`, `{:continue, commands, context}`, `{:skip, :discard_pending}`, `{:skip, :continue_pending}`; default with no `error/3` is to stop the process manager. Options `event_timeout` and `idle_timeout` — [Commanded process managers](https://commanded.hexdocs.pm/process-managers.html)
- Phoenix Presence (Phoenix 1.8.19): `use Phoenix.Presence` defines a supervisor and a `Phoenix.Tracker` implementation that broadcasts over `Phoenix.PubSub`; API `track/3,4`, `untrack`, `update`, `list/1`, `get_by_key/2`; clients get a `"presence_state"` snapshot then `"presence_diff"` events with `joins` and `leaves`; `fetch/2` enriches presences (for example from a database) in a separate process; `handle_metas/4` lets server processes react to joins and leaves — [Phoenix Presence](https://phoenix.hexdocs.pm/Phoenix.Presence.html)
- ergo ships a leader-election actor "Raft-style" with terms, votes and heartbeats but no replicated log — [ergo](https://github.com/ergo-services/ergo)

### Inferences
- Wolverine's placement (hash of identity onto slots of a partitioned queue topology, ownership recorded in the database) is the consistent-choice counterpart of `Horde.UniformQuorumDistribution`: it will not run duplicates, at the price of being unavailable for slots whose owner cannot be established. That is a strength for durable actors and should be said plainly in a comparison.
- Things Commanded has that Wolverine's event-sourced actors could add:
  1. **Lifespan decided by what just happened** (`after_event`, `after_command`, `after_error`), for example "stop immediately after `OrderShipped`", "stay resident 30 minutes after any command", "evict on error". Wolverine has a single idle-passivation setting.
  2. **`snapshot_version`**: a cheap, explicit invalidation of stored actor state after a shape change, falling back to a rebuild from events.
  3. **Per-dispatch strong consistency naming the projections to wait for.** Wolverine/Marten has inline projections and "wait for non-stale data", but "send this command and return once read models X and Y have caught up, or time out with the command still committed" as one dispatch option is a clean API.
  4. **`{:start!, id}` / `{:continue!, id}` strictness** and a list return to route one event to many instances.
  5. **`error/3` with `{:skip, :discard_pending}` versus `{:skip, :continue_pending}`**: control over the rest of a batch of cascaded commands when one fails.
- Presence is the standing example of state that should not be durable. The transferable design is not CRDTs themselves but the API shape: `track(key, meta)` tied to a connection's lifetime, snapshot plus diff to subscribers, and an enrichment callback. If Wolverine ever adds volatile actors, an ephemeral "tracked metadata per key, diffed to subscribers over SignalR" feature could sit on the existing node/agent heartbeats without touching the database per heartbeat.
- `:pg` with scope monitors is a cheap "group of actors by name with join/leave events" primitive. Wolverine's actor registry could expose group membership change notifications the same way.

### Gaps
- Horde state handoff: the README does not describe it. From memory (unverified): Horde does not transfer process state; processes restart from `init` on the new node and must reload state from a store or hand it off themselves.
- Swarm, `:global`, libcluster, mnesia, khepri and ra were not fetched. From memory (unverified): `:global` takes cluster-wide locks and resolves name clashes after a netsplit by killing one process; Swarm is no longer actively maintained and Horde is the usual choice; libcluster only forms the cluster (DNS, Kubernetes, gossip strategies); mnesia is known for needing manual netsplit recovery; khepri is RabbitMQ's Raft-based (ra) replacement for mnesia.
- The Phoenix.Presence page did not mention CRDTs or heartbeat intervals; the CRDT (ORSWOT) basis and `Phoenix.Tracker` defaults such as `broadcast_period` are (unverified).
- Commanded: whether each aggregate is a GenServer under a DynamicSupervisor with a local or distributed registry (it is, from memory) was not on the fetched pages (unverified). Optimistic concurrency retry behaviour on a wrong expected version was not on the fetched pages.
- How Elixir teams persist plain GenServer state (ETS/DETS survive process but not node death; Ecto on a timer or on each change) was not sourced.

## 4. Phoenix Channels/PubSub/LiveView ("push state to clients") and Broadway/GenStage demand-driven back pressure

### Takeaway
Broadway is the BEAM's answer to "streams": a supervised producer, processor, batcher pipeline where demand flows upstream,
with per-key ordering via `partition_by`, node-wide rate limiting, and batch acknowledgement. Wolverine has the batching and
partitioning pieces but no demand signal from handler to listener and no runtime-adjustable rate limit.

### Cited Findings
- Broadway 1.3.1 topology: one producer stage type, processors, optional batchers and batch processors; callbacks `handle_message/3` and `handle_batch/4` — [Broadway](https://broadway.hexdocs.pm/Broadway.html)
- Back pressure: demand flows from downstream, so the pipeline pulls only what it can handle. Processor `max_demand` default 10, `min_demand` default half of that, processor `concurrency` default `System.schedulers_online() * 2`, producer `concurrency` default 1 — [Broadway](https://broadway.hexdocs.pm/Broadway.html)
- Batching: `batch_size` default 100, `batch_timeout` default 1000 ms; `put_batcher/2` routes a message to a named batcher and `put_batch_key/2` groups within it — [Broadway](https://broadway.hexdocs.pm/Broadway.html)
- Ordering: `partition_by` sends the same key to the same stage. Documented caveats: partitions are assumed evenly distributed, a slow partition slows the rest, and after a failure later messages still proceed so a retried message may arrive out of order — [Broadway](https://broadway.hexdocs.pm/Broadway.html)
- Rate limiting: producer option `rate_limiting: [allowed_messages: n, interval: ms]`, shared across producers on a node; `update_rate_limiting/2` changes it at runtime — [Broadway](https://broadway.hexdocs.pm/Broadway.html)
- Acknowledgement: automatic at the end of the pipeline or on error; failed messages are acked as failed after an optional `handle_failed/2`; "Broadway does not retry", retries and dead-lettering are the producer's (broker's) job — [Broadway](https://broadway.hexdocs.pm/Broadway.html)
- Shutdown: under a supervision tree Broadway flushes in-flight events on VM shutdown; `:shutdown` default 30000 ms; producers resubscribe after a crash every 100 ms by default — [Broadway](https://broadway.hexdocs.pm/Broadway.html)
- Presence pushes a snapshot then diffs to clients over channels (`"presence_state"`, `"presence_diff"`) — [Phoenix Presence](https://phoenix.hexdocs.pm/Phoenix.Presence.html)
- Rivet actors push to clients directly: `c.broadcast` sends an event to every client connected to that actor; `c.conn` / `c.conns` expose connections; `onConnect` / `onDisconnect` hooks — [Rivet Actors](https://www.rivet.dev/docs/actors/)
- ergo reports distributed pub/sub delivering 2.9M msg/sec to 1,000,000 subscribers across 10 nodes — [ergo](https://github.com/ergo-services/ergo)

### Inferences
- The "streams" gap in Wolverine splits into three separable features, each with a model here:
  1. **Client push from an actor** (Rivet `c.broadcast`, Phoenix Channels topics per entity): "everyone watching actor X gets its state changes". Wolverine has SignalR transport; what is missing is a declared, per-actor subscription ("clients subscribed to this actor id") with snapshot-then-diff semantics.
  2. **Actor-to-actor subscription** (`:pg` monitors, Orleans streams): an actor subscribes to a topic keyed by another identity, and the subscription itself is durable.
  3. **Demand-driven ingestion** (Broadway/GenStage): the consumer states how much it can take. Wolverine's listeners use buffered/durable local queues with back pressure by buffer limits; an explicit rate limit that can be changed at runtime (`update_rate_limiting/2`) and per-actor mailbox depth feeding back to the listener are the gaps.
- Broadway's honest note that per-key ordering breaks on retry is the same trade Wolverine makes with partitioned sequential processing; worth stating in docs the same way.

### Gaps
- Phoenix Channels, Phoenix.PubSub (pg adapter versus Redis adapter) and LiveView docs were not fetched; LiveView's model (a stateful server process per connected view that diffs rendered output to the browser) is (unverified) here.
- GenStage docs themselves (`:producer`, `:producer_consumer`, `:consumer`, dispatchers such as `PartitionDispatcher`, `BroadcastDispatcher`) were not fetched (unverified).

## 5. Oban as the comparison for durable per-key work

### Takeaway
Oban (PostgreSQL, also MySQL and SQLite) covers the "durable work, one at a time per key" need without actors: unique jobs,
cron, priorities, pause/scale per queue at runtime, and in Oban Pro global concurrency, rate limits and partitioned queues.
The operational controls (pause, scale, cancel, retry, drain) are where it is ahead of Wolverine's actor story.

### Cited Findings
- Oban 2.24.3 runs on PostgreSQL 14+, MySQL 8.4+ or SQLite 3.37+, Elixir 1.17+ — [Oban](https://oban.hexdocs.pm/Oban.html)
- Queues are declared with a per-node concurrency limit, for example `queues: [mailers: 20]`; `dispatch_cooldown` default 5 ms; stager `interval` default 1000 ms and `limit` 5000; `insert_trigger` default true dispatches immediately on insert — [Oban](https://oban.hexdocs.pm/Oban.html)
- Unique jobs: uniqueness by args, sub-arg keys, queue and worker over a period (for example `unique: [period: 30]`); bulk unique inserts need Oban Pro's Smart engine — [Oban](https://oban.hexdocs.pm/Oban.html)
- Scheduling to the second; `Cron` plugin for recurring jobs; ten priority levels within a queue; job states `available`, `scheduled`, `executing`, `retryable`, `completed`, `cancelled`, `discarded` (plus snoozing) — [Oban](https://oban.hexdocs.pm/Oban.html)
- Runtime control: `pause_queue` (running jobs finish), `resume_queue`, `scale_queue`, `start_queue`, `stop_queue`, each cluster-wide by default or `local_only` / per `node`; `cancel_job` kills an executing job; `retry_job` / `retry_all_jobs`; queues pause when shutdown starts and `shutdown_grace_period` defaults to 15000 ms — [Oban](https://oban.hexdocs.pm/Oban.html)
- Plugins: Pruner (deletes completed, cancelled, discarded jobs), Lifeline (rescues jobs orphaned by a node shutdown), Reindexer; `drain_queue` runs jobs synchronously for tests with `with_recursion` and `with_scheduled` — [Oban](https://oban.hexdocs.pm/Oban.html)
- Oban Pro adds: Smart engine (global concurrency, global rate limiting, queue partitioning, automatic insert batching); Pro worker (hooks, structured args, recorded output, encrypted args, chained execution); Workflows (sequential, fan-out, fan-in); Batches (progress tracking with callbacks); dynamic cron, queues, priorities and scaling — [Oban](https://oban.hexdocs.pm/Oban.html)

### Inferences
- "Global limit 1, partitioned by a key in args" in Oban Pro is functionally a durable per-key mailbox without an in-memory actor: strict per-key serial execution, state in the database. It is the direct competitor to a Wolverine actor used only for ordering. Wolverine's advantage is in-memory state between messages; Oban's is the operational surface.
- Features worth matching for actors and long-running steps: **pause/resume/scale at runtime per queue and per node**, **cancel an executing job**, **unique-by-key-within-period inserts** (dedupe a reminder or a step), **recorded job output** (the result of a long step kept for a later step to read), **Lifeline** (explicit rescue of work orphaned by a dead node, with a visible state), and **drain for tests** (`drain_queue(with_recursion: true)` is a deterministic "run everything this caused" test helper comparable to Wolverine's tracked sessions).
- Rate limiting per key (N per period per tenant/customer) is absent from Wolverine actors and is a common reason teams reach for Oban Pro.

### Gaps
- The Oban Pro Smart engine page returned 404 at two URLs, so the option names (`global_limit`, `rate_limit: [allowed:, period:]`, `partition: [args: ...]`) and their caveats are (unverified, from memory).
- Defaults not stated on the fetched page: `max_attempts` (20 from memory), unique `period` (60 s from memory), Lifeline `rescue_after`, Pruner `max_age` (all unverified).
- Oban Workflows' data passing between jobs and Oban Web were not fetched.

## 6. Ray actors

### Takeaway
A Ray actor is a stateful worker process, not a virtual entity: it is created explicitly, pinned to the resources it was
scheduled with (GPUs included) for its whole life, and loses its state on restart unless the application checkpoints. Its
distinctive ideas for Wolverine are resource-aware placement, concurrency groups (separate lanes per method, the nearest
thing here to read-only handlers beside a mailbox), per-call retry semantics, and the explicit "unavailable versus dead"
error split.

### Cited Findings
- "Each actor runs in its own Python process"; created with `Counter.remote()`, methods called with `.remote()` returning object refs; handles can be passed to tasks and other actors; actors get a dedicated worker that is terminated when the actor is deleted — [Ray actors](https://docs.ray.io/en/latest/ray-core/actors.html)
- Resources are declared at creation: `@ray.remote(num_cpus=2, num_gpus=0.5)`; Ray picks a node based on resource requirements and scheduling strategy — [Ray actors](https://docs.ray.io/en/latest/ray-core/actors.html)
- Defaults: "Ray actors use one logical CPU for scheduling and zero logical CPUs for running"; the docs recommend always setting `num_cpus` for actors. Explicit resources are required at both schedule and run time — [Ray resources](https://docs.ray.io/en/latest/ray-core/scheduling/resources.html)
- Resources are logical, not enforced, except GPUs, which Ray isolates through `CUDA_VISIBLE_DEVICES`. Fractions are allowed (`num_gpus=0.5` lets two actors share a GPU, precision 0.0001); GPU requests above 1 must be whole numbers — [Ray resources](https://docs.ray.io/en/latest/ray-core/scheduling/resources.html)
- Custom resources: declared on a node (`ray start --resources='{"special_hardware": 1}'`) and requested with `resources={...}`; for label-style placement the docs point to labels instead. Node capacities can't change after the node starts — [Ray resources](https://docs.ray.io/en/latest/ray-core/scheduling/resources.html)
- Named actors: `.options(name=..., namespace=...)`, retrieved with `ray.get_actor(name, namespace=...)`; `get_if_exists=True` is get-or-create (arguments ignored if it exists; Python only) — [Ray named actors](https://docs.ray.io/en/latest/ray-core/actors/named-actors.html)
- Lifetime: by default an actor is tied to its creating job and garbage-collected when no handles remain; `lifetime="detached"` survives the driver, is never collected automatically and must be ended with `ray.kill` — [Ray named actors](https://docs.ray.io/en/latest/ray-core/actors/named-actors.html)
- Fault tolerance defaults: "By default, Ray doesn't restart actors or retry actor tasks". `max_restarts` default 0 (-1 unlimited); restart reruns the constructor and loses other in-memory state. `max_task_retries` default 0 gives at-most-once; a positive value or -1 gives at-least-once and methods may run twice — [Ray actor fault tolerance](https://docs.ray.io/en/latest/ray-core/fault_tolerance/actors.html)
- `retry_exceptions` default False; `True` or a list of exception classes retries user exceptions up to `max_task_retries`; resolution order is method call, method definition, actor creation call, class definition — [Ray actor fault tolerance](https://docs.ray.io/en/latest/ray-core/fault_tolerance/actors.html)
- Checkpointing is manual: either the creator catches `RayActorError`, restarts and restores, or the actor checkpoints itself and restores in its constructor; checkpoints must be on storage the whole cluster can reach (S3, NFS) because the restart may land on another node — [Ray actor fault tolerance](https://docs.ray.io/en/latest/ray-core/fault_tolerance/actors.html)
- Ownership: non-detached actors fate-share with their owner and are not recovered when the owner dies even with `max_restarts` set; detached actors have no owner — [Ray actor fault tolerance](https://docs.ray.io/en/latest/ray-core/fault_tolerance/actors.html)
- Error taxonomy: `ActorUnavailableError` (temporary; whether the method ran is unknown) versus `ActorDiedError` (confirmed dead). Recommended practice is to quarantine an unavailable actor and ping it until it answers or is reported dead — [Ray actor fault tolerance](https://docs.ray.io/en/latest/ray-core/fault_tolerance/actors.html)
- Async actors: all methods run in one event loop and interleave at `await` points; default limit 1000 concurrent tasks (`max_concurrency`); calling `ray.get` inside an async method blocks the loop. Threaded actors: no async methods plus `max_concurrency` sized thread pool; neither bypasses the GIL — [Ray async actors](https://docs.ray.io/en/latest/ray-core/actors/async_api.html)
- Concurrency groups: `@ray.remote(concurrency_groups={"io": 2, "compute": 4})`, methods assigned with `@ray.method(concurrency_group="io")`, overridable per call with `.options(concurrency_group=...)`; unassigned methods use the default group (limit 1000 for asyncio actors, 1 otherwise). Stated use case: a health-check method with its own quota separate from request methods — [Ray concurrency groups](https://docs.ray.io/en/latest/ray-core/actors/concurrency_group_api.html)
- Ordering: execution order is preserved for at-least-once sequential actors; async or threaded actors may run tasks out of order — [Ray actor fault tolerance](https://docs.ray.io/en/latest/ray-core/fault_tolerance/actors.html)
- Cancellation: `ray.cancel(ref)` is best effort; queued tasks are dropped (`TaskCancelledError`), running async tasks get asyncio cancellation, running sync tasks must poll `ray.get_runtime_context().is_canceled()`; recursive by default — [Ray actors](https://docs.ray.io/en/latest/ray-core/actors.html)
- Documented patterns: tree of actors (supervisor actor), actor synchronization, concurrent methods with asyncio, limiting concurrency with resources, pipelining; anti-patterns include global variables for shared state — [Ray patterns](https://docs.ray.io/en/latest/ray-core/patterns/index.html)

### Inferences
- **"An actor that needs a GPU" for placement** means: placement is a function of node capabilities, not just a hash; the actor holds its reservation for its whole life (so capacity, not message load, bounds the number of resident actors per node); and failover must find another node with the same resource, so restart can be delayed or impossible. For Wolverine, whose placement is "hash identity onto a slot, slot owned by a node", the transferable feature is **capability-constrained slot assignment**: nodes advertise tags/capacities (GPU, licence dongle, region, large-memory, a tenant's data residency), an actor type declares a requirement, and slot assignment for that actor type only considers matching nodes. Wolverine's agent assignment already has the notion of node capabilities for agents, so this is plausibly an extension rather than a new mechanism.
- **Concurrency groups are the cleanest model in this survey for "read-only handlers beside the mailbox".** Instead of a binary reader/writer split, methods are assigned to named lanes with their own limits: a "query" lane with concurrency N reading a snapshot of state, a "command" lane with concurrency 1. Wolverine could express this as an attribute on a handler method naming a lane.
- **Per-call delivery semantics** (`max_task_retries` and `retry_exceptions` settable on class, method, or call) is finer-grained than Wolverine's per-message-type policies, and the default is explicitly at-most-once.
- **Unavailable versus dead** is a useful distinction for callers of Wolverine actors: "the slot is moving, try again shortly" versus "this actor is parked/failed".
- Ray's weakness is exactly Wolverine's strength: no automatic state durability, checkpoints by hand to S3/NFS, and state lost on restart.
- Ray workloads are long-lived model servers, parameter servers, simulators and stateful data workers, where the actor is expensive to construct (model loaded onto a GPU). That is the "volatile but expensive to rebuild" category, different from a business entity.

### Gaps
- The AI/ML workloads Ray actors serve (Ray Serve replicas, Ray Train workers, RLlib env runners, Ray Data actor pools) were not fetched; the sentence above is from memory (unverified).
- `max_pending_calls` (actor-side back pressure, default -1 unlimited from memory) was not on the fetched page (unverified).
- Placement groups, `scheduling_strategy="SPREAD"`, node label selectors and `accelerator_type` were not on the fetched pages (unverified).
- Ray version current in December 2026 was not shown on any page.
- No Ray benchmark numbers (actor calls per second, creation cost) were fetched.

## 7. Swift distributed actors

### Takeaway
Swift puts actor isolation in the type system: only `distributed` members can be called remotely, their arguments must be
serializable, and every cross-actor call is implicitly `async throws`, so a remote failure is visible in the signature.
Swift actors are reentrant at `await` points by language design, which avoids deadlock at the price of invariants that must
be re-checked after each await. The cluster library is still beta.

### Cited Findings
- Language model: `distributed actor` types; only `distributed` funcs and computed properties are callable across actors; their parameters and results "must be Codable"; cross-actor distributed calls are implicitly `async` and throwing, and the compiler drops those effects when the target is known local; references come from a `resolve` function that returns a proxy; the standard library ships no transport, only the extension point — [Swift.org blog: distributed actors](https://www.swift.org/blog/distributed-actors/)
- Cluster library (apple/swift-distributed-actors): peer-to-peer cluster transport on SwiftNIO; membership from the Swift Cluster Membership library with failure detection; joining by hand or through Swift Service Discovery (DNS, Kubernetes) — [Swift.org blog: distributed actors](https://www.swift.org/blog/distributed-actors/)
- Receptionist: an actor registers under a typed key; others `subscribe` and get an `AsyncSequence` of actors as they appear. Lifecycle watch: `watchTermination(of:)` reports an actor's identity when it deinitializes or its node goes down, without retaining it. `cluster.events` is an `AsyncSequence<Cluster.Event>` starting with a membership snapshot. The worked example is a worker pool that discovers workers by key and drops them on termination — [Swift.org blog: distributed actors](https://www.swift.org/blog/distributed-actors/)
- Status: "released as beta preview software", several `1.0.0-beta-n` releases expected before a source-stable 1.0; requires Swift 5.7+; distributed actors are not back-deployed to older OS versions — [apple/swift-distributed-actors](https://github.com/apple/swift-distributed-actors)
- The Swift Package Index documentation for the `main` branch was last updated 16 Oct 2026, so the project is still maintained — [Swift Package Index](https://swiftpackageindex.com/apple/swift-distributed-actors/main/documentation/distributedcluster)

### Inferences
- The idea worth borrowing is making the remote boundary visible in the contract: mark which actor members are callable from outside, require serializable arguments at compile time, and make the possibility of failure part of the signature. Wolverine could approximate this with an analyzer or code-generation check: a message type an actor handles must be serializable and the calling API returns a result type that includes "unavailable".
- The receptionist (typed key to a live, subscribable listing) plus lifecycle watch is the same shape as `:pg` with monitors: discovery as a stream of joins and terminations. Wolverine's actor registry is a lookup; a subscribable listing is the missing half.
- Reentrancy: Swift chose "always reentrant at await" and tells developers to re-check state after every suspension. Orleans chose "non-reentrant by default, opt in". The BEAM chose "non-reentrant, but reply later with `reply/2`". For durable actors that save state per message, the BEAM approach fits best because there is a clean commit point per message; Swift-style interleaving would mean two half-finished handlers sharing one unit of work.

### Gaps
- The Swift book's concurrency chapter did not render through the fetch tool, so the exact wording on reentrancy ("state may change across an await") is (unverified, from memory); the summary of the rule is standard and described in SE-0306.
- `ClusterSystem`, SWIM, cluster singleton and the virtual actors plugin were not mentioned on the pages I could fetch. From memory (unverified): the cluster library uses SWIM (swift-cluster-membership), has a `ClusterSingleton` plugin, and a later-added virtual actors plugin that activates actors on demand by id in the Orleans style.
- No production stories or benchmarks found for the Swift cluster library.

## 8. Rust: ractor, kameo, coerce, Actix

### Takeaway
Rust actor crates are in-memory, single-process-first libraries that copy OTP (ractor most literally). Distribution is
experimental in ractor and libp2p-based in kameo; none of the fetched projects pairs actors with durable state. The one
confirmed production story is ractor inside Meta's Thrift overload protection.

### Cited Findings
- ractor 0.16 (MSRV 1.85): "Inspired from Erlang's `gen_server`"; supervision by linking, with supervision events flowing child to supervisor on start, death and unhandled panic; optional Erlang-style `monitors`; `ractor::pg` process groups and a named `registry` modeled on Erlang; `time` module for timers; `rpc` module with `RpcReplyPort` for calls and `cast!` for sends; four priority channels (signals, stop, supervision, messages); tokio first, async-std supported — [ractor](https://github.com/slawlor/ractor)
- `ractor_cluster` is "similar to Erlang's EPMD" and "shouldn't be considered production ready, but it is relatively stable" — [ractor](https://github.com/slawlor/ractor)
- Production: ractor "is used as the basis for Meta's Rust thrift overload protection scheme" (RustConf'24 talk) — [ractor](https://github.com/slawlor/ractor)
- kameo 0.22: actors as tokio tasks; supervision strategies; bounded and unbounded mailboxes with back pressure; compile-time-checked message and reply types; panic isolation; remote actors over libp2p registered and looked up by name; examples for `ActorPool`, `PubSub` and attaching streams to actors; a live terminal console showing the supervision tree, throughput, mailbox back pressure, restarts and deadlocks — [kameo](https://github.com/tqwewe/kameo)
- kameo's registry is decentralized, built on a Kademlia DHT via libp2p; two request kinds, ask and tell; a `metrics` feature counts messages and signals — [kameo docs index](https://docs.page/tqwewe/kameo/llms.txt)

### Inferences
- kameo's **live console that shows deadlocks and mailbox back pressure** is a direct idea for CritterWatch: a per-actor view with mailbox depth, restart/failure counts and a wait-for graph that names a request/reply cycle between actors.
- kameo's "attach a stream to an actor" (an external async stream becomes messages in the mailbox, with start/finish notifications) is a small, useful primitive: an actor consuming a Kafka partition, a change feed or a WebSocket as part of its mailbox.
- ractor's separate priority channels (stop and supervision signals ahead of user messages) suggest Wolverine actors should have a control lane (passivate, cancel long-running step, state query) that is not stuck behind a deep mailbox.

### Gaps
- coerce (the Rust crate with persistence, sharding and cluster features, from memory) and Actix were not fetched; everything about them is (unverified). From memory: coerce-rs offers event-sourced persistence (journal and snapshots, Redis backend), cluster sharding and remote actors, but its maintenance has slowed; Actix's actor crate is in maintenance mode while actix-web no longer depends on it.
- kameo's default mailbox capacity, restart policy names, `mailbox_timeout` / `reply_timeout` and "queries" (read-only concurrent messages, which I recall existed in earlier kameo versions and would be relevant to Wolverine's read-only handler gap) could not be confirmed.
- ractor "factories" (worker pools with routing, queueing, discard and rate limiting) were not mentioned on the README (unverified).
- No Rust benchmark numbers were found in fetched sources; the kameo README links a comparison blog post without figures.

## 9. Pony, CAF, Gleam OTP and Go runtimes (ideas only)

### Takeaway
Pony and Gleam show two type-system routes to safe message passing (reference capabilities; typed subjects); CAF shows
compile-checked actor interfaces in C++; the Go runtimes (ergo, Hollywood) are OTP ports whose value here is their
published throughput numbers and ergo's interoperability with real Erlang nodes.

### Cited Findings
- Pony's six reference capabilities: `iso` (only reference, can be sent), `trn` (writable, read-only aliases allowed, can become `val`), `ref` (ordinary mutable, not shareable), `val` (immutable, shareable), `box` (read-only view), `tag` (identity only, shareable). `iso`, `val` and `tag` can be passed to other actors; sharing only immutable data and exchanging only isolated data removes the need for locks — [Pony tutorial](https://www.ponylang.io/learn/tutorial/reference-capabilities/reference-capabilities/)
- CAF: statically typed actors use `typed_actor<...>` interfaces that "enable the compiler to verify communication between actors"; event-based actors are cooperatively scheduled with a footprint of "only few hundred bytes per actor"; blocking actors get their own thread; `link_to` / `monitor` with `down_msg` and `exit_msg`; `default_handler`, `error_handler`, `exception_handler`; response promises (`make_response_promise`) for delayed replies — [CAF manual](https://actor-framework.readthedocs.io/en/stable/core/Actors.html)
- gleam_otp 1.3.0: typed actors (`actor.new`, `on_message`, `start`), `actor.send`, `actor.call` with a required timeout, `static_supervisor` and `factory_supervisor`; goals are full type safety for actors and messages with OTP compatibility; stated limits: not all OTP system messages supported, features that can't be typed safely are left out, some supervision strategies still in development — [gleam_otp](https://gleam-otp.hexdocs.pm/index.html)
- ergo (Go, MIT, zero dependencies): actors with four priority queues per mailbox, sync and async messaging, OTP supervisors, links and monitors, network transparency, native Erlang distribution protocol so Go and Erlang/Elixir nodes can form one cluster, registrars (embedded, etcd, Saturn), distributed events, cron, meta processes (TCP, UDP, Web, WebSocket, SSE), Observer UI, tracing — [ergo](https://github.com/ergo-services/ergo)
- Hollywood (Go): remote over dRPC with protobuf, cluster with self-discovery and activation/deactivation events, event stream for restarts, crashes, dead letters; `WithMaxRestarts`, `WithInboxSize`; receiver middleware used for "loading and saving data on start and stop"; compiles to WASM; listed users Sensora IoT and Market Monkey Terminal — [Hollywood](https://github.com/anthdm/hollywood)

### Inferences
- CAF response promises and `GenServer.reply/2` are the same pattern (section 2): delayed reply without blocking the mailbox. Three independent runtimes converged on it.
- Gleam's requirement that `call` always takes a timeout is a small design point worth copying: no infinite waits by default.
- Pony's capabilities are not transferable to C#, but the principle is: messages should be immutable or uniquely owned. Wolverine could warn (analyzer) when an actor returns its own mutable state object as a reply or publishes a reference to it in-process.
- Hollywood's persistence-as-middleware (load on start, save on stop) is the common non-durable design; saving on every message as Wolverine does is the exception among these runtimes.

### Gaps
- Proto.Actor Go was not fetched (it shares design with Proto.Actor .NET, likely covered by another researcher): virtual actors ("grains") via cluster kinds, gRPC remoting (unverified).
- Pony's causal message ordering guarantee and ORCA garbage collection were not on the fetched page (unverified).
- CAF version, request timeouts (`request(...).then/.await`) and message priorities were not on the fetched page.
- Thespian and xoscar (Python) were not researched; I found nothing in this session suggesting they add ideas beyond those above.

## 10. Runtimes that pair actors with durable state the way Wolverine does

### Takeaway
Outside .NET and the JVM, three designs put actor state in durable storage: Commanded (event-sourced aggregates and process
managers on the BEAM), Rivet Actors (TypeScript, each actor has its own replicated SQLite database plus in-memory `vars`),
and RabbitMQ quorum queues (a replicated state machine per queue). Rivet is the closest product-level competitor to
Wolverine's durable actor model and has four things Wolverine lacks: an explicit durable/ephemeral state split, client
connections and broadcast as part of the actor, built-in cron per actor, and durable step workflows inside the actor.

### Cited Findings
- Rivet Actors: "small servers", one per agent, user, room or tenant, addressed by name and key (compound keys as arrays), reachable over HTTP and WebSockets; documented figures of about 72 KB RAM per actor and roughly 5 ms cold start, no request timeout — [Rivet Actors](https://www.rivet.dev/docs/actors/)
- Rivet state: durable data goes in the actor's own SQLite database, each write replicated across three availability zones; a crashed actor restarts on another node with committed writes; ephemeral `vars` hold caches and open clients and are rebuilt on each wake — [Rivet Actors](https://www.rivet.dev/docs/actors/)
- Rivet interaction: actions (RPC returning values, callable by clients and other actors); `c.broadcast` to all connected clients; `c.conn` / `c.conns`; hooks `onCreate`, `onDestroy`, `onWake`, `onSleep`, `onBeforeConnect`, `onConnect`, `onDisconnect`, `onRequest`, `onWebSocket` — [Rivet Actors](https://www.rivet.dev/docs/actors/)
- Rivet timers and workflows: `c.schedule.after(...)` returns an id (lookup with `c.schedule.get`); `c.cron.set` registers a cron expression with a timezone; workflows run steps with `ctx.step` and durable waits with `ctx.sleep`, resuming after the last completed step following a crash — [Rivet Actors](https://www.rivet.dev/docs/actors/)
- Rivet lifecycle and deployment: actors sleep when idle and wake on the next request; Rivet Cloud, bring-your-own-cloud, or self-hosted; SDKs for TypeScript, Rust, Effect, React and Swift; page last updated December 22, 2026 — [Rivet Actors](https://www.rivet.dev/docs/actors/)
- Commanded: aggregate state rebuilt from events with optional snapshots; process manager state saved after every handled event, with the documented order handle, dispatch commands, apply, persist state, acknowledge event; a crash before acknowledgement means the event is reprocessed after restart (at-least-once, so command dispatch must tolerate repeats) — [Commanded process managers](https://commanded.hexdocs.pm/process-managers.html), [Commanded aggregates](https://commanded.hexdocs.pm/aggregates.html)
- Commanded reads and request/reply: a dispatch can return the execution result (aggregate version, events) and can wait for named read-model handlers (`consistency:`), with 5 s default timeouts for both the command and the consistency wait — [Commanded commands](https://commanded.hexdocs.pm/commands.html)
- RabbitMQ quorum queues persist a per-queue state machine through a Raft log with snapshots throttled to about one per queue per WAL cycle and compaction after each snapshot; confirms are issued only after replication to a quorum — [RabbitMQ quorum queues](https://www.rabbitmq.com/docs/quorum-queues)
- Ray, ractor, kameo, Hollywood and ergo do not provide durable actor state in the fetched material: Ray requires manual checkpoints — [Ray actor fault tolerance](https://docs.ray.io/en/latest/ray-core/fault_tolerance/actors.html); Hollywood suggests middleware for load/save — [Hollywood](https://github.com/anthdm/hollywood); ractor's README mentions no persistence — [ractor](https://github.com/slawlor/ractor)

### Inferences
- How the durable designs handle the three things Wolverine is weak at:
  - **Read-only queries.** Commanded never queries the aggregate; reads go to projections, and "strong consistency" dispatch closes the read-your-write gap. Rivet reads through actions on the actor (and SQL against its own database). Neither offers a concurrent read lane; Ray's concurrency groups do (section 6). Recommendation shape for Wolverine: (a) a read lane over the last committed state snapshot (safe because state is saved per message), and (b) a Commanded-style "wait for these projections" option on the command.
  - **Request/reply.** Commanded: caller blocks with a 5 s timeout, and aggregates never call each other (process managers send commands asynchronously), so deadlock cannot occur by construction. Rivet: actions are RPC between actors with no documented deadlock protection on the page. BEAM generally: timeout plus deferred reply.
  - **Timers.** Rivet: `schedule.after` with an id you can look up, and per-actor cron with a timezone. gen_statem: state timeouts that self-cancel. Commanded: none built in (uses a scheduler library or process manager). Wolverine has durable reminders; missing are per-actor cron, look-up/cancel by id, and state-scoped timeouts.
- Rivet's **`vars` versus durable state** split is the simplest model for the "no volatile in-memory-only actors" gap: one actor, two state bags, one saved and one rebuilt in `onWake`. A Wolverine actor could mark members as not persisted (caches, connections, derived indexes) with an `OnActivate` hook to rebuild them, and at the extreme an actor with no persisted members is a volatile actor that still gets placement, mailbox and registry.
- Rivet's **save model (SQL statements against the actor's own database)** means small incremental writes instead of rewriting the whole state document per message. Wolverine's "save state on every message" has a cost proportional to state size; options suggested by these systems are event-sourced state (already available), write-behind with a bounded window (Akka-style, loses exactly-once), or diff-based updates.
- Rivet's durable workflow steps inside an actor (`ctx.step`, `ctx.sleep`) match Wolverine's long-running steps; worth a side-by-side when positioning.

### Gaps
- When exactly Rivet persists (per statement, per action) and its consistency under concurrent actions was not stated beyond "committed writes survive". Rivet's limits page was not fetched. Rivet's earlier `state` auto-persisted object API (from memory) did not appear on the current page (unverified).
- Cloudflare Durable Objects (single-threaded object with transactional storage, input/output gates that prevent interleaving bugs, alarms, WebSocket hibernation) is the most relevant JavaScript-ecosystem comparison for durable actors and was not in scope or fetched; its input/output gate design is worth a separate look (unverified).
- Whether any of these give exactly-once effects: Commanded is at-least-once for process managers per its own ordering; no fetched source claims exactly-once.

## 11. Benchmark and footprint numbers for in-memory actors

### Takeaway
In-memory actor runtimes report millions of messages per second per node and per-actor footprints from hundreds of bytes to
a few kilobytes; a database write per message puts Wolverine's durable actors orders of magnitude below that by design, so
comparisons should be framed around per-message durability, not raw throughput.

### Cited Findings
- Erlang: a process is "338 words when spawned, including a heap of 233 words" (about 2.7 KB on a 64-bit VM) — [Erlang memory usage](https://www.erlang.org/doc/system/memory.html). Older guides cite 327 and 309 words depending on OTP version and build — [Erlang efficiency guide, OTP 23](https://www.erlang.org/docs/23/efficiency_guide/processes)
- Erlang message send in production at Discord: 30 to 70 μs wall-clock per `send/2` to a remote-node process under load; a process-mediated lookup about 12 μs; ETS read about 7 μs; constant lookup 0.3 μs — [Discord engineering](https://discord.com/blog/how-discord-scaled-elixir-to-5-000-000-concurrent-users)
- Density: up to 500,000 session processes per VM at Discord (2017) — [Discord engineering](https://discord.com/blog/how-discord-scaled-elixir-to-5-000-000-concurrent-users); WhatsApp over 2 million TCP connections on one server (2012), later run at about 1 million for headroom — [WhatsApp blog](https://blog.whatsapp.com/1-million-is-so-2011), [High Scalability](https://highscalability.com/how-whatsapp-grew-to-nearly-500-million-users-11000-cores-an/)
- ergo (Go), vendor-published: "25M+ messages/second locally" (25.59M aggregate on a 64-thread Threadripper), about 2.18M msg/sec for one sender-receiver pair there and about 5.22M on an Apple M4 Max; about 5.8M msg/sec over the network; 2 allocations per local message, 6 per networked message — [ergo](https://github.com/ergo-services/ergo)
- Hollywood (Go), vendor-published: "10 million messages in under 1 second"; a sample `make bench` run shows about 3.5 million msg/sec with 10 engines, 2,000 actors each, 20 concurrent senders — [Hollywood](https://github.com/anthdm/hollywood)
- CAF: event-based actors have a footprint of "only few hundred bytes per actor" — [CAF manual](https://actor-framework.readthedocs.io/en/stable/core/Actors.html)
- Rivet: about 72 KB RAM per actor and roughly 5 ms cold start (vendor figures) — [Rivet Actors](https://www.rivet.dev/docs/actors/)
- Ray: each actor is its own OS process, so density is bounded by processes per node rather than by a lightweight scheduler — [Ray actors](https://docs.ray.io/en/latest/ray-core/actors.html)
- RabbitMQ quorum queues: at least 32 bytes of memory per message in the queue, about 1 MB per 30,000 messages — [RabbitMQ quorum queues](https://www.rabbitmq.com/docs/quorum-queues)

### Inferences
- Expectation setting: in-process message passing is 1 to 25 million messages per second per node in vendor benchmarks, and well under 1 μs per local hop in the best case. A durable actor that commits to PostgreSQL or SQL Server per message is bounded by commit latency (commonly on the order of a millisecond), so thousands of messages per second per node, with per-actor throughput bounded by one commit at a time. That gap is the cost of exactly the guarantee the in-memory runtimes do not offer.
- The numbers argue for a volatile or write-behind mode for hot, low-value state (presence, counters, telemetry) rather than for trying to make the durable path competitive.
- Footprint ordering (CAF hundreds of bytes, BEAM about 2.7 KB, Rivet about 72 KB, Ray one OS process) is a useful scale for "how many resident actors per node" guidance in Wolverine docs.

### Gaps
- Erlang process spawn time: no official figure found; only an old newsgroup figure of 6.3 μs average, which I would not cite.
- Default maximum processes per BEAM node (`+P`, from memory 1,048,576 in recent OTP after earlier 262,144) could not be confirmed from the fetched pages (unverified).
- No independent (non-vendor) cross-runtime benchmark was fetched; the ergo and Hollywood numbers are self-published and measure different things.
- No Rust (ractor, kameo), Swift, Pony or CAF throughput numbers were found in fetched sources.

## 12. Summary of candidate additions for Wolverine drawn from this survey

### Takeaway
The strongest candidates, each grounded in at least one production runtime above: a per-actor failure budget with a parked
state; deferred replies plus default call timeouts to remove request/reply deadlocks; named concurrency lanes for
read-only work; state-scoped timeouts and postponed messages; a durable/ephemeral state split; capability-constrained
placement; per-actor client subscriptions; and runtime operational controls.

### Cited Findings
- Restart intensity escalates when restarts exceed MaxR in MaxT seconds (defaults 1 in 5 s) — [Erlang supervisor principles](https://www.erlang.org/doc/system/sup_princ.html)
- Deferred reply through `GenServer.reply/2`, 5000 ms default call timeout — [Elixir GenServer](https://elixir.hexdocs.pm/GenServer.html)
- Concurrency groups give methods separate lanes with separate limits — [Ray concurrency groups](https://docs.ray.io/en/latest/ray-core/actors/concurrency_group_api.html)
- State timeouts cancelled by state change, postponed events retried after state change, state enter calls — [Erlang gen_statem](https://www.erlang.org/doc/system/statem.html)
- Durable SQLite plus ephemeral `vars`, `c.broadcast` to connected clients, per-actor cron — [Rivet Actors](https://www.rivet.dev/docs/actors/)
- Resource- and custom-resource-based placement of actors — [Ray resources](https://docs.ray.io/en/latest/ray-core/scheduling/resources.html)
- Lifespan callbacks per command/event/error, `snapshot_version`, per-dispatch strong consistency — [Commanded commands](https://commanded.hexdocs.pm/commands.html), [Commanded aggregates](https://commanded.hexdocs.pm/aggregates.html)
- Pause/resume/scale queues and cancel executing jobs at runtime — [Oban](https://oban.hexdocs.pm/Oban.html)
- Rate limiting adjustable at runtime; demand-driven pull — [Broadway](https://broadway.hexdocs.pm/Broadway.html)
- Poison-message delivery limit default 20 and mailbox overflow policies — [RabbitMQ quorum queues](https://www.rabbitmq.com/docs/quorum-queues)
- Live console showing mailbox back pressure, restarts and deadlocks — [kameo](https://github.com/tqwewe/kameo)
- Unavailable versus dead actor errors with a quarantine-and-ping practice — [Ray actor fault tolerance](https://docs.ray.io/en/latest/ray-core/fault_tolerance/actors.html)

### Inferences
- Ranked by (value to Wolverine users) x (fit with a durable, database-backed design):
  1. **Deadlock-proof request/reply**: default timeout on actor-to-actor invoke, call-chain header for cycle detection, and a deferred-reply API so an actor never blocks its mailbox waiting on another actor. Addresses a stated gap directly.
  2. **Read lane / concurrency lanes**: handlers tagged read-only run concurrently against the last committed state; optionally named lanes with limits. Addresses a stated gap.
  3. **Per-actor failure budget and parked state** with group rules over parent/child sagas (`one_for_all`, `rest_for_one` analogues), surfaced in CritterWatch with resume/reset. This is the durable-actor form of supervision.
  4. **Ephemeral members and volatile actors**: non-persisted members rebuilt on activation; an actor with no persisted state skips the database entirely. Opens presence-like and cache-like workloads.
  5. **State-scoped timeouts, postpone-until-state-change, continue-before-next-message, state-enter actions**: gen_statem's toolkit for state machines, which sagas already are.
  6. **Lifespan policies per outcome** and **state version/upcast hook**.
  7. **Per-actor client subscriptions** (snapshot then diffs over SignalR) and **subscribable registry/groups** (join/leave events).
  8. **Capability-constrained placement** (GPU, region, tenant residency) for slot assignment.
  9. **Operational controls**: pause/resume an actor or actor type, cancel a running long step, per-actor poison limit, mailbox depth limits with overflow policy, runtime-adjustable rate limits per key.
  10. **Strong-consistency dispatch naming projections to wait for.**
- What Wolverine already does better than everything here except Commanded and Rivet: state survives node loss with no application code, effects are transactional with the state change (outbox), placement does not produce duplicates in a partition, and reminders are durable. Ray, ractor, kameo, ergo, Hollywood, CAF, Pony and plain OTP leave all of that to the application.

### Gaps
- These rankings are my judgement from the sources above, not something any source states. Cost and feasibility inside Wolverine's code base were not assessed.
- Several comparison points rest on unverified recollection (Oban Pro partitioned limits, kameo queries, Cloudflare Durable Objects gates); each is flagged in its own section and should be confirmed before appearing in a published document.
