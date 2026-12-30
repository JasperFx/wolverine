# Wolverine Internals

This page is for people who want to know how Wolverine works inside: contributors, people chasing an odd problem through a
stack trace, and anyone about to extend it. If you only want to *use* Wolverine, [Runtime Architecture](/guide/runtime) is the better
place to start.

Two complete, tested examples build on it:

* [Building a Transport](/guide/extending/transports), to connect Wolverine to a message broker it doesn't support yet
* [Building a Message Store](/guide/extending/message-stores), to keep its inbox and outbox in a database it doesn't support yet

## The Big Picture

```mermaid
flowchart LR
    subgraph app [Your code]
        caller[Endpoints, services...]
        handlers[Message handlers]
    end

    subgraph core [Wolverine]
        bus[MessageBus /<br/>MessageContext]
        routing[Message routing]
        sending[Sending agents]
        listening[Listening agents]
        pipeline[Handler pipeline]
        agents[Durability agents]
    end

    subgraph plugins [Pluggable]
        transport[(ITransport<br/>Rabbit MQ, SQS, Kafka...)]
        store[(IMessageStore<br/>PostgreSQL, RavenDb...)]
    end

    caller --> bus --> routing --> sending --> transport
    transport --> listening --> pipeline --> handlers
    handlers -- cascading messages --> bus
    sending <-- outbox --> store
    listening <-- inbox --> store
    agents <-- recovery, scheduling --> store
```

A *transport* moves messages, a *message store* remembers them, and everything between those two is the same whichever you
choose. Neither knows about the other.

## The Key Abstractions

| Type | What it is |
|------|------------|
| `WolverineOptions` | All of the configuration. Built by `UseWolverine()`, and fixed once the application has started |
| `IWolverineRuntime` | The running application, a singleton. It leads to everything else: options, routing, endpoints, storage, agents |
| `Envelope` | One message on its way to one destination, with its metadata. This is what moves through every other type here |
| `Endpoint` | The configuration of one address that can be sent to or listened to, such as a queue or a topic, identified by a `Uri` |
| `ITransport` | All the endpoints of one kind of broker, and the connection to it |
| `ISendingAgent` | Sends to one endpoint. Adds retries, circuit breaking, buffering and the outbox to a transport's `ISender` |
| `IListeningAgent` | Listens to one endpoint. Starts, pauses and stops a transport's `IListener` |
| `IReceiver` | What a listener gives its messages to. There is one for each endpoint mode |
| `HandlerGraph`, `HandlerChain` | The handlers that were found, and for each message type the model its adapter code is [generated](/guide/codegen) from |
| `IHandlerPipeline` | Takes one received envelope from raw data to being settled |
| `IExecutor` | Runs the handler of one message type, with its timeout and error policies |
| `IContinuation` | What to do with the message now: complete it, retry it, move it to the dead letters... |
| `MessageContext` | The `IMessageBus` of one message that is being handled. Collects what the handler publishes, and sends that afterwards |
| `IMessageStore` | The inbox, outbox, scheduled messages, dead letters and node records |
| `IAgent`, `IAgentFamily` | Work that should run on just one node of the cluster at a time |

## Starting Up

`WolverineRuntime` is an `IHostedService`. The order in which it starts things matters when you write an extension: the storage is ready
before any transport connects, and listeners start after everything they depend on.

```mermaid
flowchart TD
    A[Apply asynchronous extensions] --> C[Find and initialize the message stores]
    C --> D[Compile the handlers]
    D --> E[Migrate the message storage]
    E --> F{Durability mode?}
    F -- Balanced --> G[Start the control endpoint<br/>and register this node]
    F -- Solo --> H[Register the only node<br/>and release all messages to it]
    F -- "Serverless, MediatorOnly" --> I[No node, no agents]
    G --> J[Initialize the transports,<br/>start senders and listeners]
    H --> J
    J --> K[Start the durability and other agents]
    I --> L[Start only what the mode allows]
```

An endpoint's configuration is collected first and applied late. `ListenToRabbitQueue("one").ProcessInline()` only records what
to do, and `Endpoint.Compile()` applies it at start up: first the global defaults and endpoint policies, then the configuration of the endpoint
itself, which therefore wins.

## The Envelope

Wolverine wraps every message in an `Envelope`, a take on the [Envelope Wrapper](https://www.enterpriseintegrationpatterns.com/patterns/messaging/EnvelopeWrapper.html)
pattern. The most important of its members:

| Member | Purpose |
|--------|---------|
| `Id` | Identifies the message, and is how a second delivery is recognized |
| `Message`, `Data` | The .NET object, and the same thing serialized |
| `MessageType`, `ContentType` | Together tell the receiver how to turn `Data` back into `Message` |
| `Destination` | The `Uri` of the endpoint it was sent to, or received at |
| `CorrelationId`, `ConversationId`, `ParentId` | Tie it to the message or request that caused it |
| `TenantId`, `GroupId`, `Headers` | Multi-tenancy, ordering, and anything else |
| `ReplyUri`, `ReplyRequested`, `ResponseId` | Request and reply |
| `ScheduledTime`, `DeliverBy` | Not before, and not after |
| `Attempts` | How often a handler has tried. The error policies count with this |
| `Status`, `OwnerId` | Where it is in the message store. See [below](#durability-and-ownership) |

## Sending a Message

```mermaid
flowchart TD
    publish["PublishAsync(message)"] --> routing["IMessageRouter for the message type<br/>one Envelope for each subscriber"]
    routing --> tx{Inside a handler with<br/>transactional middleware?}

    tx -- Yes --> persist["Outbox rows written in<br/>the handler's own transaction"]
    persist --> commit[The transaction commits]
    commit --> flush[FlushOutgoingMessagesAsync]

    tx -- No --> agent
    flush --> agent{Which ISendingAgent?}

    agent -- Inline --> sender
    agent -- Buffered --> memory[In memory queue] --> sender
    agent -- Durable --> stored[In the outbox] --> memory2[In memory queue] --> sender

    sender["ISender.SendAsync()<br/>(the transport)"] --> broker[(Broker)]
    broker -. "accepted, Durable only" .-> delete[Delete from the outbox]
```

The left hand side is the [transactional outbox](/guide/durability/). Without a transaction, messages that a handler publishes are still held back
until the handler succeeds, but only in memory.

`WolverineRuntime.RoutingFor(messageType)` builds the router for a message type once, from the explicit subscriptions,
the local handlers and the routing conventions, and remembers it. `ISendingAgent` is where everything the brokers have in common lives. When sending
fails often enough, the agent *latches*: it stops trying, pings the `ISender` until it answers again, and then resumes.

## Receiving a Message

A `ListeningAgent` owns everything about one listening endpoint. It builds the `IReceiver` that belongs to the endpoint's mode,
and then asks the endpoint for an `IListener` that feeds it.

```mermaid
flowchart LR
    broker[(Broker)] --> listener["IListener<br/>(the transport)"]
    listener -- "ReceivedAsync()" --> receiver{IReceiver}

    receiver -- InlineReceiver --> pipeline[HandlerPipeline]
    receiver -- BufferedReceiver --> ack1[Ack] --> queue1[In memory queue] --> pipeline
    receiver -- DurableReceiver --> inbox[Store in the inbox] --> ack2[Ack] --> queue2[In memory queue] --> pipeline
    receiver -- NativeAckReceiver --> queue3["In memory queue,<br/>leases renewed"] --> pipeline
```

The agent also stops the listener when too many messages are waiting (*back pressure*), when too many of them fail
(the [circuit breaker](/guide/handlers/error-handling#circuit-breaker)), or when an error policy asks for a pause, and starts it again later.
At shut down it first stops the listener, then lets the messages it already has finish, and only then closes the connection,
because those messages still have to be acknowledged.

## Handling a Message

```mermaid
sequenceDiagram
    participant R as IReceiver
    participant P as HandlerPipeline
    participant E as IExecutor
    participant H as MessageHandler (generated)
    participant C as MessageContext
    participant K as IContinuation

    R->>P: InvokeAsync(envelope, channel)
    P->>C: Take one from the pool
    P->>P: Find the message type, deserialize
    P->>E: ExecuteAsync(context)
    E->>H: HandleAsync(context)
    Note over H: Middleware, your handler,<br/>transactional middleware
    H->>C: Publish, or return cascading messages
    alt It worked
        E-->>P: MessageSucceededContinuation
    else It threw an exception
        E->>C: Forget the published messages
        E->>E: Match the exception with the error policies
        E-->>P: The continuation of that policy
    end
    P->>K: ExecuteAsync(context, runtime, now, activity)
    K->>C: Flush, complete, defer, reschedule...
```

The executor decides *what* should happen and the continuation makes it happen. These are the usual ones:

| Continuation | Result |
|--------------|--------|
| `MessageSucceededContinuation` | Sends the cascading messages, then completes the message |
| `RetryInlineContinuation` | Tries again right away, or after a short pause, keeping the message |
| `RequeueContinuation` | Puts the message at the end of its queue |
| `ScheduledRetryContinuation` | Schedules another attempt for later |
| `MoveToErrorQueue` | Moves the message to the dead letters |
| `DiscardEnvelope` | Completes the message without having handled it |
| `PauseListenerContinuation` | Stops the listener for a while |

They settle the message through the `MessageContext`, which talks to an `IChannelCallback`. That is the listener itself for an inline
endpoint, and the receiver for the others. Optional interfaces tell Wolverine what else the
channel can do, such as `ISupportDeadLetterQueue` and `ISupportNativeScheduling`. When it can't, Wolverine does the job with the message store.

## Durability and Ownership

A message in the inbox goes through these states:

```mermaid
stateDiagram-v2
    direction LR
    [*] --> Incoming: Received by a durable listener,<br/>or published to a durable local queue
    [*] --> Scheduled: Published with a scheduled time
    Scheduled --> Incoming: Due
    Incoming --> Handled: The handler succeeded
    Incoming --> Scheduled: Scheduled retry
    Incoming --> DeadLetter: The error policies gave up
    DeadLetter --> Incoming: Replayed
    Handled --> [*]: Expired
    DeadLetter --> [*]: Discarded, or expired
```

`Handled` messages stay for a while to detect duplicates. The outbox is simpler: a message is in it until the broker has accepted it.

Every row also has an *owner*, which is the number of the node that is working on the message. Owner `0`
(`TransportConstants.AnyNode`) means that nobody is. This is all there is to crash recovery:

```mermaid
sequenceDiagram
    participant N1 as Node 1
    participant S as IMessageStore
    participant L as Any other node
    participant D as Durability agent on node 2

    N1->>S: Store the message, owner = 1
    Note over N1: Crashes
    L->>S: Find nodes without a recent heartbeat
    L->>S: Delete node 1, and release what it owned (owner = 0)
    D->>S: Find messages with owner 0
    D->>S: Claim them, owner = 2
    Note over D: Only one node can win the claim
    D->>D: Handle or send them
```

The same agent looks after scheduled messages, replayed dead letters and expired rows. It wakes up every
`DurabilitySettings.ScheduledJobPollingTime`, which is 5 seconds by default.

This gives you *at least once* delivery. A node can crash after the work is done and before the message is marked as handled, unless
[transactional middleware](/guide/durability/) does both in one transaction.

## Nodes, Agents and Leader Election

In `DurabilityMode.Balanced`, the default, every running instance of the application registers itself as a `WolverineNode`. The nodes elect a leader,
and the leader divides the *agents* over them. An agent is anything that should run in one place only: the
durability agent of a database, a listener that has to process messages in strict order, or a Marten projection.

```mermaid
sequenceDiagram
    participant A as Node A
    participant S as INodeAgentPersistence
    participant B as Node B

    loop Every HealthCheckPollingTime (10 seconds)
        A->>S: MarkHealthCheckAsync()
        B->>S: MarkHealthCheckAsync()
        A->>S: TryAttainLeadershipLockAsync()
        S-->>A: Yes, or still
        B->>S: TryAttainLeadershipLockAsync()
        S-->>B: No
    end

    Note over A: The leader
    A->>S: LoadNodeAgentStateAsync()
    A->>A: IAgentFamily.EvaluateAssignmentsAsync()
    A->>B: Start this agent (through B's control endpoint)
    B->>B: IAgentFamily.BuildAgentAsync(), IAgent.StartAsync()
    B->>S: AddAssignmentAsync()
```

Any node that finds another one without a heartbeat for longer than `StaleNodeTimeout` (one minute) deletes it, unless
[it could not write its own either](/guide/durability/leadership-and-troubleshooting#when-the-database-goes-away). Only the leader itself is
protected: it takes a new leader to delete the old one.

An `IAgentFamily` knows which agents there are and how to spread them, and an agent's `Uri` has the family's scheme. The nodes talk to each other
through *control endpoints*, which most message stores and some transports provide. `opts.UseTcpForControlEndpoint()` adds one when yours do not. See
[Troubleshooting and Leadership Election](/guide/durability/leadership-and-troubleshooting) for what to do when it doesn't go as planned, and
register an `IAgentFamily` of your own in the IoC container to have Wolverine distribute your own background work.

`DurabilityMode.Solo` skips all of this. The only node runs every agent, which makes it start faster and the natural choice for development and tests.

## Where to Find It

| Topic | In `src/Wolverine` |
|-------|--------------------|
| Start up and shut down | `Runtime/WolverineRuntime.HostService.cs` |
| Publishing and the outbox | `Runtime/MessageBus.cs`, `Runtime/MessageContext.cs` |
| Routing | `Runtime/Routing` |
| Endpoints and their configuration | `Configuration/Endpoint.cs`, `Configuration/ListenerConfiguration.cs` |
| Sending agents | `Transports/Sending`, `Persistence/Durability/DurableSendingAgent.cs` |
| Listening agent and receivers | `Transports/ListeningAgent.cs`, `Runtime/WorkerQueues` |
| Pipeline and executor | `Runtime/HandlerPipeline.cs`, `Runtime/Handlers/Executor.cs` |
| Error policies | `ErrorHandling` |
| Handler discovery and code generation | `Configuration/HandlerDiscovery.cs`, `Runtime/Handlers/HandlerChain.cs` |
| Message store contracts | `Persistence/Durability` |
| Nodes and agents | `Runtime/Agents` |
