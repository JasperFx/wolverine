# CQRS / messaging / event-sourcing frameworks vs Wolverine — feature and syntax survey

Date: 2026-11-06. Recreated 2026-11-29 from the session transcript after the untracked original was
removed from the repo root; content is the 2026-11-06 report plus every amendment from the walkthrough.

Scope: what peer frameworks on .NET, the JVM, Elixir, TypeScript, Ruby, F#, Go and the "durable
execution" platforms do that the Critter Stack (Wolverine + Marten/Polecat/Fisher + CritterWatch +
Bobcat) does not, or does differently enough to be worth borrowing from. Where a peer's feature
already exists in Wolverine it is called out, so this doubles as a parity check.

Peers surveyed: MediatR, MassTransit (v8 OSS, v9 commercial), NServiceBus 10, Brighter/Darker 10,
Rebus, EventFlow, Eventuous, Equinox (F#), Akka.NET / Orleans, Dapr; Axon Framework 5 + Axon
Server, Spring Modulith 2.x, Eventuate Tram, Occurrent, Lagom; Commanded (Elixir); Emmett, Booster,
NestJS CQRS (TypeScript); Rails Event Store, Sequent, Eventide (Ruby); `eventsourcing` (Python);
Watermill (Go); `cqrs-es`/`disintegrate` (Rust); KurrentDB; Temporal, Restate, Durable Functions,
Inngest, DBOS, AWS Lambda durable functions (durable execution).

---

## 1. Parity check — things peers advertise that Wolverine already has

Checked against `src/` and `docs/guide` on `main` on 2026-11-06. No action needed, but worth knowing
when someone asks "does Wolverine do X like MassTransit/Axon".

| Peer feature | Wolverine equivalent |
|---|---|
| MT/NSB transactional outbox + inbox | Durable outbox/inbox, every RDBMS + Marten/Polecat/Fisher/RavenDb/CosmosDb |
| NSB data bus / MT message data (claim check) | `WolverineOptions.ClaimCheck`, plus MassTransit MessageData interop |
| NSB message encryption, Rebus encryption | `UseEncryption(IKeyProvider)`, per-endpoint/per-message-type policies (`runtime/encryption.md`) |
| Rebus/MT compression | `CompressedIntrinsicSerializer`, endpoint-level compression |
| Dapr / Knative CloudEvents envelope | CloudEvents mapping on listeners and subscribers |
| MT Partitioner filter, Axon SequencingPolicy, Akka sharding, Orleans single activation | Partitioned sequential messaging (5.0), global partitioning, exclusive-node processing, group-id → partition key |
| MT RateLimit / Concurrency filters | `RateLimitEndpoint`, `MaximumParallelMessages`, circuit breaker |
| NSB delayed retries with jitter | `IJitterable` on requeue/scheduled/inline retry continuations |
| Axon DeadlineManager, Quartz, MT scheduler, Modulith Moments | Scheduled messages, `TimeoutMessage`, recurring cron schedules (6.34), timer agents (6.52) |
| Axon scatter-gather query | Scatter-gather saga pattern documented; `BroadcastToAllNodes` for node fan-out |
| MT request client, Darker queries | `InvokeAsync<T>` local and remote, HTTP mediator, query plans, `[Queryable]` |
| Stripe-style idempotency keys | HTTP `Idempotency-Key` logical deduplication (GH-4501/4547), `[Deduplicated]` for messages |
| NSB message versioning via interfaces, Axon upcasters | Message aliases + versioned message forwarding; Marten upcasting |
| MT TestHarness, Axon fixtures, Modulith `Scenario` | Tracked sessions, `StubAllExternalTransports`, Bobcat given/when/then specs |
| Axon DCB (needs Axon Server 2025.1) | Marten DCB (`[BoundaryModel]`/`[DcbModel]`), no server dependency |
| Emmett / Chassaing decider | `[DeciderFunction]`, store-agnostic `[WriteModel]`/`[ReadModel]` |
| Spring Modulith event externalization + republish-on-restart | Outbox + conventional routing; durability agent recovers incomplete sends |
| NSB 10.2 explicit registration / source-generated handler lookup | Pre-generated code (`codegen write`, `TypeLoadMode.Static`), AOT work in flight |
| ServicePulse/ServiceControl, Axon Console, MT Platform | CritterWatch (DLQ triage, conversations, lifecycle, routing diagnostics, scheduled messages) |
| MT/NSB interop | MassTransit and NServiceBus wire interop, CloudEvents |

Take-away: the "big three .NET bus" feature lists are matched or exceeded. The gaps below are
mostly in areas the bus frameworks never went: event-store concerns, consistency semantics,
workflow-as-code, and developer tooling around module boundaries and contracts.

---

## 2. Gaps and better approaches worth borrowing

Ordered by my estimate of value to Critter Stack users. Each has: who does it, what it is, what
the Critter Stack has today, and a sketch of how it could land. Section 6 records what was decided.

### 2.1 Sequence-aware dead lettering (Axon)

**Who:** Axon Framework's `SequencedDeadLetterQueue`. When an event for aggregate X fails in an
event processor, that event *and every later event for X* are dead-lettered as a sequence, while
other aggregates keep flowing. Operators retry the sequence in order, or evict it.

**Today:** Wolverine dead-letters the one failing envelope. In a partitioned-sequential or
strictly-ordered listener, or a Marten subscription, the next message for the same group is then
processed out of order against a read model that never saw the failed one. (Verify the exact
behaviour in `PartitionedSequentialMessaging` before claiming this; the docs don't describe the
failure path.)

**Idea:** a `DeadLetterQueue.KeepSequence()` option on partitioned/ordered endpoints and on
Marten/Polecat/Fisher subscriptions: on failure, park the group id; subsequent envelopes with that
group go straight to the DLQ tagged with the group and a sequence number; CritterWatch's DLQ triage
gets "replay group in order". Fits the existing failure-group work (GH-5209 fingerprints).

### 2.2 Opt-in strong consistency per command / read-your-writes (Commanded)

**Who:** Commanded's `dispatch(cmd, consistency: :strong)` blocks the dispatch until every event
handler/projector marked `consistency: :strong` has processed the resulting events. Booster and
Axon subscription queries solve the same UX problem from the other side.

**Today:** Marten inline projections give this for free; async projections need the caller to use
`WaitForNonStaleProjectionDataAsync`. Nothing in Wolverine.Http or the handler pipeline expresses
"this command's response must wait for projection X".

**Idea:** `[WaitForProjection<OrderSummary>(timeout)]` on an HTTP endpoint or handler, implemented
with the sequence number of the appended events and the daemon's high-water mark. Alternative:
return the global sequence as an `ETag`/`X-Consistency-Token` response header and accept it back on
reads with a `Wait-For` header. The Marten `[WriteAggregate]` chain already knows the appended
events, so the codegen has what it needs.

### 2.3 Live / subscription queries (Axon, Booster, GraphQL subscriptions)

**Who:** Axon's `subscriptionQuery` returns the initial result plus a stream of updates emitted by
query handlers (`QueryUpdateEmitter`). Booster generates GraphQL subscriptions over read models.

**Today:** SignalR transport + Marten subscriptions can be wired by hand. gRPC server streaming
(`IAsyncEnumerable<T>` handlers) is first-class and covers the transport half. No first-class
"query then stream changes" primitive.

**Idea:** a store-agnostic read-model-changes helper (current document, then each new version for
a key, built on projection side effects) that a gRPC streaming handler or an SSE endpoint in
Wolverine.Http returns directly. See section 6: documentation and an example first.

### 2.4 Compensation / routing slips (MassTransit Courier, Eventuate Tram, Temporal)

**Who:** Courier routing slips with `Execute`/`Compensate` activities; Eventuate's saga DSL
(`step().invokeParticipant(...).withCompensation(...)`); Temporal's saga helper.

**Today:** Wolverine sagas are state machines with timeouts. Compensation is hand-written per saga.

**Idea:** folded into wolverine#5405 (durable workflow-as-code) as a per-step failure handler. No
routing-slip style feature. See section 6.

### 2.5 Durable execution / workflow-as-code (Temporal, Restate, Durable Functions, Inngest, DBOS, Lambda durable functions)

**Who:** The fastest-growing category adjacent to CQRS in 2025–2026. Write a workflow as an
ordinary async method; the runtime checkpoints each step and replays on restart. Restate adds
"virtual objects" (keyed single-writer entities with durable state) that look a lot like
event-sourced aggregates plus Wolverine's exclusive-node processing. AWS added durable functions to
Lambda for .NET in 2026, which overlaps Wolverine's serverless story.

**Today:** Wolverine covers the same outcomes with sagas, scheduled messages, outbox and
`ServerlessWithOutbox`, but the programming model is event-driven, not sequential.

**Idea:** not a rewrite, but a `[DurableWorkflow]` handler style: a sequential async method whose
awaits on `IMessageBus.InvokeAsync`, delays and "wait for signal" are compiled (codegen) into a saga
with one state per await, persisted in saga storage. Gives the Temporal UX on Wolverine's existing
durability, with no replay-determinism rule because each step's result is stored, not replayed.
Also a strong AI-agent story: `ai.md` plus durable agent loops is what Inngest/Temporal are selling.
Filed as wolverine#5405; also carries compensation, long-running jobs on `IAgent`, and virtual
actors on `IAgent` as an area to explore.

### 2.6 Crypto-shredding / field-level encryption — covered by Tayra

**Who:** Rails Event Store `EncryptionMapper`, Axon Data Protection, Python `eventsourcing`. **And the
Critter Stack already has an answer:** [Tayra](https://tayra.dev) (Radarleaf Technologies, Babu
Annamalai, Critter Stack co-maintainer) is the officially sanctioned crypto-shredding solution.
Tayra.Marten decorates Marten's serializer so documents and events are encrypted at rest and
decrypted on read; projections and the daemon work unchanged; multi-tenancy and rebuild key prefetch
are handled. Tayra.Wolverine does the same for message bodies, outbox, inbox and dead letters, and
ships an erasure command. Commercial, licence key required, decryption never licence-checked.

**What is left for the Critter Stack:** documentation only. jasperfx#1140 is a docs issue to
reference Tayra from the Marten, Polecat, Fisher and Wolverine docs as the officially sanctioned
crypto-shredding solution, and to note that archiving/compaction is not erasure. No mechanism in
JasperFx.Events or any store.

### 2.7 Module boundary verification and generated architecture docs (Spring Modulith)

**Who:** `ApplicationModules.of(App.class).verify()` fails a test when module A reaches into B's
internals; `Documenter` emits C4/PlantUML module canvases; 2.0 added module-specific Flyway
migrations; `@ApplicationModuleTest` slices the context to one module.

**Today:** Wolverine has `describe`, the event-model `Domain`/module declarations, Bobcat
rendering, and ancillary stores per module. No test-time verification that a module's handlers only
use its own types, and no generated module diagram.

**Idea:** `WolverineModules.Verify(host)` (or a Bobcat assertion) that uses the handler graph plus
the event model's module declarations to fail on cross-module type references other than published
messages; a `describe modules` output in Mermaid/C4. Cheap because the handler graph already knows
every dependency a handler takes. Filed as wolverine#5404.

### 2.8 Roslyn analyzers for handler mistakes (NServiceBus 10, MassTransit.Analyzers)

**Who:** NSB ships analyzers (static handler class warning NSB0033, forgotten `await` on
`context.Send`, saga mapping errors); MassTransit analyzers check message contract initialization.

**Today:** Wolverine reports most convention mistakes at bootstrap or through `describe`; nothing in
the IDE while typing.

**Idea:** `WolverineFx.Analyzers`: non-public `Handle` methods, two `Handle` overloads for one
message in one class, `[SagaIdentity]` missing when a saga message has no `Id`-like property,
returning a type that no route or handler accepts, cascading-message tuple with a `Task` element,
`IMessageBus` resolved from the root container in tests. The handler-discovery diagnostics already
encode the rules; this moves them earlier. Filed as wolverine#5403.

### 2.9 AsyncAPI generation for message endpoints (Springwolf for Spring, Confluent, EventCatalog)

**Who:** Springwolf generates an AsyncAPI document from Spring listeners the way Swashbuckle does
OpenAPI. EventCatalog imports AsyncAPI to render message catalogs.

**Today:** Wolverine.Http produces OpenAPI; `describe` prints routing and endpoints as text.
`EndpointDescriptor` / capabilities already model what is needed.

**Idea:** `wolverine asyncapi` command and `/asyncapi.json` in Wolverine.Http. Dropped, see
section 6.

### 2.10 Long-running job consumers (MassTransit Job Service)

**Who:** MT job consumers: distributed concurrency limit, progress reporting, cancellation, retry,
and (v8.3+) cron-recurring jobs, with job state persisted in a saga.

**Today:** Recurring schedules cover the cron case; agents cover "runs on one node". No standard
shape for "start a job, report progress, cancel it, see it in CritterWatch".

**Idea:** folded into wolverine#5405 with `IAgent` as the execution host. Problem domains people run
as jobs: bulk imports/exports, per-tenant rebuilds and migrations, media processing, rate-limited
third-party syncs, notification campaigns, ML/AI pipelines (batch embeddings, agent loops). Many are
expressible today: embedding generation as an event projection, fan-out by cascading the same
message or recurring messages. Mostly documented examples.

### 2.11 Saga audit trail and visualizer (NServiceBus SagaAudit + ServiceInsight)

**Who:** ServiceInsight shows a saga's state after each message, which message caused each
transition, and timeouts outstanding.

**Today:** CritterWatch has conversations (correlation/causation) and scheduled-message views, but
no saga-centric view and no persisted state history.

**Idea (superseded):** an opt-in audit table. **Decision:** first-class event-sourced sagas on
Marten/Polecat/Fisher instead, so the saga's stream *is* the history and "state after step N" is a
time-travel query. Filed as wolverine#5415, built from the friction list in the Marten docs'
"Process Manager via Handlers" recipe.

### 2.12 Saga correlation by non-identity properties (NServiceBus, MassTransit)

**Who:** NSB `ConfigureHowToFindSaga` maps any saga property to any message property; MT
`CorrelateBy` takes arbitrary expressions, and `.SelectId()` for new instances.

**Today:** `[SagaIdentity]` / `[SagaIdentityFrom]` name the message property that *is* the saga id.
A message carrying only an alternate key needs a translating handler in front.

**Idea:** `[SagaLookup(nameof(OrderSaga.PaymentReference))]`. Dropped, see section 6.

### 2.13 Smaller items

- **Composite events** (MT): a saga step that fires once both `A` and `B` have arrived in any order. Doable today by hand.
- **Request with multiple response types** (MT `Response<Accepted, Rejected>`): Wolverine's railway `Result` types nearly give this already.
- **Event linking to secondary streams** (Rails Event Store `link`): Marten tenancy/stream types cover most uses.
- **Transactional Kafka exactly-once** (Akka Projections): deliberately not done (GH-3149).
- **Feature flags on handlers** (Brighter `[FeatureSwitch]`): a sample-level middleware over `Microsoft.FeatureManagement`.
- **Aggregate passivation / lifespan** (Commanded, Akka): irrelevant while aggregates are rebuilt per command; the snapshot cache opt-in in Marten is the analogue.

---

## 3. Approaches worth noting even where no feature is missing

- **Axon 5 "domain objects without framework code":** entities are plain classes; the framework
  binds via annotations and an `EventAppender` parameter. Wolverine's `[WriteAggregate]` + returning
  events is the same philosophy with less ceremony. Axon arrived in 2025 at the shape Wolverine has
  had since 1.0.
- **Axon 5 reactive `MessageStream` + stateful event handlers:** overlap Marten projections and
  Wolverine sagas; the reactive stream type is a Java-ecosystem concern.
- **Equinox access strategies** (`LatestKnownEvent`, `RollingState`, snapshot-in-stream unfolds):
  a stream whose state is stored as a rolling snapshot with no event history. Marten's
  `SnapshotLifecycle.Inline` plus archiving is the nearest.
- **Commanded's single-process-per-aggregate model:** serialization per aggregate without a
  database lock. Wolverine's partitioned sequential messaging gets there for messages; for HTTP
  the optimistic-concurrency retry policy is the equivalent.
- **Emmett's "workflow" pattern** (decide/evolve process managers that emit commands *and*
  events): maps to `[DeciderFunction]` + saga; a documentation example rather than code.
- **KurrentDB connectors** (declarative sinks to Kafka/Rabbit/HTTP from the store): Marten
  subscriptions + Wolverine routing do this in code.
- **Spring Modulith's "serialized externalization" switch** (2.0): ordered outbox publishing per
  aggregate — Wolverine partitioned publishing already gives per-group order.

---

## 4. Syntax comparison

Condensed, idiomatic samples. Peer samples are from memory of each framework's current docs and
trimmed to the shape, not meant to compile. Wolverine samples are the documented ones.

### 4.1 A command handler that persists and publishes

**Wolverine** (pure function, cascading message, transactional middleware applied by policy)
```csharp
public static class ShipOrderHandler
{
    public static OrderShipped Handle(ShipOrder cmd, [Entity] Order order)
    {
        order.Ship(cmd.ShippedAt);
        return new OrderShipped(order.Id);   // stored + published through the outbox
    }
}
```

**MediatR**
```csharp
public class ShipOrderHandler(IOrderRepository repo, IPublisher publisher) : IRequestHandler<ShipOrder>
{
    public async Task Handle(ShipOrder cmd, CancellationToken ct)
    {
        var order = await repo.Load(cmd.OrderId, ct);
        order.Ship(cmd.ShippedAt);
        await repo.Save(order, ct);
        await publisher.Publish(new OrderShipped(order.Id), ct);   // in-process only
    }
}
```

**MassTransit**
```csharp
public class ShipOrderConsumer(IOrderRepository repo) : IConsumer<ShipOrder>
{
    public async Task Consume(ConsumeContext<ShipOrder> ctx)
    {
        var order = await repo.Load(ctx.Message.OrderId);
        order.Ship(ctx.Message.ShippedAt);
        await repo.Save(order);
        await ctx.Publish(new OrderShipped(order.Id));   // outbox if UseBusOutbox configured
    }
}
```

**NServiceBus**
```csharp
public class ShipOrderHandler(IOrderRepository repo) : IHandleMessages<ShipOrder>
{
    public async Task Handle(ShipOrder message, IMessageHandlerContext context)
    {
        var order = await repo.Load(message.OrderId);
        order.Ship(message.ShippedAt);
        await repo.Save(order);
        await context.Publish(new OrderShipped(order.Id));
    }
}
```

**Brighter**
```csharp
public class ShipOrderHandler(IOrderRepository repo, IAmACommandProcessor bus) : RequestHandlerAsync<ShipOrder>
{
    [RequestLoggingAsync(0, HandlerTiming.Before)]
    [UsePolicyAsync(step: 1, policy: "retry")]
    public override async Task<ShipOrder> HandleAsync(ShipOrder cmd, CancellationToken ct)
    {
        var order = await repo.Load(cmd.OrderId);
        order.Ship(cmd.ShippedAt);
        await repo.Save(order);
        await bus.DepositPostAsync(new OrderShipped(order.Id));   // outbox; ClearOutbox later
        return await base.HandleAsync(cmd, ct);
    }
}
```

**Axon Framework 5** (command handler on the entity; see 4.2)

**Spring Modulith** (plain Spring service + transactional listener)
```java
@Service
class OrderManagement {
    private final ApplicationEventPublisher events;
    @Transactional
    void ship(ShipOrder cmd) {
        var order = orders.load(cmd.orderId()).ship(cmd.shippedAt());
        events.publishEvent(new OrderShipped(order.id()));   // event publication registry = outbox
    }
}
@Externalized("orders::#{#this.id()}")   // also to Kafka/AMQP
record OrderShipped(OrderId id) {}

@Service class Shipping {
    @ApplicationModuleListener   // async, transactional, retried from the registry
    void on(OrderShipped event) { ... }
}
```

**Commanded (Elixir)**
```elixir
defmodule ShipOrderHandler do
  @behaviour Commanded.Commands.Handler
  def handle(%Order{} = order, %ShipOrder{} = cmd), do: Order.ship(order, cmd.shipped_at)
end
# router
dispatch ShipOrder, to: ShipOrderHandler, aggregate: Order, identity: :order_id
```

**Emmett (TypeScript)**
```ts
const handle = CommandHandler({ evolve, initialState });
app.post('/orders/:id/ship', on(async (req) => {
  await handle(eventStore, `order-${req.params.id}`, (state) => decide(shipOrder(req), state));
  return NoContent();
}));
```

**Watermill (Go)**
```go
type ShipOrderHandler struct{ bus *cqrs.EventBus }
func (h ShipOrderHandler) Handle(ctx context.Context, cmd *ShipOrder) error {
    // ...
    return h.bus.Publish(ctx, &OrderShipped{OrderID: cmd.OrderID})
}
cqrs.NewCommandProcessorWithConfig(router, cqrs.CommandProcessorConfig{...}).AddHandlers(cqrs.NewCommandHandler("ShipOrder", h.Handle))
```

Observations: only Wolverine, Axon (via the entity) and Commanded let the handler be a pure
function with persistence and publishing supplied by convention. Everyone else threads a context
object through and calls save/publish explicitly.

### 4.2 Event-sourced aggregate command

**Wolverine + Marten/Polecat/Fisher**
```csharp
public static class ShipOrderHandler
{
    [WriteAggregate]   // or [AggregateHandler]; FetchForWriting, concurrency, append, commit by codegen
    public static OrderShipped Handle(ShipOrder cmd, Order order)
        => order.Status == OrderStatus.Paid
            ? new OrderShipped(cmd.ShippedAt)
            : throw new InvalidOperationException("Not paid");
}

public record Order(Guid Id, OrderStatus Status)   // the aggregate
{
    public static Order Create(OrderPlaced e) => new(e.OrderId, OrderStatus.Placed);
    public Order Apply(OrderPaid e) => this with { Status = OrderStatus.Paid };
    public Order Apply(OrderShipped e) => this with { Status = OrderStatus.Shipped };
}
```

**Axon Framework 5**
```java
@EventSourcedEntity(tagKey = "Order")
class Order {
    @EventTag private OrderId id;
    private Status status;

    @EntityCreator
    Order(OrderPlaced e) { this.id = e.orderId(); this.status = PLACED; }

    @CommandHandler
    void handle(ShipOrder cmd, EventAppender appender) {
        if (status != PAID) throw new IllegalStateException("Not paid");
        appender.append(new OrderShipped(id, cmd.shippedAt()));
    }

    @EventSourcingHandler void on(OrderPaid e)    { status = PAID; }
    @EventSourcingHandler void on(OrderShipped e) { status = SHIPPED; }
}
// configurer.registerEntity(EventSourcedEntityModule.declarative(OrderId.class, Order.class)...)
```

**Commanded**
```elixir
defmodule Order do
  defstruct [:id, status: :new]
  def execute(%Order{status: :paid} = o, %ShipOrder{} = c), do: %OrderShipped{id: o.id, shipped_at: c.shipped_at}
  def execute(%Order{}, %ShipOrder{}), do: {:error, :not_paid}
  def apply(%Order{} = o, %OrderPaid{}),    do: %Order{o | status: :paid}
  def apply(%Order{} = o, %OrderShipped{}), do: %Order{o | status: :shipped}
end
```

**Emmett**
```ts
export const decide = (cmd: OrderCommand, state: Order): OrderEvent[] => {
  switch (cmd.type) {
    case 'ShipOrder':
      if (state.status !== 'Paid') throw new IllegalStateError('Not paid');
      return [{ type: 'OrderShipped', data: { shippedAt: cmd.data.shippedAt } }];
  }
};
export const evolve = (state: Order, { type, data }: OrderEvent): Order => {
  switch (type) {
    case 'OrderPaid':    return { ...state, status: 'Paid' };
    case 'OrderShipped': return { ...state, status: 'Shipped' };
    default: return state;
  }
};
```

**Equinox (F#)**
```fsharp
module Fold =
    type State = { status : Status }
    let initial = { status = New }
    let evolve s = function OrderPaid _ -> { s with status = Paid } | OrderShipped _ -> { s with status = Shipped }
    let fold = Seq.fold evolve
let decide (cmd : Command) (s : Fold.State) =
    match cmd, s.status with
    | Ship at, Paid -> [ OrderShipped { at = at } ]
    | Ship _, _     -> failwith "Not paid"
type Service(resolve : OrderId -> Equinox.Decider<Event, Fold.State>) =
    member _.Ship(id, at) = (resolve id).Transact(decide (Ship at))   // auto-reloads and re-decides on conflict
```

**EventFlow (.NET)**
```csharp
public class OrderAggregate : AggregateRoot<OrderAggregate, OrderId>, IEmit<OrderShipped>
{
    public void Ship(DateTimeOffset at) { if (_status != Paid) throw DomainError.With("Not paid"); Emit(new OrderShipped(at)); }
    public void Apply(OrderShipped e) => _status = Shipped;
}
public class ShipOrderHandler : CommandHandler<OrderAggregate, OrderId, ShipOrder>
{
    public override Task ExecuteAsync(OrderAggregate agg, ShipOrder cmd, CancellationToken ct) { agg.Ship(cmd.At); return Task.CompletedTask; }
}
```

**Rails Event Store (Ruby)** — no aggregate base; AggregateRoot gem optional
```ruby
class Order
  include AggregateRoot
  def ship(at) = raise NotPaid unless @status == :paid; apply OrderShipped.new(data: { at: at })
  on OrderPaid    do |_| @status = :paid end
  on OrderShipped do |_| @status = :shipped end
end
repository.with_aggregate(Order.new, "Order$#{id}") { |o| o.ship(Time.now) }
```

Observations: Wolverine, Commanded, Emmett and Equinox all converge on decide/evolve with the
framework doing load-decide-append. Axon 5 and EventFlow keep behaviour on a stateful object with
an appender/`Emit`. Only Equinox makes the optimistic-concurrency re-decide loop part of the API
(`Transact`); Wolverine does it with an error policy, Marten with `FetchForWriting`.

### 4.3 Saga / process manager with a timeout

**Wolverine** (`src/Samples/OrderSagaSample/OrderSaga.cs`)
```csharp
public record OrderTimeout(string Id) : TimeoutMessage(1.Minutes());

public class Order : Saga
{
    public string? Id { get; set; }

    public static (Order, OrderTimeout) Start(StartOrder order)
        => (new Order { Id = order.OrderId }, new OrderTimeout(order.OrderId));

    public void Handle(CompleteOrder complete) => MarkCompleted();
    public void Handle(OrderTimeout timeout)  => MarkCompleted();

    public static void NotFound(CompleteOrder complete, ILogger<Order> logger)
        => logger.LogInformation("Order {Id} not found", complete.Id);
}
```

**MassTransit state machine**
```csharp
public class OrderStateMachine : MassTransitStateMachine<OrderState>
{
    public State Started { get; private set; }
    public Event<StartOrder> StartOrder { get; private set; }
    public Event<CompleteOrder> CompleteOrder { get; private set; }
    public Schedule<OrderState, OrderTimeout> Timeout { get; private set; }

    public OrderStateMachine()
    {
        InstanceState(x => x.CurrentState);
        Event(() => StartOrder,    x => x.CorrelateById(m => m.Message.OrderId));
        Event(() => CompleteOrder, x => x.CorrelateById(m => m.Message.OrderId));
        Schedule(() => Timeout, x => x.TimeoutTokenId, s => s.Delay = TimeSpan.FromMinutes(1));

        Initially(When(StartOrder).Schedule(Timeout, ctx => new OrderTimeout(ctx.Saga.CorrelationId)).TransitionTo(Started));
        During(Started,
            When(CompleteOrder).Unschedule(Timeout).Finalize(),
            When(Timeout.Received).Finalize());
        SetCompletedWhenFinalized();
    }
}
```

**NServiceBus**
```csharp
public class OrderSaga : Saga<OrderSagaData>,
    IAmStartedByMessages<StartOrder>, IHandleMessages<CompleteOrder>, IHandleTimeouts<OrderTimeout>
{
    protected override void ConfigureHowToFindSaga(SagaPropertyMapper<OrderSagaData> mapper)
        => mapper.MapSaga(s => s.OrderId).ToMessage<StartOrder>(m => m.OrderId).ToMessage<CompleteOrder>(m => m.OrderId);

    public Task Handle(StartOrder m, IMessageHandlerContext ctx) => RequestTimeout<OrderTimeout>(ctx, TimeSpan.FromMinutes(1));
    public Task Handle(CompleteOrder m, IMessageHandlerContext ctx) { MarkAsComplete(); return Task.CompletedTask; }
    public Task Timeout(OrderTimeout state, IMessageHandlerContext ctx) { MarkAsComplete(); return Task.CompletedTask; }
}
```

**Axon**
```java
@Saga
class OrderSaga {
    @Inject transient DeadlineManager deadlines;
    @StartSaga @SagaEventHandler(associationProperty = "orderId")
    void on(OrderStarted e) { deadlines.schedule(Duration.ofMinutes(1), "orderTimeout"); }
    @EndSaga @SagaEventHandler(associationProperty = "orderId")
    void on(OrderCompleted e) { deadlines.cancelAll("orderTimeout"); }
    @DeadlineHandler(deadlineName = "orderTimeout")
    void onTimeout() { SagaLifecycle.end(); }
}
```

**Commanded process manager**
```elixir
defmodule OrderProcess do
  use Commanded.ProcessManagers.ProcessManager, application: App, name: __MODULE__
  defstruct [:order_id]
  def interested?(%OrderStarted{order_id: id}),   do: {:start, id}
  def interested?(%OrderCompleted{order_id: id}), do: {:stop, id}
  def handle(%OrderProcess{}, %OrderStarted{order_id: id}), do: %ScheduleTimeout{order_id: id, in: :timer.minutes(1)}
  def apply(%OrderProcess{} = p, %OrderStarted{order_id: id}), do: %OrderProcess{p | order_id: id}
end
```

**Temporal (.NET)** — the durable-execution shape for the same requirement
```csharp
[Workflow]
public class OrderWorkflow
{
    private bool _completed;
    [WorkflowRun]
    public async Task RunAsync(string orderId)
    {
        var done = await Workflow.WaitConditionAsync(() => _completed, TimeSpan.FromMinutes(1));
        if (!done) await Workflow.ExecuteActivityAsync((OrderActivities a) => a.Cancel(orderId), opts);
    }
    [WorkflowSignal] public Task Complete() { _completed = true; return Task.CompletedTask; }
}
```

**Restate (TypeScript) virtual object**
```ts
const order = object({
  name: 'order',
  handlers: {
    start: async (ctx: ObjectContext) => { ctx.set('state', 'started'); ctx.objectSendClient(order, ctx.key, { delay: 60_000 }).timeout(); },
    complete: async (ctx: ObjectContext) => ctx.set('state', 'completed'),
    timeout: async (ctx: ObjectContext) => { if ((await ctx.get('state')) !== 'completed') ctx.set('state', 'cancelled'); },
  },
});
```

Observations: Wolverine's saga is the shortest of the message-driven forms because the timeout is
just a scheduled message and identity is by convention. MassTransit is the most explicit (states,
events, schedules all declared). The durable-execution forms read top-to-bottom as one method, which
is the appeal section 2.5 is about.

### 4.4 Projection / read model

**Marten** (same API over Polecat and Fisher)
```csharp
public class OrderSummaryProjection : SingleStreamProjection<OrderSummary, Guid>
{
    public static OrderSummary Create(OrderPlaced e) => new() { Id = e.OrderId, Status = "Placed" };
    public void Apply(OrderShipped e, OrderSummary s) => s.Status = "Shipped";
}
// opts.Projections.Add<OrderSummaryProjection>(ProjectionLifecycle.Async);
```

**Axon** (stateless event handler writing to a JPA repository)
```java
@ProcessingGroup("orders")
class OrderSummaryProjector {
    @EventHandler void on(OrderPlaced e)  { repo.save(new OrderSummary(e.orderId(), "Placed")); }
    @EventHandler void on(OrderShipped e) { repo.findById(e.orderId()).ifPresent(s -> s.setStatus("Shipped")); }
    @QueryHandler OrderSummary handle(FindOrder q) { return repo.findById(q.id()).orElse(null); }
}
```

**Commanded**
```elixir
defmodule OrderSummaryProjector do
  use Commanded.Projections.Ecto, application: App, repo: Repo, name: "order_summary"
  project %OrderPlaced{} = e, _meta, fn multi -> Ecto.Multi.insert(multi, :s, %OrderSummary{id: e.order_id, status: "Placed"}) end
  project %OrderShipped{} = e, _meta, fn multi -> Ecto.Multi.update(multi, :s, change(get(e.order_id), status: "Shipped")) end
end
```

**Emmett** (Pongo, a Marten-like document store on Postgres)
```ts
const orderSummaryProjection = pongoSingleStreamProjection({
  collectionName: 'order_summaries',
  canHandle: ['OrderPlaced', 'OrderShipped'],
  evolve: (doc: OrderSummary | null, { type, data }: OrderEvent) =>
    type === 'OrderPlaced' ? { id: data.orderId, status: 'Placed' } : { ...doc!, status: 'Shipped' },
});
```

**Rails Event Store**
```ruby
RailsEventStore::Projection
  .from_stream("Order$#{id}")
  .init(-> { { status: nil } })
  .when(OrderPlaced,  ->(state, _) { state[:status] = "Placed" })
  .when(OrderShipped, ->(state, _) { state[:status] = "Shipped" })
  .run(event_store)
```

**Eventuous**
```csharp
public class OrderSummaryProjection : MongoProjector<OrderSummary>
{
    public OrderSummaryProjection(IMongoDatabase db) : base(db)
    {
        On<OrderPlaced>(b => b.InsertOne.Document((s, e) => new OrderSummary { Id = s.GetId(), Status = "Placed" }));
        On<OrderShipped>(b => b.UpdateOne.DefaultId().Update((e, u) => u.Set(x => x.Status, "Shipped")));
    }
}
```

Observations: Marten's `Create`/`Apply` convention is as terse as Emmett's `evolve` and ahead of
Axon/Commanded, which push the storage calls into the handler. Axon's co-located `@QueryHandler`
is the one idea worth noting (the read side owns its query API), which Wolverine covers with
`[ReadAggregate]`/`[Entity]` on HTTP endpoints.

### 4.5 Specification / test

**Bobcat on Wolverine**
```csharp
[BobcatFeature("Orders")]
public class shipping_an_order(AppFixture app) : WolverineSpec(app.Host)
{
    [Fact]
    public async Task a_paid_order_ships()
    {
        var id = Guid.NewGuid();
        await GivenEvents<Order>(id, new OrderPlaced(id), new OrderPaid(id));
        await WhenReceived(new ShipOrder(id));
        ThenEvents(typeof(OrderShipped));
        ThenMessageSent<NotifyCustomer>();
    }
}
```

**Axon 5 test fixture**
```java
fixture.given().event(new OrderPlaced(id)).event(new OrderPaid(id))
       .when().command(new ShipOrder(id))
       .then().events(new OrderShipped(id, at));
```

**MassTransit test harness**
```csharp
await using var provider = new ServiceCollection()
    .AddMassTransitTestHarness(x => x.AddConsumer<ShipOrderConsumer>()).BuildServiceProvider(true);
var harness = provider.GetRequiredService<ITestHarness>();
await harness.Start();
await harness.Bus.Publish(new ShipOrder(id));
(await harness.Consumed.Any<ShipOrder>()).ShouldBeTrue();
(await harness.Published.Any<OrderShipped>()).ShouldBeTrue();
```

**NServiceBus TestableMessageHandlerContext**
```csharp
var context = new TestableMessageHandlerContext();
await new ShipOrderHandler(repo).Handle(new ShipOrder(id), context);
context.PublishedMessages.Single().Message.ShouldBeOfType<OrderShipped>();
```

**Spring Modulith `Scenario`**
```java
@ApplicationModuleTest
class OrderTests {
    @Test void shipsAndNotifies(Scenario scenario) {
        scenario.stimulate(() -> orders.ship(new ShipOrder(id)))
                .andWaitForEventOfType(OrderShipped.class)
                .toArriveAndVerify(e -> assertThat(e.id()).isEqualTo(id));
    }
}
// architecture: ApplicationModules.of(Application.class).verify();
```

**Commanded**
```elixir
test "a paid order ships" do
  :ok = App.dispatch(%PlaceOrder{order_id: id})
  :ok = App.dispatch(%PayOrder{order_id: id})
  :ok = App.dispatch(%ShipOrder{order_id: id})
  assert_receive_event(App, OrderShipped, fn e -> assert e.order_id == id end)
end
```

**Emmett**
```ts
const given = DeciderSpecification.for({ decide, evolve, initialState });
given([orderPlaced(id), orderPaid(id)])
  .when(shipOrder(id))
  .then([orderShipped(id)]);
```

Observations: Bobcat and Axon's fixture are the only ones that read as a specification and render
as documentation; Emmett's `DeciderSpecification` is the closest pure-function equivalent. Spring
Modulith's `Scenario` adds the "wait for the async consequence" step that Wolverine's tracked
sessions do implicitly. Nobody but Modulith ships architecture verification in the same test
toolkit (see 2.7).

---

## 5. Shortlist as filed

Filed 2026-11-06:

| Item | Issue |
|---|---|
| 2.6 crypto-shredding: Tayra is the sanctioned solution; #1140 = docs referencing it | https://github.com/JasperFx/jasperfx/issues/1140 |
| 2.2 read-your-writes for async projections | https://github.com/JasperFx/wolverine/issues/5401 |
| 2.1 sequence-aware dead lettering | https://github.com/JasperFx/wolverine/issues/5402 |
| 2.8 Roslyn analyzers | https://github.com/JasperFx/wolverine/issues/5403 |
| 2.7 module verification + diagram | https://github.com/JasperFx/wolverine/issues/5404 |
| 2.5 durable workflow-as-code | https://github.com/JasperFx/wolverine/issues/5405 |
| 2.11 first-class event-sourced sagas (replaces the audit-table idea) | https://github.com/JasperFx/wolverine/issues/5415 |

Sources consulted for current state (beyond framework docs from memory):
- Axon Framework 5.0 release: https://www.axoniq.io/blog/release-of-axon-framework-5-0 ; DCB in AF5: https://www.axoniq.io/blog/dcb-in-af-5 ; Axon Server 2025.1: https://www.axoniq.io/blog/axon-server-future-proof-event-store
- MassTransit v9 announcement: https://masstransit.io/introduction/v9-announcement
- NServiceBus 10.2.0 release: https://discuss.particular.net/t/nservicebus-10-2-0-minor-release-available/4626
- Spring Modulith 2.0 GA: https://spring.io/blog/2025/11/21/spring-modulith-2-0-ga-1-4-5-and-1-3-11-released/ ; 2.1 release notes: https://github.com/spring-projects/spring-modulith/releases/tag/2.1.0
- Commanded usage guide (consistency): https://commanded.hexdocs.pm/usage.html
- Darker docs: https://brightercommand.gitbook.io/paramore-brighter-documentation/darker-configuration/darkerbasicconfiguration
- Emmett: https://github.com/event-driven-io/emmett
- Tayra: https://tayra.dev ; https://docs.tayra.dev/integrations/marten ; https://docs.tayra.dev/integrations/wolverine
- Durable execution landscape 2026: https://www.youngju.dev/blog/culture/2026-05-25-durable-workflow-temporal-inngest-trigger-hatchet-restate-dbos-2026-deep-dive.en ; AWS Lambda durable functions: https://aws.amazon.com/blogs/compute/building-fault-tolerant-long-running-application-with-aws-lambda-durable-functions

---

## 6. Decisions from the 2026-11-06 walkthrough with Jeremy

| Item | Decision |
|---|---|
| 2.3 live / subscription queries | Doable today with gRPC server streaming or the SignalR transport plus projection side effects. Documentation and an example, not a feature. Syntactic sugar (a read-model-changes helper) is fine but **post-7.0**. No issue filed. |
| 2.4 compensation / routing slips | Fold entirely into wolverine#5405 (durable workflow-as-code). No routing-slip style feature; Jeremy does not like MassTransit's approach. |
| 2.9 AsyncAPI generation | Dropped. Very low priority; only conceivable value was Terraform/Pulumi generation, and the tooling for that is one beta Kafka-only plugin (ZenWave SDK asyncapi-ops), nothing for Pulumi, SQS, ASB or Rabbit. Wolverine's `AutoProvision` already makes the app the topology source of truth. |
| 2.10 long-running job consumers | No separate feature. Covered by wolverine#5405 with `IAgent` as the execution host; comment added there. New area to explore: **virtual actors on top of `IAgent`**. Embedding generation = event projections; fan-out = cascading the same message or recurring messages. Mostly documented examples. |
| 2.11 saga audit trail / visualizer | Not an audit table. Instead: **first-class event-sourced sagas** on Marten/Polecat/Fisher so the stream is the "saga state at every step" history. Filed as https://github.com/JasperFx/wolverine/issues/5415; per-step state = store **time travel** on the saga stream. Built from the friction list in the Process Manager via Handlers recipe. |
| 2.12 saga lookup by non-identity property | Dropped. Not a priority, nobody has asked; the translating-handler workaround stands. Jeremy dislikes the NServiceBus saga model. |
| 2.13 small items | All dropped or example-only: composite events and multi-response replies are documentation conventions (sagas / railway `Result`), event linking and aggregate passivation dropped, Kafka exactly-once stays a deliberate no (GH-3149), feature flags on handlers only as a sample if asked. |

**Net result:** filed wolverine#5401, #5402, #5403, #5404, #5405 (also carries compensation, long-running jobs on `IAgent`, virtual actors to explore), #5415 (event-sourced sagas, time travel for per-step state); jasperfx#1140 is docs pointing at Tayra. Everything else is documentation/examples or dropped.

Later context (as of 2026-11-29, from memory notes): #5415 is settled; #5405 was put on hold in favour of sagas + compensation vs Temporal/Restate samples; long-running jobs became `IJob : IAgent` on a `jobs://` family (wolverine#5630/#5631/#5632).
