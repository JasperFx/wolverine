# Non-.NET messaging, actor, event-sourcing, stream-processing and job frameworks that added LLM agent support (state as of December 2026)

Scope note: general-purpose durable-execution platforms (Temporal, Restate, Inngest, DBOS, Cloudflare, AWS, Trigger.dev) are out of scope and not profiled. Research date 2026-12-12. "Not verified" means the page I read did not state it; it does not mean the feature is absent. Vendor claims are labelled as such.

## 1. What exactly shipped, when, at what maturity, and under what terms?

### Takeaway
Akka (GA, BSL, Java only), Dapr Agents (1.0 GA March 2026, Python only), Confluent Streaming Agents (GA Q2 2026, managed, SQL-defined) and Solace Agent Mesh (Enterprise GA December 2025; third rewrite in 2026) are the shipped, supported products; Apache Flink Agents is still a preview at 0.4.0 and AutoGen's actor core was put into maintenance mode with its distributed runtime never leaving "experimental". The long tail (Synadia, StreamNative, Axon, Kurrent, Camel, Jido, RubyLLM, Convex, Rivet, Ray) ranges from thin protocols and previews to marketing-only positioning.

### Cited Findings

**Akka (Akka.io, formerly Lightbend; Java SDK)**
- Agent component, agent session memory, and MCP server/client support shipped in Akka SDK 3.4.0, June 2025; guardrails and evaluator agents in 3.5.4 (October 2025); deep observability in the local console in 3.5.13 (January 2026); Autonomous Agents in 3.6.0 (May 2026); an Evaluator component and guardrails for model calls/agent responses/tool calls in 3.7.0 (October 2026); latest is SDK 3.7.3 (November 2026, on Akka Runtime 1.7.7) — [Akka release notes](https://doc.akka.io/reference/release-notes.html)
- The "Akka Agentic Platform" (Akka Orchestration, Akka Agents, Akka Memory, Akka Streaming) was announced 14 July 2025 as immediately available and included in existing customer licences — [GlobeNewswire press release](https://www.globenewswire.com/news-release/2025/07/14/3114647/0/en/Akka-Introduces-Agentic-AI-Platform.html); component blog dated 11 July 2025 by Tyler Jewell — [Akka blog](https://akka.io/blog/introducing-akkas-new-agent-component)
- Licence: Akka moved from Apache 2.0 to Business Source License 1.1 in 2022; production use requires a commercial licence; code converts to Apache 2.0 after a delay (3 years / 36 months per release) — [Akka BSL FAQ](https://akka.io/bsl-license-faq), [Akka licence-change post](https://akka.io/blog/why-we-are-changing-the-license-for-akka)
- Pricing: the pricing page I fetched shows no price list, only an "AI Spend" comparison claiming $836K with Akka versus $5.17M "integrating on AWS" for "5 trillion tokens with 80% accuracy" (vendor claim, basis unstated) — [akka.io/pricing](https://akka.io/pricing). A search summary of the same site reported custom pricing "per core, per year" with free use for OSS, academia, startups and pre-production; I could not confirm that wording on the fetched page.
- Autonomous Agent is described in the 3.6.0 notes as "an AI model-driven component that runs as a durable process" working on typed tasks with identity, instructions and a result schema — [Akka release notes](https://doc.akka.io/reference/release-notes.html)

**Apache Flink Agents (ASF sub-project of Flink; Python and Java)**
- Releases: 0.1.0 (15 Oct 2025), 0.1.1 (9 Dec 2025), 0.2.0 (6 Feb 2026), 0.2.1 (26 Mar 2026), 0.3.0 (19 Jun 2026), 0.3.1 (25 Jul 2026), 0.4.0 (30 Oct 2026) — [Flink blog index](https://flink.apache.org/posts/)
- 0.4.0 "remains a preview release, with APIs and configuration options still evolving" and is called "the final planned step toward a production-ready 1.0 release"; no 1.0 date given — [0.4.0 announcement](https://flink.apache.org/2026/10/30/apache-flink-agents-0.4.0-release-announcement/)
- 0.3.0 states "Agents 0.3.0 is a preview version"; APIs experimental — [0.3.0 announcement](https://flink.apache.org/2026/06/19/apache-flink-agents-0.3.0-release-announcement/)
- Jointly initiated by Alibaba Cloud, Ververica, Confluent and LinkedIn, announced at Flink Forward Barcelona 2025 — [Alibaba Cloud blog](https://www.alibabacloud.com/blog/alibaba-cloud-ververica-confluent-and-linkedin-join-forces-on-streaming-innovation-for-agentic-ai_602589)

**Confluent Streaming Agents / Confluent Intelligence (managed, Confluent Cloud for Apache Flink)**
- Streaming Agents launched in Open Preview on 29 Oct 2025 — [Confluent press release](https://www.confluent.io/press-release/streaming-agents-observe-reason-act/)
- A2A support added in Open Preview on 26 Feb 2026 — [Confluent Q1 2026 press release](https://www.confluent.io/press-release/2026-q1-confluent-intelligence-launch/)
- Streaming Agents GA announced 19 May 2026 with a 99.99% SLA; Agent Management Console and Real-Time Context Engine also GA; Anthropic and Fireworks AI models GA — [Confluent Q2 2026 update](https://www.confluent.io/blog/2026-q2-confluent-intelligence-update/)

**Dapr Agents (CNCF Dapr project; Python)**
- v1.0 GA announced 23 March 2026 by CNCF, described as a yearlong collaboration between NVIDIA, the Dapr community and end users — [CNCF announcement](https://www.cncf.io/announcements/2026/03/23/general-availability-of-dapr-agents-delivers-production-reliability-for-enterprise-ai/)
- The non-durable `Agent` class is deprecated as of v1.0.0-rc.1; `DurableAgent` is recommended for all new development — [Dapr Agents core concepts](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-core-concepts/)
- "20+ releases in under a year"; "over 8,000 monthly PyPI downloads" at GA (vendor-authored) — [Diagrid blog](https://www.diagrid.io/blog/dapr-agents-1-0-durable-cloud-native-production-ready)

**Solace Agent Mesh (SAM)**
- Solace Agent Mesh Enterprise GA announced 2 Dec 2025 at AWS re:Invent, alongside an open-source community edition — [PR Newswire](https://www.prnewswire.com/in/news-releases/solace-signals-the-future-of-real-time-agentic-ai-with-introduction-of-solace-agent-mesh-enterprise-302628493.html), [Solace community announcement](https://community.solace.com/t/announcement-solace-agent-mesh-enterprise-now-generally-available/4675)
- GitHub repo is Apache-2.0, 4.9k stars, 273 forks; README states "Production use of Agent Mesh requires a Solace commercial license"; a free Desktop edition exists for local build/test — [GitHub repo](https://github.com/SolaceLabs/solace-agent-mesh)
- Three generations: Gen 1 monolithic Python agent (2023); Gen 2 distributed agents on Google ADK + A2A over the Solace broker; Gen 3 a Go rewrite into three event-driven components (Entrypoint Runtime, Agent Workflow Executor, Secure Tool Runtime) where "agents are just natural-language configuration that is held in external storage, not code on their own" — [Solace blog, 27 Aug 2026](https://solace.com/blog/what-building-three-generations-of-an-agentic-ai-platform-taught-us/)

**AutoGen Core / Microsoft Agent Framework / AG2**
- AutoGen's repo states it is in maintenance mode; Microsoft points users to Microsoft Agent Framework — [microsoft/autogen](https://github.com/microsoft/autogen), [VentureBeat](https://venturebeat.com/orchestration/microsoft-retires-autogen-and-debuts-agent-framework-to-unify-and-govern)
- The distributed runtime was never stabilised: "The distributed agent runtime is an experimental feature. Expect breaking changes to the API." — [AutoGen distributed runtime docs](https://microsoft.github.io/autogen/stable/user-guide/core-user-guide/framework/distributed-agent-runtime.html)
- Microsoft's migration guide (updated 26 Oct 2026): "AutoGen offers embedded and experimental distributed runtimes. Agent Framework focuses on single-process composition today; distributed execution is planned." — [AutoGen to Agent Framework migration guide](https://learn.microsoft.com/agent-framework/migration-guide/from-autogen)
- AG2 (the community fork) shipped 1.0.0 on 27 July 2026 with a changed agent model; classic code moved to `ag2ai/ag2-classic`; 1.3.4 listed for 22 Nov 2026 — [PyPI ag2 1.0.0](https://pypi.org/project/ag2/1.0.0/), [AG2 GitHub](https://github.com/ag2ai/ag2)

**Long tail (short entries)**
- Synadia Agent Protocol for NATS v0.3 (25 May 2026): "a contract", not a framework or runtime; TypeScript and Python SDKs; at-most-once over core NATS; JetStream at-least-once only "a possible future extension" — [NATS blog](https://nats.io/blog/nats-native-protocol-for-ai-agents/). Synadia "Agent Fabric" is a hosted public preview; self-hosting planned for GA "early next year" — [Synadia agentic AI page](https://www.synadia.com/agentic-ai)
- StreamNative Agent Engine: early access 27 May 2025; renamed Orca Agent Engine, Private Preview 30 Sep 2025; docs still titled "Private Preview"; built on Pulsar Functions and runs Google ADK / OpenAI Agents SDK code unmodified — [StreamNative launch post](https://streamnative.io/blog/introducing-the-streamnative-agent-engine), [Orca private preview](https://streamnative.io/blog/introducing-orca-agent-engine-private-preview), [docs](https://docs.streamnative.io/agent-engine/agents-overview)
- AxonIQ "Agentic Layer" page (dated 11 Dec 2026): Developer Agent, multi-agent orchestration (Architect/Coder/Tester/DevOps roles), "MCP interface"; no maturity label, no API detail, no named customers — [axoniq.io/agentic](https://www.axoniq.io/agentic). Axon Framework 5's shipped features are DCB, immutable entities, async-native APIs — [axoniq.io/framework](https://www.axoniq.io/framework)
- Kurrent: open-source MCP server for KurrentDB (May 2025) — [BusinessWire](https://www.businesswire.com/news/home/20250528051741/en/Kurrents-Open-Source-MCP-Server-Makes-KurrentDB-AI-Ready); Kurrent Capacitor, event-sourced shared memory for coding agents, announced 4 June 2026 as private preview — [BusinessWire](https://www.businesswire.com/news/home/20260604607217/en/) (Kurrent's own AI page reportedly calls it generally available: conflict, per search summary of [kurrent.io/llms-full.txt](https://www.kurrent.io/llms-full.txt))
- Apache Camel: `langchain4j-agent` component since Camel 4.14; unified `ai-tool` component and `camel-mcp-server` in 4.22 (August 2026); `camel-langchain4j-tools` deprecated — [Camel blog](https://camel.apache.org/blog/2026/08/camel-ai-tools-mcp-422/)
- Embabel 1.0.0 GA (JVM, on Spring AI), reported 3 Aug 2026 — [InfoQ](https://infoq.com/news/2026/08/embabel-1)
- Jido 2.0 (Elixir) released on Hex — [hex.pm jido 2.0.0](https://www.hex.pm/packages/jido/2.0.0), [Jido blog](https://jido.run/blog/jido-2-0-is-here)
- RubyLLM "Durable Agents" guide is for the unreleased `main` branch (page updated 18 Nov 2026; stable is 2.2.3) — [RubyLLM docs](https://rubyllm.com/next/durable-agents/)
- Golem 1.5 "The Agent Runtime" (WebAssembly durable agent runtime); cloud service in Developer Preview — [Golem blog](https://deploy-preview-3590--golemcloud.netlify.app/blog/golem-1-5-the-agent-runtime)
- Rivet Actors: Apache 2.0, self-hostable, one actor per agent/session with a SQLite database — [rivet.dev/solutions/agents](https://rivet.dev/solutions/agents)
- Ray/Anyscale: a May 2026 reference architecture runs LLM, MCP tools and agents as separately autoscaled Ray Serve applications with A2A — [Anyscale blog](https://anyscale.com/blog/ai-agents-on-ray-serve-single-to-multi-agent-architecture)

### Inferences
- Only Akka, Dapr and Confluent combine "GA" with a real durability mechanism for the agent loop. Flink Agents has the most ambitious consistency design but one year in is still pre-1.0 with breaking changes each release (0.3 to 0.4 action-state stores are incompatible).
- The AutoGen outcome is the most important negative data point: the one agent-first framework that adopted an actor/pub-sub core retired it, and its successor explicitly ships single-process composition with checkpointing first and "distributed execution is planned".

### Gaps
- Kalix: no 2026 status found by name (searches returned only Akka SDK material). Apache Pekko: no agent module found; only a third-party case study using Pekko HTTP as the domain core behind ADK-Java agents — [Scalac](https://scalac.io/blog/agentic-ai-is-engineering-challenge/).
- Eventuate, RabbitMQ (vendor guidance), Valkey/Redis agent runtimes, Celery, BullMQ, Sidekiq: my searches surfaced no first-party agent feature or library of note; I did not search each exhaustively. Spring: no official Spring AI + Modulith/Integration/Cloud Stream "event-driven agent" feature found (searched Spring docs and blog index); only an unofficial blog proposing tool calls via domain commands plus Modulith's event publication registry/outbox.
- Akka commercial price points, Solace Enterprise pricing, Confluent Streaming Agents pricing: not published on pages read.
- Microsoft Agent Framework 1.0 GA date (3 April 2026) came only from a secondary source.

## 2. Concept mapping: what is an agent, who owns the model loop, and is a tool call a message or an inline call?

### Takeaway
Every shipped product makes the framework own the model loop; none asks users to hand-write it inside a handler. They split on granularity: Dapr (LLM call and each tool call are separate workflow activities), Flink Agents (events between actions; durable blocks) and Solace Gen 3 (tool invocations as broker messages to a separate tool runtime) make tool calls independently recoverable units, while Akka's request-based Agent, Confluent, Convex and Camel run the tool loop inline inside one invocation and wrap durability around the whole agent call.

### Cited Findings

**Akka**
- An Agent extends `akka.javasdk.agent.Agent`, is annotated `@Component(id = "...")`, has exactly one command handler returning `Effect<T>` or `StreamEffect`, and is bound to a session ID rather than a per-instance ID; behaviour is declared via `effects().systemMessage(...).userMessage(...).model(...).tools(...).thenReply()` and the runtime executes it — [Akka agents docs](https://doc.akka.io/sdk/agents.html)
- The tool loop is framework-owned and inline: it "continues until the model stops requesting tools", capped by `akka.javasdk.agent.max-tool-call-steps` (default 100) — [Akka extending agents](https://doc.akka.io/sdk/agents/extending.html)
- Durability at the step level comes from wrapping agent calls in a Workflow: each `@StepName` step calls `componentClient.forAgent().inSession(sessionId()).method(WeatherAgent::query).invoke(...)`, with `WorkflowSettings.builder().stepTimeout(..., ofSeconds(60)).defaultStepRecovery(RecoverStrategy.maxRetries(2).failoverTo(...))` — [Akka orchestrating agents](https://doc.akka.io/sdk/agents/orchestrating.html)
- `AutonomousAgent` (3.6.0) has no command handler: "The runtime drives the loop until each task completes"; defined via `define().instructions("...").capability(TaskAcceptance.of(TASK).maxIterationsPerTask(5)).capability(Delegation.to(WeatherAgent.class, ActivityAgent.class))`; delegated workers are exposed to the coordinator's model as tools — [Akka orchestrating agents](https://doc.akka.io/sdk/agents/orchestrating.html)
- Delegation vs handoff: delegation keeps ownership with the coordinator and the worker starts fresh with only its subtask; handoff transfers ownership with a summary; teams share a task list; `Moderation` runs turn-taking — [Akka coordination capabilities](https://doc.akka.io/sdk/autonomous-agents/capabilities.html)

**Flink Agents**
- An agent is a set of actions connected by events: `@action(EventType.InputEvent)` handlers take `(event, ctx)` and emit with `ctx.send_event(...)`; a model call is a `ChatRequestEvent` handled by a built-in chat action that replies with `ChatResponseEvent`; `OutputEvent` goes downstream — [Flink Agents create-agent overview](https://nightlies.apache.org/flink/flink-agents-docs-main/docs/development/create-agent/overview/)
- 0.4.0 added `ctx.chat`, which puts "model calls and business logic in a single Action, with tool execution and retries", plus sub-agents and CEL `trigger_conditions` — [0.4.0 announcement](https://flink.apache.org/2026/10/30/apache-flink-agents-0.4.0-release-announcement/)
- Side-effecting calls are wrapped as durable blocks: `ctx.durable_execute(fn, arg, durable_id=...)` / Java `DurableCallable<T>` with `ctx.durableExecute(call)`; recorded terminal outcomes are replayed without re-execution — [Flink Agents actions docs](https://nightlies.apache.org/flink/flink-agents-docs-main/docs/development/create-agent/actions/)

**Confluent Streaming Agents**
- Agent is a SQL catalog object: `CREATE AGENT weather_agent USING MODEL openai USING PROMPT '...' USING TOOLS mcp_server, get_weather_tool WITH ('max_iterations' = '5');` run over a stream with `AI_RUN_AGENT`; `max_iterations` default 20, `max_consecutive_failures` default 3 — [CREATE AGENT reference](https://docs.confluent.io/cloud/current/flink/reference/statements/create-agent.html)
- The managed "Agent Runtime" provides "automatic orchestration of reasoning and tool invocation loops"; tools are MCP servers or UDFs — [Streaming Agents overview](https://docs.confluent.io/cloud/current/ai/streaming-agents/overview.html)

**Dapr Agents**
- "DurableAgent runs as a full Dapr Workflow instance with persisted state and built-in durable retries" — [Diagrid blog](https://www.diagrid.io/blog/dapr-agents-1-0-durable-cloud-native-production-ready)
- Granularity is explicit in the hooks docs: `before_tool_call` "runs in the workflow body, so hook code must be deterministic. Tool code runs in its own activity"; `before_llm_call`/`after_llm_call` run inside the `call_llm` activity and "the recorded assistant message is reused on replay" — [Dapr Agents hooks](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-hooks/)
- `AgentExecutionConfig(max_iterations=..., tool_execution_mode=...)`; `ToolExecutionMode.PARALLEL` is the default; multi-agent via `agent_to_tool(...)` (target runs as a child workflow, "No pub/sub broker is required") or `LLMOrchestrator` — [Dapr Agents core concepts](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-core-concepts/)

**Solace Agent Mesh**
- Gen 3: the Agent Workflow Executor "is fed work by events such as entrypoint input, completed tool calls, workflow actions, or messages from other agents"; each tool "runs in its own sandbox" and is invoked event-driven on the Secure Tool Runtime — [Solace three-generations blog](https://solace.com/blog/what-building-three-generations-of-an-agentic-ai-platform-taught-us/)
- Remote tool invocations travel over durable queues `<namespace>/q/str/<workerID>`; agent requests over `<namespace>/q/a2a/<agentName>` — [Solace event-driven mesh docs](https://docs.solace.com/Agent-Mesh/Framework/concepts/event-driven-mesh.htm)

**AutoGen Core**
- Agents are addressed by agent ID; a `TypeSubscription` maps topic type to agent type and topic source to agent key, and "If the agent with the ID does not exist, the runtime will create it" (virtual-actor style activation) — [AutoGen topics and subscriptions](https://microsoft.github.io/autogen/stable/user-guide/core-user-guide/core-concepts/topic-and-subscription.html)
- The migration guide characterises `autogen-core` as "Low-level, event-driven programming with `RoutedAgent` and message subscriptions" marked "(complex)", with the `Team` abstraction layered on top — [migration guide](https://learn.microsoft.com/agent-framework/migration-guide/from-autogen)

**Others**
- Jido: "Agents are data" — `{:ok, agent, directives} = Jido.Agent.cmd(agent, {ProcessOrder, order_id: "123"})`; side effects are returned as typed directives executed by `Jido.AgentServer` (a supervised GenServer); every `Jido.Action` converts to an LLM tool — [Jido 2.0 post](https://jido.run/blog/jido-2-0-is-here)
- RubyLLM: one agent turn per background job (`AgentTurnJob` calls `chat.step` once and re-enqueues) or an `ActiveJob::Continuable` loop with `job_step.checkpoint!` — [RubyLLM durable agents](https://rubyllm.com/next/durable-agents/)
- Convex: by default the whole tool loop runs "inside a single Convex action"; durability comes from wrapping agent actions as workflow steps (`step.runAction(..., { retry: true })`) — [Convex agents + workflows](https://docs.convex.dev/agents/workflows)
- Rivet: an agent is typically one Actor per user, task or conversation — [Rivet agents](https://rivet.dev/solutions/agents)

### Inferences
- Three mappings recur: agent-as-session-scoped component with event-sourced memory (Akka Agent, AutoGen, Rivet, Jido); agent-as-workflow instance (Dapr DurableAgent, Convex, Akka Workflow-supervised agents); agent-as-stream-operator keyed by business key (Flink Agents, Confluent). Nobody maps an agent to a classic saga/process manager by name, though Akka's task entities with dependencies and Dapr's workflow are saga-shaped.
- Akka converged on offering both: a cheap request-based Agent (inline loop) and, a year later, a durable model-driven `AutonomousAgent` with task entities. That sequence suggests inline loops were not enough for long-running work.

### Gaps
- Whether Flink Agents routes tool calls as `ToolRequestEvent`/`ToolResponseEvent` through a built-in tool action was not on the pages I could fetch.
- Whether Akka's request-based Agent retries a model call internally (versus surfacing `onFailure`) is not stated on the failures page.

## 3. State: where conversation history lives, how it is bounded, and how concurrent messages are ordered

### Takeaway
Conversation history is event-sourced or journaled in the stronger designs (Akka `SessionMemoryEntity`, Dapr workflow history plus state store, Flink state plus an external action-state store, Kurrent streams), and compaction is typically an explicit, user-wired step. Single-writer ordering per conversation is rarely stated as a guarantee; RubyLLM is the only one that documents an explicit per-chat lease.

### Cited Findings
- Akka: session memory is "Persisted as an event-sourced entity" (`SessionMemoryEntity`), shared by all agents using the same session ID; on by default (`akka.javasdk.agent.memory.enabled = true`); `limited-window.max-size` default `156KiB` after which oldest messages are dropped; `MemoryProvider.limitedWindow().readLast(N)`, `MemoryProvider.none()`, read-only/write-only modes, and `MemoryFilter.includeFromAgentId/excludeFromAgentRole` — [Akka session memory](https://doc.akka.io/sdk/agents/memory.html)
- Akka compaction is user-wired: a `Consumer` on `@Consume.FromEventSourcedEntity(SessionMemoryEntity.class)` watches `historySizeInBytes` on `AiMessageAdded`, calls a `CompactionAgent` (run with `MemoryProvider.none()`), then `compactHistory` carrying the history `sequenceNumber` for optimistic concurrency — [Akka session memory](https://doc.akka.io/sdk/agents/memory.html)
- Akka custom memory must persist `sanitized` and `isError` per tool response or "earlier error results replay as normal results" — [Akka session memory](https://doc.akka.io/sdk/agents/memory.html)
- Dapr Agents: `ConversationDaprStateMemory(store_name=..., session_id=...)` wrapped in `AgentMemoryConfig`; also `ConversationListMemory` (in-memory) and `ConversationVectorMemory`; workflow state replays from history — [Dapr Agents core concepts](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-core-concepts/)
- Flink Agents: short-term memory gained TTL and long-term memory moved to Mem0 in 0.3.0; action state store backends are Kafka and Fluss and must be configured explicitly — [0.3.0 announcement](https://flink.apache.org/2026/06/19/apache-flink-agents-0.3.0-release-announcement/). Same-key inputs are sequenced by timer modes `TRIGGER_AFTER_CURRENT_RUN` vs `CURRENT_RUN_WAIT_FOR_TRIGGER` (later inputs with the same key wait until the run's actions and timers finish) — [Flink Agents actions docs](https://nightlies.apache.org/flink/flink-agents-docs-main/docs/development/create-agent/actions/)
- Confluent: a "Session Store" "maintains conversation state and context" — [Streaming Agents overview](https://docs.confluent.io/cloud/current/ai/streaming-agents/overview.html)
- Solace: sessions, artifacts and working context live outside the runtimes so executors are stateless; large tool results are stored as artifacts and the LLM receives a reference, schema and query tools ("Smart Context Management") — [Solace three-generations blog](https://solace.com/blog/what-building-three-generations-of-an-agentic-ai-platform-taught-us/). But peer-call correlation state "lives in memory in the one pod that started the call, so only that pod can dispatch the result" — [Solace event-driven mesh docs](https://docs.solace.com/Agent-Mesh/Framework/concepts/event-driven-mesh.htm)
- RubyLLM: before `complete`/`step`/`run_tools`, the chat claims itself with a conditional update of `claim_token` and `claimed_until`; one-minute leases renewed every 15 seconds; each tool call is claimed the same way; a process finding a claim returns immediately — [RubyLLM durable agents](https://rubyllm.com/next/durable-agents/)
- Convex: threads and messages are stored in the Convex database and clients receive responses through subscriptions — [Convex agents + workflows](https://docs.convex.dev/agents/workflows)
- Kurrent's argument: "Most of what teams ship as agent memory is a session transcript piped into a vector database"; "The memory layer should be derived from the record, not stand in for it"; record prompts, policies and model versions as events for point-in-time reconstruction — [Kurrent blog, 31 May 2026](https://kurrentdb.kurrent.io/blog/your-agent-has-a-transcript-not-memory/)
- Papers: ESAA separates agent "intentions" from state mutation, with a deterministic orchestrator validating and appending events — [arXiv:2602.23193](https://arxiv.org/abs/2602.23193); "The Log is the Agent" treats graph state as a deterministic fold over an append-only log (architectural, not empirical) — [arXiv:2605.21997](https://arxiv.org/abs/2605.21997)

### Inferences
- Akka's entity model implies a single writer for the session-memory entity, but two concurrent agent requests in one session can still interleave their reads and appends; the docs only show sequence-number protection for compaction.
- Size-based truncation (Akka's 156KiB window) silently drops history; teams needing audit must keep the full stream elsewhere. That is the gap Kurrent's "record vs retrieval" argument targets.

### Gaps
- No page read documents an ordering guarantee for concurrent user messages to one Akka session, one Dapr `session_id`, or one Confluent session.
- AutoGen Core docs read do not cover persistence or ordering.

## 4. Side-effect safety: outbox, idempotency, compensation, and what is promised

### Takeaway
Promises are mostly "recorded results are reused on replay, anything else may run again"; none of the docs I read describes a transactional outbox between agent state and emitted tool effects, a dead-letter path for tool calls, or built-in compensation. Flink Agents' reconciler and RubyLLM's "never rerun a crashed tool call; tell the model" are the two most thoughtful answers to the in-doubt tool call.

### Cited Findings
- Flink Agents 0.1.0 claims "exactly-once consistency for agent actions and their side effects by integrating Flink's checkpointing with an external write-ahead log" — [0.1.0 announcement](https://flink.apache.org/2025/10/15/apache-flink-agents-0.1.0-release-announcement/)
- Flink Agents mechanics: the runtime "reserves a pending record before starting work"; recorded terminal outcomes replay; a pending call runs its `reconciler` (which "asks the external system what happened") or executes again; "Code outside the durable call may run again"; recovery requires the same calls, order and inputs with stable durable IDs — [Flink Agents actions docs](https://nightlies.apache.org/flink/flink-agents-docs-main/docs/development/create-agent/actions/)
- Dapr Agents: tool code is an activity; LLM response recorded and reused on replay; retries are workflow-backed "durable retries" plus Dapr resiliency policies (timeouts, retries, circuit breakers) — [Dapr hooks](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-hooks/), [Dapr core concepts](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-core-concepts/)
- Akka: failures surface through `onFailure` with typed exceptions (`RateLimitException`, `ModelTimeoutException`, `ToolCallExecutionException`, `McpToolCallExecutionException`, `ToolCallLimitReachedException`, `Guardrail.GuardrailException`); retry is delegated to the calling Workflow's step recovery — [Akka failures](https://doc.akka.io/sdk/agents/failures.html), [Akka orchestrating](https://doc.akka.io/sdk/agents/orchestrating.html). "a step timeout does not stop the agent"; long work should start a task and store the task ID — [Akka orchestrating](https://doc.akka.io/sdk/agents/orchestrating.html)
- Akka MCP tool interceptor: "The ledger records the arguments returned by `interceptRequest`" — [Akka extending agents](https://doc.akka.io/sdk/agents/extending.html)
- RubyLLM: "Model calls are at-least-once"; on a crash during a tool call "the call is never rerun. The model gets an error saying the call did not finish and may have partly run"; guidance is `find_or_create_by!`, idempotency keys, and a lookup tool so the model can check — [RubyLLM durable agents](https://rubyllm.com/next/durable-agents/)
- Convex: retried steps reuse the prompt via `promptMessageId`, but "This does not resume a timed-out tool call. Tools in retried steps must be safe to retry" — [Convex agents + workflows](https://docs.convex.dev/agents/workflows)
- Solace: guaranteed messages use broker acknowledgment and durable queues; unacknowledged messages from a failed pod are redelivered; a message published on a direct subscription with no connected replica is dropped — [Solace event-driven mesh docs](https://docs.solace.com/Agent-Mesh/Framework/concepts/event-driven-mesh.htm)
- Confluent: "All tool interactions are logged"; "Safe Replay: Test new agent versions against historical data without side effects" — [Streaming Agents overview](https://docs.confluent.io/cloud/current/ai/streaming-agents/overview.html)
- Counter-warning from an agent-first framework (Agno): "A queue attempt repeats every tool call the previous attempt already made, so keep max_attempts=1 for runs with side effects" — [Agno durable queue docs](https://docs.agno.com/agent-os/background-execution/durable-queue)

### Inferences
- The industry default is at-least-once tool execution with user-supplied idempotency. Only Flink Agents formalises the in-doubt case (pending record plus reconciler) and only RubyLLM chooses at-most-once for tools with model-visible uncertainty.
- Compensation is absent as a first-class agent feature everywhere I looked; Akka's failed approval task cancelling dependents is the closest structural analogue.

### Gaps
- No documentation found for dead-letter handling of failed tool calls or poison conversations in any of these frameworks.
- Flink's "Consistency" docs page (referenced for external side effects) was not fetched; the exact boundary of "exactly-once" for LLM/tool calls is unverified.

## 5. Human-in-the-loop and long waits

### Takeaway
Approvals are modelled as a durable pause with a timeout: Dapr via a hook decision plus workflow external event, Akka via an unassigned task in a dependency chain (or workflow pause), RubyLLM via a parked tool call in the database. Pub/sub is used as the approval channel only by Dapr.

### Cited Findings
- Dapr: return `RequireApproval(timeout_seconds=3600, instructions=...)` from a `before_tool_call` hook; `AgentApprovalConfig(pubsub_name="messagepubsub", topic="agent-approval-requests", default_timeout_seconds=300)` publishes an `ApprovalRequiredEvent` and awaits an `ApprovalResponseEvent`; without pub/sub, `GET /hitl/approvals` and `POST /hitl/approvals/{approval_request_id}/respond`; the workflow waits on `wait_for_external_event`; pending approvals persist under `{agent_name}:pending_approvals`; timeout auto-denies; `RequireApproval` is valid only on `before_tool_call`; `after_tool_call` is reserved and not dispatched — [Dapr hooks](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-hooks/)
- Akka Autonomous Agents: a three-task chain where the approval task "has no agent assignee and stays `PENDING` until an external caller acts"; an endpoint calls `assign(name)` then `complete(APPROVAL, ApprovalDecision)` or `fail(reason)`, which cancels the dependent publish task — [Akka coordination capabilities](https://doc.akka.io/sdk/autonomous-agents/capabilities.html)
- Akka Workflows gained pause-timeout configuration (SDK 3.5.11, Dec 2025) and suspend/resume (Runtime 1.5.48–1.5.52, May 2026) — [Akka release notes](https://doc.akka.io/reference/release-notes.html)
- RubyLLM: tools declared `requires_approval` or calling `ask` park the loop; the question is saved; `chat.answer(question_id, answer)` / `chat.decline(question_id)`; a later job resumes; duplicates are safe because only one process runs the tool — [RubyLLM durable agents](https://rubyllm.com/next/durable-agents/)
- Synadia protocol: a `query` chunk lets the agent ask the caller a question mid-stream (in-band, not durable) — [NATS blog](https://nats.io/blog/nats-native-protocol-for-ai-agents/)
- Solace lists "Human-in-the-loop capabilities" in Gen 3 lifecycle tooling without mechanism — [Solace three-generations blog](https://solace.com/blog/what-building-three-generations-of-an-agentic-ai-platform-taught-us/)
- Microsoft Agent Framework (AutoGen's successor) uses `ctx.request_info()` and `@response_handler` with workflow checkpointing; the guide notes AutoGen's `Team` "does not provide built-in checkpointing" — [migration guide](https://learn.microsoft.com/agent-framework/migration-guide/from-autogen)

### Inferences
- Approval is consistently attached to the tool call, not to the model call; Dapr states this limit outright.
- Akka's "approval is just a task a human completes" reuses the same lifecycle and notification machinery as agent tasks, which is the design closest to "approval is a message a saga waits for with a scheduled timeout".

### Gaps
- No HITL mechanism documented for Confluent Streaming Agents or Flink Agents on pages read.
- Escalation, reminders and multi-approver policies were not described anywhere.

## 6. Asynchronous and event-triggered agents, agent-to-agent over the bus, back pressure and rate limits

### Takeaway
Event-triggered agents are the core pitch for Flink Agents, Confluent, Solace and StreamNative, and an option in Dapr (`@message_router`) and Akka (Consumers). Provider-facing rate limiting and priority are essentially unaddressed; what exists is concurrency caps (Akka `max-parallel-workers`, Convex Workpool, queue competing consumers).

### Cited Findings
- Flink Agents frames agents as "event-driven microservices that are always-on" because business use cases "cannot wait for a user to prompt them into action" — [0.1.0 announcement](https://flink.apache.org/2025/10/15/apache-flink-agents-0.1.0-release-announcement/); 0.4.0 adds built-in metrics for processing, backlog and latency — [0.4.0 announcement](https://flink.apache.org/2026/10/30/apache-flink-agents-0.4.0-release-announcement/)
- Confluent: agents "run natively on Flink within your data streams"; Kafka orchestrates communication between agents and outputs are reusable across agents; A2A triggers external agents from streams — [Streaming Agents overview](https://docs.confluent.io/cloud/current/ai/streaming-agents/overview.html), [Q1 2026 press release](https://www.confluent.io/press-release/2026-q1-confluent-intelligence-launch/)
- Dapr: `@message_router(pubsub="messagepubsub", topic="...", message_model=TriggerAction)` validates incoming CloudEvents before scheduling a workflow; `runner.subscribe(agent)` wires topics from `AgentPubSubConfig(pubsub_name, agent_topic, broadcast_topic)`; `runner.serve(agent, port=...)` adds `POST /agent/run` — [Dapr core concepts](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-core-concepts/)
- Solace: "Peer agents never call each other over HTTP"; requests go to the agent's named durable queue where replicas compete; discovery uses agent cards on a fan-out topic; wildcards are rejected to keep a component inside its namespace — [Solace event-driven mesh docs](https://docs.solace.com/Agent-Mesh/Framework/concepts/event-driven-mesh.htm)
- Akka: `Delegation.to(...).maxParallelWorkers(n)` (default 3 via `akka.javasdk.agent.autonomous.delegation.max-parallel-workers`); `Moderation` `maxRounds` default 5 — [Akka coordination capabilities](https://doc.akka.io/sdk/autonomous-agents/capabilities.html)
- Flink Agents async: `ctx.execute_async`, `ctx.gather(...)` with `async.batch.timeout`; timed-out work "is not guaranteed to stop" — [Flink Agents actions docs](https://nightlies.apache.org/flink/flink-agents-docs-main/docs/development/create-agent/actions/)
- Synadia: subjects `agents.{verb}.{agent}.{owner}.{name}`, discovery through NATS micro `$SRV.PING.agents`/`$SRV.INFO.agents` ("No registry. No service catalog."), heartbeats every 30s — [NATS blog](https://nats.io/blog/nats-native-protocol-for-ai-agents/)
- A third-party NATS project (Cotal) queues messages on JetStream for a busy or offline agent until it frees up — [NATS guest post](https://nats.io/blog/coordinating-ai-agent-teams-on-nats/)
- Convex: Workpool adds parallelism limits and retries beneath Workflow — [Convex agents + workflows](https://docs.convex.dev/agents/workflows)
- Rivet: actors can wake on a cron schedule or a self-set timestamp (proactive agents) — [Rivet agents](https://rivet.dev/solutions/agents)

### Inferences
- "Agent-to-agent over the bus" in practice means A2A's data model carried on broker topics (Solace) or Kafka topics as the shared output log (Confluent); pure pub/sub group chat (AutoGen's original idea) did not survive as a mainstream pattern.
- Because the scarce resource is model-provider quota, the lack of token-aware rate limiting, priority lanes and batching in every framework read is a real opening for a bus that already has endpoint-level throttling and circuit breakers.

### Gaps
- No documented priority, batching (provider batch APIs excepted in RubyLLM "Batches") or token-budget back pressure in Akka, Dapr, Flink Agents, Confluent or Solace docs read.

## 7. Streaming to users

### Takeaway
Token streaming is handled either by a direct streaming return from a session-scoped component (Akka `StreamEffect`, Synadia chunk stream, Rivet/Convex realtime subscriptions) or is simply not part of the story for stream-processing agents (Flink, Confluent). Durable-workflow agents treat streamed text as lossy.

### Cited Findings
- Akka agents return `StreamEffect` for streaming responses — [Akka agents docs](https://doc.akka.io/sdk/agents.html)
- Synadia: the agent streams typed JSON chunks (`response`, `status`, `query`) to the caller's reply inbox; exactly one `ack` status chunk must come first; streams end with a zero-byte terminator; callers apply a 60-second inactivity timeout — [NATS blog](https://nats.io/blog/nats-native-protocol-for-ai-agents/)
- RubyLLM: on process death "Unsaved streamed text is lost"; multi-process streaming needs Solid Cable because the `async` adapter only reaches the broadcasting process — [RubyLLM durable agents](https://rubyllm.com/next/durable-agents/)
- Convex: messages are saved and "clients receive responses through subscriptions" — [Convex agents + workflows](https://docs.convex.dev/agents/workflows)
- Dapr: streaming is mentioned only in passing; `response_metadata` is absent when streaming — [Dapr hooks](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-hooks/)
- Solace's Gen 3 post does not discuss streaming; it says cold starts are "unacceptable for user-facing chat" — [Solace three-generations blog](https://solace.com/blog/what-building-three-generations-of-an-agentic-ai-platform-taught-us/)

### Inferences
- No framework read makes token deltas durable messages; the pattern is "ephemeral side channel for deltas, durable record for the completed message".

### Gaps
- Solace's status-update topics for streaming to gateways were not on the page fetched (the A2A protocol reference was linked but not read). Akka streaming page not fetched.

## 8. Protocol and interop; "handler as tool"

### Takeaway
MCP client plus MCP server is table stakes (Akka, Dapr, Flink, Confluent, Solace, Camel, Ash); A2A is adopted where a broker vendor needs an inter-agent data model (Solace, Confluent, AG2, Ray reference). Three real "existing handler as tool" designs exist: Akka's `@FunctionTool` on entity/workflow/view methods, Camel's `ai-tool:` route consumer with tag-scoped registry and MCP bridge, and Ash AI's `tools` block over resource actions.

### Cited Findings

**Akka: component methods as tools (annotation-driven)**
- Event Sourced Entity and Key Value Entity command handlers (returning `Effect`/`ReadOnlyEffect`), Workflow command handlers and View query methods (`QueryEffect`) can be annotated `@FunctionTool(description = "...")` with `@Description` on parameters, and the component class passed to `effects().tools(...)`; agents themselves cannot be passed as tools ("Use Workflows to orchestrate multiple agents") — [Akka extending agents](https://doc.akka.io/sdk/agents/extending.html)
- Remote MCP: `.mcpTools(RemoteMcpTools.fromService("weather-service"), RemoteMcpTools.fromServer("https://.../mcp").addClientHeader(...).withAllowedToolNames(Set.of("get_weather")))`; `RemoteMcpTools.ToolInterceptor` with `interceptRequest`/`interceptResponse`; `ToolCallGuardrail` for config-driven allow/deny — [Akka extending agents](https://doc.akka.io/sdk/agents/extending.html)
- MCP server side is not automatic: `@McpEndpoint(serverName, serverVersion)` classes with `@McpTool`, `@McpResource`, `@McpPrompt` methods; the documented pattern is a wrapper that injects `ComponentClient`; input schemas derive reflectively only for simple types (or supply `inputSchema`); `@Acl`/`@JWT` at class level only; MCP OAuth 2.1 flows not supported; stateless Streamable HTTP — [Akka MCP endpoints](https://doc.akka.io/sdk/mcp-endpoints.html)

**Apache Camel: route as tool (URI/config-driven)**
- A tool is a route starting with an `ai-tool:` consumer: `from: uri: ai-tool:weather, parameters: { tags: weather, description: "Get current weather for a city", parameter.city: string, parameter.city.description: "The city name" }`; registration puts name, description, parameter schema and tags in `AiToolRegistry`; `langchain4j-agent` and `spring-ai-chat` producers select tools by tag — [Camel blog, Aug 2026](https://camel.apache.org/blog/2026/08/camel-ai-tools-mcp-422/)
- `camel-mcp-server`'s `McpServerBridge` watches the registry: tools appear over MCP when routes start and disappear when they stop (`tools/list_changed`); exposure is by tag (`camel.server.mcp.tags`); tags are the security boundary because external MCP clients are untrusted; exception messages are sanitised and each call has a timeout — [Camel blog, Aug 2026](https://camel.apache.org/blog/2026/08/camel-ai-tools-mcp-422/)
- Stated rationale: avoid per-framework duplication of tool definitions and lock-in, and give external agents a way to discover Camel tools; an agent without tags receives no registry tools — [Camel blog](https://camel.apache.org/blog/2026/08/camel-ai-tools-mcp-422/), [Camel langchain4j-agent docs](https://camel.apache.org/components/next/langchain4j-agent-component.html)

**Ash AI (Elixir): resource action as tool (DSL-driven)**
- Actions are exposed via a `tools do ... end` block on a domain using the `AshAi` extension, or `tool :read_posts, :read` on a resource; served by `forward "/", AshAi.Mcp.Router, tools: [...]`; OAuth 2.1 or static API key auth; `req_llm` is not needed if only serving tools over MCP — [ash_ai docs](https://hexdocs.pm/ash_ai/readme.html)
- Jido: "Every Jido Action can be converted automatically to ReqLLM's tool format"; `ash_jido` makes Ash resource actions AI-callable — [Jido 2.0 post](https://jido.run/blog/jido-2-0-is-here)

**Others**
- Dapr: `@tool(args_model=...)`; `MCPClient` via stdio, SSE or streamable HTTP with `client.get_all_tools()` — [Dapr core concepts](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-core-concepts/)
- Confluent: `CREATE TOOL` for function-based (UDF) or MCP-based tools; Real-Time Context Engine serves streaming context "via MCP" — [Streaming Agents overview](https://docs.confluent.io/cloud/current/ai/streaming-agents/overview.html), [Q2 2026 update](https://www.confluent.io/blog/2026-q2-confluent-intelligence-update/)
- Solace adopted the A2A data model with Solace extensions, preferring "a protocol gaining acceptance over inventing a proprietary one"; a Python Link SDK lets agents from other frameworks join — [Solace blog](https://solace.com/blog/what-building-three-generations-of-an-agentic-ai-platform-taught-us/), [GitHub repo](https://github.com/SolaceLabs/solace-agent-mesh)
- AutoGen distributed runtime: "all message types MUST use shared protobuf schemas for all cross-agent message types" — [AutoGen distributed runtime docs](https://microsoft.github.io/autogen/stable/user-guide/core-user-guide/framework/distributed-agent-runtime.html)
- Synadia's protocol post does not mention A2A or MCP — [NATS blog](https://nats.io/blog/nats-native-protocol-for-ai-agents/)
- Axon: I found no official Axon Framework 5 feature exposing command handlers as tools; the "MCP interface" is named on the marketing page only — [axoniq.io/agentic](https://www.axoniq.io/agentic), [Axon 5 command handler docs](https://docs.axoniq.io/axon-framework-reference/5.3/commands/command-handlers/)

### Inferences
- In all three handler-as-tool designs exposure is opt-in per handler (annotation, URI, DSL entry) and scoped by an allow-list (class passed to `.tools()`, tags, `tools:` list); nobody auto-exposes every command. Descriptions for the model are authored by hand, not inferred from handler names.
- Akka's tool invocation of an entity command is a synchronous component call inside the agent loop, not a durable outbound message. A bus that turns a tool call into an enqueued command through its outbox would be doing something none of these three does.

### Gaps
- Akka A2A endpoint support: not mentioned in release notes or MCP page read; unverified.
- How Akka supplies the entity ID when the model calls an entity command tool is not described on the page read.

## 9. Developer experience: definition APIs, testing without a model, observability, evaluation

### Takeaway
Declarative definition has three flavours: annotated classes with an effect DSL (Akka), constructor config objects (Dapr), and SQL/YAML (Confluent, Flink 0.3 YAML, Solace). Model-free testing is explicit only in Akka (`TestModelProvider`) and Confluent (replay against historical streams); evaluation shipped late and only in Akka, Solace and Confluent.

### Cited Findings
- Akka function tool example: `@FunctionTool(description = "Returns the weather forecast for a given city.") String getWeather(@Description("A location or city name.") String location, @Description("Forecast date, yyyy-MM-dd.") Optional<String> date);` — [Akka extending agents](https://doc.akka.io/sdk/agents/extending.html)
- Akka testing: the testkit's `TestModelProvider` substitutes configured responses for a real model; no MCP-specific test kit exists — [Akka agents docs](https://doc.akka.io/sdk/agents.html), [Akka MCP endpoints](https://doc.akka.io/sdk/mcp-endpoints.html)
- Akka model config: `akka.javasdk.agent.model-provider`; `ModelProvider.custom` wraps LangChain4J `ChatModel`; providers include Anthropic, Azure OpenAI, Bedrock, Gemini, Hugging Face, OpenAI, Vertex AI, LocalAI, Ollama — [Akka agents docs](https://doc.akka.io/sdk/agents.html)
- Dapr example: `DurableAgent(name="TravelBuddy", role="Travel Planner", tools=[search_flights], memory=AgentMemoryConfig(store=...))`; LLM access through `DaprChatClient(component_name=...)` (Dapr Conversation API) or native clients; `executor=ClaudeAgentExecutor` as an alternative to `llm=`; OpenTelemetry tracing across agents, tools and LLM calls plus Prometheus metrics — [Dapr core concepts](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-core-concepts/), [Diagrid blog](https://www.diagrid.io/blog/dapr-agents-1-0-durable-cloud-native-production-ready)
- Flink Agents: YAML API with published JSON Schema (0.3.0); EventLog display in Flink WebUI on by default; per-event-type log levels; 0.4.0 adds Trace Log (`trace-log.*`) with a lineage tree visualiser and a `flink-agents-dev` skill for coding agents — [0.3.0](https://flink.apache.org/2026/06/19/apache-flink-agents-0.3.0-release-announcement/), [0.4.0](https://flink.apache.org/2026/10/30/apache-flink-agents-0.4.0-release-announcement/)
- Confluent: Agent Management Console shows agents as first-class resources with inputs, outputs, prompts, models, tools; test with sample inputs, monitor live runs, inspect logs; replay features listed are "Safe Replay", comparative analysis of versions, "time-travel debugging", A/B testing, regression validation; reflection agent (`'type' = 'reflection'`, drafter + critic) — [Q2 2026 update](https://www.confluent.io/blog/2026-q2-confluent-intelligence-update/), [Streaming Agents overview](https://docs.confluent.io/cloud/current/ai/streaming-agents/overview.html), [CREATE AGENT](https://docs.confluent.io/cloud/current/flink/reference/statements/create-agent.html)
- Solace: Gen 2 visualiser for live or replayed interactions; Gen 3 trace visualisation, "Experiment lab with datasets and evals", "Quick Build" conversational agent creation, token-usage observability — [Solace blog](https://solace.com/blog/what-building-three-generations-of-an-agentic-ai-platform-taught-us/)
- Akka evaluation and console: evaluator agents (3.5.4), Evaluator component (3.7.0), local console built in (CLI 3.0.22), deep observability (3.5.13) — [Akka release notes](https://doc.akka.io/reference/release-notes.html)

### Inferences
- Replay against recorded event history as the testing story (Confluent) is a natural fit for any system whose agent inputs and tool results are already durable messages; it is the one DX feature an event-store-backed bus could match cheaply.
- Solace's move to "agents are configuration" and Flink's YAML API both followed code-first releases, suggesting demand from non-developer builders rather than from engineers.

### Gaps
- Details of Akka's Evaluator component and guardrail APIs were not fetched. Dapr Agents has no documented model-free test double on pages read.

## 10. Positioning and reception

### Takeaway
Vendors argue "agents are distributed systems, and we already solved those"; evidence that the market rewarded this is thin and mostly vendor-supplied (logos, one keynote, download counts in the thousands per month). The clearest independent signals are negative or cautionary: AutoGen's actor core retired, Solace rewriting twice, Flink Agents still preview, and practitioners questioning whether small agent systems need a broker at all.

### Cited Findings
- Akka: CEO Tyler Jewell said "We had to set aside our biases" and claimed capabilities "way more rich and sophisticated than anything that Langchain has"; the journalist frames it "crudely" as a LangChain alternative for Java and says the company is betting heavily on agentic AI — [The Stack, 28 Jul 2025](https://www.thestack.technology/agentic-ai-convert-akka-looks-to-take-on-langchain/)
- Akka evidence: Deloitte Canada collaboration (26 Aug 2025) — [GlobeNewswire](https://www.globenewswire.com/news-release/2025/08/26/3139589/0/en/Akka-and-Deloitte-Canada-Collaborate-to-Deliver-Agentic-AI-at-Scale.html); Coho AI customer story ("75% faster" to market, self-reported) — [Akka customer story](https://akka.io/customer-stories/coho-ai); vendor claims of 99.9999% availability and "<1 min RTO" — [akka.io/platform-intro](https://akka.io/platform-intro)
- InfoQ's Embabel 1.0 piece contrasts Embabel (planning, no durability story) with Akka's actor runtime for durability, i.e. the JVM press treats Akka as the durable-runtime option and Embabel/Spring AI as the mainstream authoring layer — [InfoQ](https://infoq.com/news/2026/08/embabel-1)
- Dapr: argues "most agent frameworks are not durable"; adopters named are ZEISS Vision Care (KubeCon EU 2026 keynote) and an unnamed EU logistics company; 8,000+ monthly PyPI downloads at GA (vendor) — [Diagrid blog](https://www.diagrid.io/blog/dapr-agents-1-0-durable-cloud-native-production-ready)
- Confluent: Head of AI Sean Falconer: "your AI can't be looking in the rearview mirror"; no named Streaming Agents customers in the Q1 or Q2 2026 materials — [Q1 press release](https://www.confluent.io/press-release/2026-q1-confluent-intelligence-launch/), [Q2 update](https://www.confluent.io/blog/2026-q2-confluent-intelligence-update/); earlier manifesto "The Future of AI Agents is Event-Driven" — [Confluent blog](https://www.confluent.io/blog/the-future-of-ai-agents-is-event-driven)
- Solace: vendor-named users in launch materials include Bosch, Heineken, Schwarz Group, RBC Capital Markets and PSA Singapore, and the release quotes a Forrester Wave excerpt (per search summary of the launch press release) — [PR Newswire](https://www.prnewswire.com/in/news-releases/solace-signals-the-future-of-real-time-agentic-ai-with-introduction-of-solace-agent-mesh-enterprise-302628493.html); analyst coverage by ISG — [ISG Research](https://research.isg-one.com/analyst-perspectives/solace-enables-agentic-ai-with-solace-platform); Solace attacks Kafka's fit for agents — [Solace blog](https://solace.com/blog/kafka-kills-ai-innovation/)
- Solace's own post-mortem of Gen 2: per-agent executables wasted compute because "most agents run only intermittently"; Python overhead was "an operational tax"; "The ADK framework wasn't keeping pace with what we needed"; unstructured tool plugins needed stronger security; requiring Python skills was a barrier — [Solace blog](https://solace.com/blog/what-building-three-generations-of-an-agentic-ai-platform-taught-us/)
- Synadia: "At production scale, agentic systems are distributed systems in a trench coat." — [NATS blog](https://nats.io/blog/nats-native-protocol-for-ai-agents/)
- Jido/BEAM: the author argues the BEAM is the best agent runtime and admits Jido 1.0 was over-engineered; HN reception was largely supportive, with the sharpest critique being that a long-running process on one node dies with the node unless state is checkpointed, and that the author himself says a simple LLM wrapper "doesn't need a sophisticated agent framework" and Oban suffices — [Jido 2.0 post](https://jido.run/blog/jido-2-0-is-here), [HN thread mirror](https://hn.svelte.dev/item/47263036), [Elixir Forum](https://elixirforum.com/t/jido-a-sdk-for-building-autonomous-agent-systems/68418)
- "You don't need a broker": a practitioner post says Kafka is probably unnecessary for two or three agents in one process and favours a PostgreSQL-style store, while conceding Kafka for many downstream consumers and long retention — [dev.to](https://dev.to/practiceoverflow/event-driven-agents-why-direct-cdc-just-killed-the-kafka-debezium-kafka-stack-4kgo)
- Rivet lists Figma, Amp, Swiss Re and others as building with Actors and cites an Amp story on durable coding-agent threads (vendor page) — [Rivet agents](https://rivet.dev/solutions/agents)
- Kurrent's most concrete agent product targets coding-agent session memory (Capacitor), not business agents — [BusinessWire](https://www.businesswire.com/news/home/20260604607217/en/)

### Inferences
- Adoption evidence clusters around existing customers extending an installed base (Akka licensees, Confluent Cloud, Solace broker customers, Dapr/Kubernetes shops). I found no evidence of these frameworks winning greenfield agent developers away from agent-first SDKs.
- The products that gained traction added lifecycle tooling (console, evals, replay, guardrails) soon after the runtime; Solace explicitly lists missing production tooling as a Gen 2 failure.

### Gaps
- No independent adoption statistics (downloads for Akka SDK, Flink Agents usage, Confluent Streaming Agents customer counts) found. No 2026 Reddit/Hacker News threads specifically on Akka's agentic platform or Dapr Agents surfaced in my searches. Conference-talk content (Current, Flink Forward, QCon 2026) was not reviewed beyond links.

## 11. Synthesis: common decisions, divergences, lessons, and unoccupied ground

### Takeaway
The durable prior art agrees on a framework-owned loop, per-session state identity, MCP in both directions, approval gated at the tool call, and replay of recorded LLM/tool results; it disagrees on tool-call granularity and on whether the agent is an entity, a workflow or a stream operator. No framework read combines a transactional outbox, per-tool-call retry/dead-letter policy and an event-sourced conversation in one consistency boundary, which is where a bus with an event store has room.

### Cited Findings

**(1) Common design decisions**
- Framework-owned loop with an iteration cap: Akka `max-tool-call-steps` 100 and `maxIterationsPerTask` — [Akka](https://doc.akka.io/sdk/agents/extending.html); Confluent `max_iterations` 20 — [Confluent](https://docs.confluent.io/cloud/current/flink/reference/statements/create-agent.html); Dapr `AgentExecutionConfig(max_iterations=...)` — [Dapr](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-core-concepts/)
- Session ID as the unit of state and addressing: Akka session-bound agents — [Akka](https://doc.akka.io/sdk/agents.html); AutoGen topic source to agent key — [AutoGen](https://microsoft.github.io/autogen/stable/user-guide/core-user-guide/core-concepts/topic-and-subscription.html); Rivet one actor per conversation — [Rivet](https://rivet.dev/solutions/agents)
- Record-and-reuse of model and tool results on recovery: Dapr — [Dapr hooks](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-hooks/); Flink — [Flink actions](https://nightlies.apache.org/flink/flink-agents-docs-main/docs/development/create-agent/actions/); RubyLLM — [RubyLLM](https://rubyllm.com/next/durable-agents/)
- Smaller, narrower agents and externalised large tool results: "Smaller, narrower agents are more reliable"; artifacts by reference — [Solace blog](https://solace.com/blog/what-building-three-generations-of-an-agentic-ai-platform-taught-us/)
- Deterministic workflow steps alongside agentic steps were added by Solace (Gen 3), Akka (Workflow + AutonomousAgent) and Dapr (deterministic child workflows): "Non-deterministic agent reasoning is not the best fit for every step" — [Solace blog](https://solace.com/blog/what-building-three-generations-of-an-agentic-ai-platform-taught-us/), [Akka orchestrating](https://doc.akka.io/sdk/agents/orchestrating.html), [Dapr core concepts](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-core-concepts/)

**(2) Divergences and reported trade-offs**
- Inline tool loop (Akka Agent, Convex default) is simple but a crash repeats or loses the whole turn: Convex "does not resume a timed-out tool call" — [Convex](https://docs.convex.dev/agents/workflows). Tool-as-activity (Dapr) forces determinism rules on hook code and replay-aware logging (`get_context_aware_logger`, `@workflow_entry`) — [Dapr hooks](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-hooks/), [Dapr core concepts](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-core-concepts/). Tool-as-message (Solace) allowed sandboxed, separately scaled tool runtimes but leaves correlation state in one pod's memory — [Solace docs](https://docs.solace.com/Agent-Mesh/Framework/concepts/event-driven-mesh.htm)
- Process-per-agent versus shared runtime: Solace abandoned one executable per agent for a shared serverless runtime so that "cost tracks processing, not agent count" — [Solace blog](https://solace.com/blog/what-building-three-generations-of-an-agentic-ai-platform-taught-us/)
- Low-level pub/sub agents versus run-centric teams/workflows: Microsoft's guide labels `autogen-core` "complex" and moved to typed-edge workflows with checkpointing — [migration guide](https://learn.microsoft.com/agent-framework/migration-guide/from-autogen)
- At-least-once tools with idempotency guidance (Dapr, Convex, Flink without reconciler) versus at-most-once with model-visible uncertainty (RubyLLM) versus reconcile-with-external-system (Flink reconciler) — [RubyLLM](https://rubyllm.com/next/durable-agents/), [Flink actions](https://nightlies.apache.org/flink/flink-agents-docs-main/docs/development/create-agent/actions/)

**(3) Lessons and warnings (sourced)**
- Do not bet the runtime on an agent-first SDK's roadmap: Solace adopted Google ADK "betting on its roadmap" and later "often worked around its assumptions" — [Solace blog](https://solace.com/blog/what-building-three-generations-of-an-agentic-ai-platform-taught-us/)
- Do not ship the distributed message-passing core as the user-facing API: AutoGen's distributed runtime stayed experimental and its successor is single-process first — [AutoGen docs](https://microsoft.github.io/autogen/stable/user-guide/core-user-guide/framework/distributed-agent-runtime.html), [migration guide](https://learn.microsoft.com/agent-framework/migration-guide/from-autogen)
- Deprecate the non-durable path early: Dapr deprecated the ephemeral `Agent` class before 1.0 — [Dapr core concepts](https://docs.dapr.io/developing-ai/dapr-agents/dapr-agents-core-concepts/)
- Persist tool error flags with history or errors replay as successes — [Akka session memory](https://doc.akka.io/sdk/agents/memory.html)
- A step timeout does not stop a running agent; long work must be started as a task and observed via events — [Akka orchestrating](https://doc.akka.io/sdk/agents/orchestrating.html)
- Queue retries re-run tool calls already made; a queue "keeps a job alive" but does not preserve position inside the loop — [Agno docs](https://docs.agno.com/agent-os/background-execution/durable-queue)
- Tag or allow-list every tool exposure because external MCP clients are untrusted — [Camel blog](https://camel.apache.org/blog/2026/08/camel-ai-tools-mcp-422/)

### Inferences
- What appears to have driven adoption: (a) being free with an existing licence or platform (Akka bundled it; Confluent and Solace sell it into their installed base); (b) operational tooling shipped within about a year (console, traces, evals, guardrails, replay); (c) standard protocols (MCP, then A2A) instead of proprietary agent messaging; (d) a durable default rather than a durable option. What did not: exposing topics/subscriptions as the programming model, one-process-per-agent deployment, Python-only or Java-only reach (Dapr Agents is Python only; Akka is Java only), and pre-1.0 churn (Flink Agents).
- Lessons for a message bus adding an agent layer: own the loop; make each model call and each tool call a recorded, individually retryable unit, but keep the user API run-centric (agent, session, tool) rather than exposing the message plumbing; ship a model test double and replay from day one; treat approval as a tool-call gate with a scheduled timeout; expose handlers as tools only by explicit opt-in with hand-written descriptions and a scoping mechanism; expect "you don't need a broker for this" and make the in-process/database-only path first-class.
- Capabilities not documented by any framework read, which an outbox-plus-event-store bus plausibly could offer:
  1. Atomic commit of conversation events, business-entity changes and outgoing tool-call messages in one transaction (outbox), so a tool call is never emitted for an uncommitted turn and never lost after a committed one. Flink's WAL-plus-checkpoint is the nearest analogue but is not tied to the application's own database transaction.
  2. Per-tool-call error policy from the existing bus vocabulary (retry with backoff, requeue, circuit breaker, move to dead-letter queue, replay from DLQ) with the model informed of the outcome; I found no dead-letter concept for tool calls anywhere.
  3. Inbox-level deduplication keyed by tool-call ID so at-least-once delivery becomes effectively-once for handlers in the same database, without user idempotency code.
  4. Existing command handlers as tools executed as durable asynchronous messages (not inline calls), including long-running ones that complete hours later and re-enter the conversation as events.
  5. Conversation as an event stream in the same store as domain events, giving projections, point-in-time reconstruction and audit (the Kurrent "record vs retrieval" argument) without a separate memory product, plus non-destructive compaction (summaries as events, originals retained).
  6. Compensation for multi-step agent actions through saga timeouts and compensating messages; none of the frameworks read offers compensation as an agent feature.
  7. Provider-aware back pressure: endpoint-level rate limits, priority and concurrency caps applied to model calls as messages; current offerings stop at worker-count caps.
  8. Strict per-conversation single-writer ordering as a stated guarantee (partitioned/sticky processing by session ID); only RubyLLM states one, via leases.

### Gaps
- These "not offered" statements are bounded by the pages I read; Akka's guardrails/tasks pages, Flink's Consistency page, Confluent's Agent Runtime Guide and Solace's A2A protocol reference were not fetched and may narrow items 2, 3 and 8.
- No quantitative comparison of latency or cost between inline-loop and tool-as-message designs was found; all cost claims are vendor-supplied.
- Trade-off reports from users (as opposed to vendors) of Akka agents, Dapr Agents and Confluent Streaming Agents in production were not found.
