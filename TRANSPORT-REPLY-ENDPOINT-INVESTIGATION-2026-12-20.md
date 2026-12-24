# Reply-endpoint / refused-subscription audit across Wolverine transports (2026-12-20)

Follow-up to MQTT #6756 (fixed by #6757, merged as 936f8b88f) and its follow-ups #6792 (fail fast without a reply
endpoint) and #6793 (cross-application reply-topic collision). Read-only investigation of `origin/main` at
936f8b88f. All `file:line` references are against that commit, relative to `src/`.

Problems checked (from #6756):

| | Problem |
|---|---|
| **A** | A per-node system reply endpoint is always declared/subscribed, with no opt-out and no prefix, so a broker with resource permissions refuses it |
| **B** | The refusal is ignored and turns into a reconnect / restart loop that takes other listeners or senders down |
| **C** | No backoff for a connection/listener that dies right after (re)connecting |
| **D** | Reply endpoint still declared in `Serverless` / `ServerlessWithOutbox` |
| **E** | Reply endpoint name derived from the node number only, so two applications on one broker collide in `Balanced` mode |
| **F** | Without a reply endpoint, `InvokeAsync<T>` just times out with no clear message |
| **G** | A refused subscription / permission error is not visible in the transport's health check |

Legend: **SAME** = same problem as MQTT had; **PARTIAL** = some of it; **FINE** = already handled; **N/A** = the
transport has no such thing. `[code]` = certain from reading the code; `[test]` = needs a broker test to confirm
the runtime behaviour.

## 1. Summary table

| Transport | A: always-on, no opt-out/prefix | B: refusal -> loop | C: backoff | D: serverless | E: cross-app name | F: InvokeAsync w/o reply | G: health |
|---|---|---|---|---|---|---|---|
| **MQTT** (after #6757, reference) | FINE | FINE | FINE | FINE | SAME (#6793) | SAME (#6792) | FINE |
| **RabbitMQ** | PARTIAL: opt-out, no prefix `[code]` | PARTIAL: channel-level redeclare loop, other channels unaffected `[test]` | SAME on channel-only rebuild `[code]`/`[test]` | FINE (GH-5053) | FINE (GUID) | SAME `[code]` | SAME: connection-only `[code]` |
| **Azure Service Bus** | PARTIAL: on by default, opt-out + `SystemQueuePrefix` `[code]` | PARTIAL: no loop, 1 error/sec forever `[code]` | PARTIAL: 1s cap; 5s when entity missing `[code]` | SAME `[code]` | FINE (service name) | SAME `[code]` | SAME, and the probe itself needs Manage `[code]`/`[test]` |
| **AWS SQS** | FINE: opt-in, prefix `[code]` | PARTIAL: startup fails, no loop `[code]` | PARTIAL: shared loop, 1s cap `[code]` | SAME when enabled `[code]` | FINE (service name) | SAME `[code]` | PARTIAL: probes one queue `[code]` |
| **AWS SNS** | N/A (send only) | N/A | N/A | N/A | N/A | SAME, always: SNS has no reply endpoint `[code]` | N/A |
| **GCP Pub/Sub** | FINE: opt-in; prefix on subscription only `[code]` | FINE: exp. backoff, gives up after 5 `[code]` | FINE `[code]` | SAME when enabled `[code]` | SAME: `wlvrn.responses.{node}`, no service name `[code]` | SAME `[code]` | SAME: no health check at all `[code]` |
| **NATS** | SAME: always on, no opt-out, no prefix `[code]` | Probably N/A: server keeps connection on a SUB permission violation `[test]` | N/A (NATS.Net reconnect) | PARTIAL: subject only, reply-uri still stamped `[code]` | FINE (GH-4279) | N/A (always has a subject) | SAME: async SUB refusal not seen `[code]`/`[test]` |
| **Redis** | SAME: on by default, opt-out, no key prefix `[code]` | PARTIAL: startup fails without AutoProvision; NOPERM at runtime = 1 error/sec `[code]`/`[test]` | PARTIAL: shared loop, 1s cap `[code]` | SAME, and leaks a stream per cold start `[code]` | FINE (service name) | SAME when opted out `[code]` | SAME: connection-only `[code]` |
| **Kafka** | N/A (no system topic) | FINE: auth failure -> rebuild 5s..2m `[code]` | FINE `[code]` | N/A | Reply falls back to a consumer-group topic (see 3.1) | SAME `[code]` | FINE (GH-6227) `[code]` |
| **Pulsar** | N/A (no system topic) | Probably FINE: DotPulsar faults on auth errors `[test]` | DotPulsar's own `[test]` | N/A | Reply falls back to an app subscription (see 3.1) | SAME `[code]` | SAME: only checks `Client != null` `[code]` |
| **SignalR** (server and client) | N/A | N/A | FINE (`WithAutomaticReconnect`) | N/A | N/A | N/A (the hub is its own reply endpoint) | N/A |
| **DB queues** (PostgreSQL, SQL Server, MySQL, Oracle, SQLite; NSB/MassTransit flavours) | N/A | N/A | Shared loop / polling pause | N/A | Reply falls back to an app queue (see 3.1) | SAME `[code]` | not in scope |
| **Database control transport** (`dbcontrol://{UniqueNodeId}`) | N/A (a row, not a broker object) | N/A | N/A | N/A | FINE (GUID) | N/A | N/A |
| **HTTP / gRPC transports** | N/A | N/A | N/A | N/A | N/A | FINE (inline reply, `IInlineRequestReplyEndpoint`) | N/A |

**Short version.** The only transports with MQTT's core shape (a system reply endpoint on by default that a
permissioned broker refuses) are **NATS** (no opt-out at all), **Redis** (opt-out, no prefix, and it fails
startup without AutoProvision), **RabbitMQ** (opt-out, no prefix, possible channel-level redeclare loop) and
**Azure Service Bus** (opt-out and prefix exist, but on by default and logged once a second forever). None of
them has MQTT's specific failure mode, where one refusal kills a connection shared by every listener and sender
and the client reconnects in a tight loop. AMQP 0-9-1 refusals close only a channel, and ASB, SQS, Redis and
Pub/Sub refusals are request-level errors. Two problems appear in almost every transport and are best fixed once
in core: **F** (no fail-fast when there is no reply-uri) and **G** (a refused or dead reply listener does not show
in any ASP.NET health check). **D** is a copy-paste gap in ASB, SQS, Redis and Pub/Sub that RabbitMQ (GH-5053)
and now MQTT (#6757) have already closed. **E** remains only in MQTT (#6793) and GCP Pub/Sub.

## 2. Core plumbing (shared by every transport)

- `Wolverine/Transports/TransportBase.cs:68-78`. The default `ReplyEndpoint()` returns no listener, the single
  listener, or the `UseForReplies()` listener, else **the first listener**. A transport without a dedicated reply
  endpoint therefore uses an ordinary application listener as its reply address without saying so. See 3.1.
- `Wolverine/Runtime/WolverineRuntime.HostService.cs:1120-1131` and
  `Wolverine/Configuration/EndpointCollection.cs:840`. Each sending agent gets `transport.ReplyEndpoint()?.Uri`
  of **its own transport**. No transport borrows another's reply endpoint, which is why SNS never has one.
- `Wolverine/Runtime/Routing/MessageRoute.cs:203` stamps `envelope.ReplyUri = sender.ReplyUri`. The receiver
  answers only when `ReplyUri != null` (`Wolverine/Runtime/MessageContext.cs:1532`). A null reply-uri therefore
  makes `InvokeAsync<T>` wait out its timeout for certain `[code]`.
- `MessageRoute.cs:356-379` (`sendAndAwaitReplyAsync`) already fails fast in the serverless modes (GH-5016). It
  does **not** check `Sender.ReplyUri == null` in the other modes, nor whether the reply endpoint's listener is
  actually `Accepting`. That is the generic form of F and #6792.
- `Wolverine/Runtime/RemoteInvocation/ResponseHandler.cs:64-80`. A reply that arrives at a node with no matching
  `ReplyListener` "falls through to normal handler execution". A reply delivered to the wrong node or the wrong
  application is not lost loudly: the requester simply times out.
- `Wolverine/Transports/BrokerTransport.cs:110-177`. `InitializeAsync` retries `startupAsync` up to 20 times,
  5 s apart, within `BrokerInitializationTimeout`, then throws `BrokerInitializationException`. A refused
  **create** under AutoProvision (ASB, SQS, Redis, Pub/Sub) therefore fails host start-up after the budget. That
  is loud and bounded, but it is not a loop. `BrokerTransport.IdentifierPrefix` / `MaybeCorrectName`
  (`BrokerTransport.cs:67-77`) exists, yet no transport applies it to its reply endpoint name. ASB and SQS have
  their own `SystemQueuePrefix`.
- `Wolverine/Transports/BackgroundReceiveLoop.cs:188-245` is the shared receive loop used by SQS, Kafka, Redis,
  PostgreSQL and SQL Server queues. Any non-"entity missing" failure, permission denied included, is logged at
  Error **on every iteration**, and the back-off is capped at **1 s** (`backoffFor`, lines 238-243). A permanent
  permission refusal is therefore an error line every second for the life of the process. There is no
  "not authorized" classification like `IsEntityMissing` (line 41).
- Health:
  - `Wolverine.HealthChecks/WolverineTransportsHealthCheck.cs` only aggregates each transport's
    `WolverineTransportHealthCheck`.
  - `Wolverine.HealthChecks/WolverineListenerHealthCheck.cs:90` fails only when **all** listeners are Stopped, and
    looks at neither `ConnectionState` nor `ReceiveLoopStatus`.
  - Per-listener `ConnectionState` (`IReportConnectionState`) and `ReceiveLoopStatus` are collected in
    `EndpointCollection.cs:220-262` (`EndpointHealthSnapshot`, which CritterWatch reads). No ASP.NET health check
    reads them.

  One core change (degrade when a `Role == System` / `IsUsedForReplies` listener, or any listener, reports
  `Disconnected`, `EntityMissing` or `Faulted`) would cover ASB, SQS, Redis, Kafka, Pub/Sub, Pulsar, NATS and
  RabbitMQ at once.
- Start-up order: in `Balanced` mode the node registers, and receives its small elected `AssignedNodeNumber`,
  **before** the transports start (`WolverineRuntime.HostService.cs:390-399`, GH-4734). Names built from
  `AssignedNodeNumber` alone are therefore "1", "2" and so on in every application. That is the root of E.

## 3. Detailed findings per transport

### 3.1 Cross-cutting: the fallback reply endpoint is a shared, competing-consumer endpoint

When a transport has no dedicated reply endpoint, because it never had one (Kafka, Pulsar, DB queues) or because
the user opted out (Rabbit `DisableSystemRequestReplyQueueDeclaration`, ASB/Redis `SystemQueuesAreEnabled(false)`,
SQS default, MQTT `DisableSystemRequestReplyTopicDeclaration`), `TransportBase.ReplyEndpoint()` hands back the
first application listener. On more than one node, that listener is consumed competitively:

- Kafka consumer group = `ServiceName` (`Kafka/Wolverine.Kafka/Internals/KafkaTransport.cs:144`).
- Pulsar default subscription `"Wolverine"`, `Exclusive` (`Pulsar/Wolverine.Pulsar/PulsarEndpoint.cs:40-41`).
- DB queue tables are shared by every node.
- Rabbit, ASB and SQS application queues are shared by every node.

The reply reaches some node of the application, usually not the one waiting, and `ResponseHandler.Complete`
falls through, so `InvokeAsync<T>` times out intermittently. `[code]` for the mechanism. How often it happens is
`[test]`. This is the "two apps or two nodes share a reply endpoint" problem of #6793, in its general form. The
fix is a core warning, or a refusal in `InvokeAsync<T>`, when the reply endpoint is not `IsUsedForReplies` and the
node is not alone.

### 3.2 RabbitMQ (the reference, verified rather than assumed)

- **A, PARTIAL `[code]`.**
  - `Transports/RabbitMQ/Wolverine.RabbitMQ/Internal/RabbitMqTransport.cs:382-415` declares
    `wolverine.response.{Guid}`: `System` role, `AutoDelete`, `x-expires` of 30 min. It is skipped by
    `DisableSystemRequestReplyQueueDeclaration()` (`RabbitMqTransportExpression.cs:442-447`, flag at
    `RabbitMqTransport.cs:226`).
  - **No prefix.** The name is a literal and does not go through `MaybeCorrectName` / `IdentifierPrefix`. A vhost
    user whose `configure` permission regex is `^myapp\..*` is refused.
  - Because the queue is `AutoDelete`, the listener declares it **even with AutoProvision off**
    (`RabbitMqListener.cs:449-453`), so turning AutoProvision off does not avoid the refusal.
  - `EnableWolverineControlQueues()` (`RabbitMqTransportExpression.cs:481-504`) declares
    `wolverine.control.{AssignedNodeNumber}`, with no prefix either. That number is read at configuration time,
    so it is the per-process hash, not the elected number, and is effectively unique.
- **B, PARTIAL `[test]`.**
  - A refused `queue.declare` (403 ACCESS_REFUSED) closes **the channel**, not the connection. The flow:
    `RabbitMqChannelAgent.cs:202-220` -> `RabbitMqListener.HandleUnexpectedChannelShutdown` (`RabbitMqListener.cs:585-609`)
    -> while the connection is live, an **immediate** `ReconnectedAsync` (`:624-647`) -> `CreateAsync` ->
    re-declare -> refused again -> the channel closes again.
  - From the code this is a tight channel-level re-declare loop with no delay. Only that listener's channel is
    affected; other listeners and senders on the connection carry on. Needs a broker test with a restricted
    vhost user. Start-up may fail first, which ends the loop on disposal.
  - Under AutoProvision the admin-channel declare in `RabbitMqQueue.InitializeAsync` (`RabbitMqQueue.cs:357-402`)
    throws instead, and BrokerTransport's bounded retry fails start-up.
- **C, SAME on the channel-only path `[code]`.** `ConnectionMonitor.RebuildRetryDelays`
  (`ConnectionMonitor.cs:48`, 248-300) backs off only on **connection** recovery. The channel-only rebuild in
  `HandleUnexpectedChannelShutdown` has no delay.
- **D, FINE.** `RabbitMqTransport.cs:384-393` (GH-5053).
- **E, FINE.** GUID name (`RabbitMqTransport.cs:395-397`).
- **F, SAME `[code]`.** With the reply queue disabled, `ReplyEndpoint()` is the base fallback (3.1), or null
  when there is no Rabbit listener, which means a timeout.
- **G, SAME `[code]`.** `RabbitMqHealthCheck.cs:23-80` checks only whether the listening and sending
  **connections** are up or blocked. A dead or refused channel is invisible to it. Agent state shows up only in
  `EndpointHealthSnapshot`.

### 3.3 Azure Service Bus

- **A, PARTIAL `[code]`.**
  - `AzureServiceBusTransport.cs:403-434` builds `wolverine.response.{ServiceName}.{node}` (and
    `wolverine.retries.{ServiceName}`) whenever `SystemQueuesEnabled`, which defaults to **true**
    (`AzureServiceBusTransport.cs:151`).
  - Opt-out: `SystemQueuesAreEnabled(false)` (`AzureServiceBusConfiguration.cs:317-321`).
  - Prefix: `SystemQueuePrefix(...)` (`AzureServiceBusConfiguration.cs:369-384`, `AzureServiceBusTransport.cs:168-181`).
  - The queue is created only under AutoProvision (`Internal/AzureServiceBusQueue.cs:226-247`). Without Manage
    rights, or with AutoProvision off, the queue never exists.
- **B, PARTIAL `[code]`.** No reconnect loop: ASB has no shared connection that a refusal tears down.
  - Created under AutoProvision: `UnauthorizedAccessException` -> BrokerTransport's bounded retry -> start-up fails.
  - Not created: the listener loop (`Internal/BatchedAzureServiceBusListener.cs:330-386`) sees
    `MessagingEntityNotFound`, backs off 5 s and warns on the 1st and every 60th failure. For any other error,
    `Unauthorized` included, it backs off **1 s** and logs Error every iteration. For `System` endpoints that
    error says to "check if system queues should be enabled" (`:378-383`). That is a permanent once-a-second
    error log, not a storm.
- **C, PARTIAL `[code]`.** Back-off ramps to a 1 s cap, with a 5 s floor for a missing entity.
- **D, SAME `[code]`.** `tryBuildSystemEndpoints` (`AzureServiceBusTransport.cs:403-434`) never checks
  `DurabilityMode`. In the serverless modes `AssignedNodeNumber` is the per-process hash, so every cold start
  provisions a new response queue (auto-deleted after 5 min idle) and a retry queue, and stamps a reply-uri that
  nobody listens to.
- **E, FINE.** The service name is in the name (#3189 Solo / GH-4279-style).
- **F, SAME `[code]`.** `ReplyEndpoint()` (`AzureServiceBusTransport.cs:436-442`) returns null when the fallback
  listener is a subscription, which means a timeout.
- **G, SAME, plus a second problem `[code]`/`[test]`.**
  - `Internal/AzureServiceBusHealthCheck.cs:23-46` probes only `GetNamespacePropertiesAsync` (line 35), so a
    refused or missing response queue is not reported. The listener's `Disconnected` state
    (`Internal/AzureServiceBusConnectionStateMapper.cs:23-24`) reaches only `EndpointHealthSnapshot`.
  - `GetNamespacePropertiesAsync` needs **Manage** rights. A least-privilege Listen/Send SAS or RBAC role should
    therefore show permanently **Unhealthy** while working fine. This is the same shape as SQS's GH-6638, which
    moved the probe from `ListQueues` to `GetQueueAttributes`. Needs an emulator/namespace test.

### 3.4 AWS SQS

- **A, FINE `[code]`.**
  - Opt-in: `SystemQueuesEnabled` defaults to false (`Internal/AmazonSqsTransport.cs:216`); turned on by
    `EnableSystemQueues()` / `SystemQueuesAreEnabled(true)` (`AmazonSqsTransportConfiguration.cs:243-259`) or
    implicitly by `EnableWolverineControlQueues()` (`:326`).
  - Prefix: `SystemQueuePrefix` (`:294-309`).
  - Name: `wolverine-response-{service}-{node}` (`AmazonSqsTransport.cs:326-357`).
- **B, PARTIAL `[code]`.**
  - CreateQueue denied under AutoProvision -> `WolverineSqsTransportException` (`Internal/AmazonSqsQueue.cs:680-716`)
    -> bounded start-up retry -> start-up fails.
  - Without AutoProvision, `GetQueueUrl` on the missing per-node queue throws -> start-up fails.
  - At runtime the listener runs on `BackgroundReceiveLoop` (`Internal/SqsListener.cs:155-175`), so a permission
    error is logged at Error once a second.
  - Orphan clean-up (`ListQueues` / `DeleteQueue`, `AmazonSqsTransport.cs:446-480`) is wrapped in try/catch.
- **C, PARTIAL.** The shared loop has a 1 s cap.
- **D, SAME when enabled `[code]`.** There is no mode check. It is worse than ASB because each cold start
  creates a queue that only the keep-alive / orphan clean-up removes later.
- **E, FINE.** The service name is in the name.
- **F, SAME `[code]`.** By default there is no system queue, so the reply-uri is the first SQS listener (3.1), or
  null, which means a timeout.
- **G, PARTIAL `[code]`.** `Internal/SqsHealthCheck.cs:99-107` probes a single queue, the first listener with a
  URL, which is often not the response queue. The loop's `ReceiveLoopStatus` is not read by the health check.

### 3.5 AWS SNS

- SNS has no listeners and does not override `ReplyEndpoint()`, so its senders get a **null** reply-uri
  (`HostService.cs:1120`).
- `InvokeAsync<T>` to an SNS topic **always** times out, even when the SQS transport in the same app has a reply
  queue `[code]`.
- Fix: SNS's `ReplyEndpoint()` should return the SQS transport's dedicated reply endpoint when there is one, or
  the core should let a transport borrow another transport's reply endpoint. F also applies.

### 3.6 GCP Pub/Sub

- **A, FINE `[code]`.**
  - Opt-in: `SystemEndpointsEnabled = false` (`GCP/Wolverine.Pubsub/PubsubTransport.cs:79`), turned on by
    `EnableSystemEndpoints()` (`PubsubConfiguration.cs:106-108`).
  - Name: `wlvrn.responses.{node}` (`PubsubTransport.cs:17, 282-301`).
  - `IdentifierPrefix` is applied to the **subscription** name only, not the topic (`PubsubEndpoint.cs:179-185`).
- **B/C, FINE `[code]`.** `Internal/PubsubListener.cs:352-425` uses exponential back-off (2^n x 1 s), gives up
  after `MaxRetryCount` (5, `PubsubOptions.cs:94-95`), then marks itself `Disconnected` and rethrows. The listener
  stays dead after that, which is a G problem.
- **D, SAME when enabled `[code]`.** No mode check. In Solo / serverless a new topic and subscription is created
  per process, with no clean-up found in the transport (`[test]`: whether an `ExpirationPolicy` default covers it).
- **E, SAME `[code]`.** In Balanced mode the name is `wlvrn.responses.1` for node 1 of **every** application in
  the project, with no service name. Both applications create or attach to the same topic **and** the same
  subscription, so they compete for each other's replies. This is the MQTT #6793 problem again. NATS fixed the
  same thing in GH-4279 by adding the service name.
- **F, SAME `[code]`.** `ReplyEndpoint()` (`PubsubTransport.cs:211-220`) is the base fallback or null.
- **G, SAME `[code]`.** The Pub/Sub transport has **no** `BuildHealthCheck` override, so no transport health
  check exists. A listener that gave up after 5 retries is visible only as `Disconnected` in
  `EndpointHealthSnapshot`.

### 3.7 NATS

- **A, SAME `[code]`.** `Internal/NatsTransport.cs:247-275` always subscribes the reply subject
  `wolverine.response.{service}.{node}` (and per-request `….{envelopeId}` wire subjects, `:86-89`). `ReplyEndpoint()`
  always returns it. There is **no** opt-out and **no** prefix (`TenantSubjectPrefix` applies only to tenants).
  NATS accounts with a subscribe allow-list that excludes `wolverine.response.>` refuse it.
- **B, probably N/A `[test]`.** nats-server answers a SUB permission violation with `-ERR 'Permissions Violation
  for Subscription …'` and keeps the connection open. SUBs are never acknowledged (`Internal/CoreNatsSubscriber.cs:190-216`),
  so the listener reports itself started. The only trace is NATS.Net's own log line (comment at `NatsTransport.cs:277-279`).
  No reconnect storm is expected. Confirm with a nats-server ACL test.
- **D, PARTIAL `[code]`.** No broker object is created and no listener runs in the serverless modes. The
  reply-uri is still stamped (the subject is always the reply endpoint), so remote handlers publish replies and
  acks into the void. This is harmless but wasted, and inconsistent with Rabbit and MQTT.
- **E, FINE (GH-4279).**
- **F, N/A.** A reply endpoint always exists.
- **G, SAME `[code]`/`[test]`.** `Internal/NatsHealthCheck.cs:14-50` reports connection and server info plus
  listener starts that threw (`FailedListenerStarts`). A refused SUB does not throw, so it is not reported.

### 3.8 Redis Streams

- **A, SAME `[code]`.** `Internal/RedisTransport.cs:577-599` always builds the reply stream
  `wolverine.response.{service}.{node}`, consumer group `wolverine-replies`, while `SystemQueuesEnabled` is true,
  its default (`:53`). Opt-out: `SystemQueuesEnabled(false)` (`RedisTransportExpression.cs:56-58`). There is no
  key prefix, and Redis ACLs are key-pattern based (`~myapp:*`).
- **B, PARTIAL `[code]`/`[test]`.**
  - **Without AutoProvision**, `RedisStreamListener.InitializeAsync` (`Internal/RedisStreamListener.cs:241-265`)
    fails fast when the consumer group or stream does not exist. Nothing else creates the per-node reply stream,
    so with the default reply stream on and AutoProvision off **host start-up throws** (`[code]`; worth a test).
  - With AutoProvision, an ACL `NOPERM` on `XGROUP CREATE` fails start-up after the bounded retry.
  - A runtime `NOPERM` on `XREADGROUP` goes through `BackgroundReceiveLoop` and is logged once a second.
  - StackExchange.Redis does not drop the multiplexer on `NOPERM`, so there is no reconnect storm `[test]`.
- **C, PARTIAL.** The shared loop has a 1 s cap.
- **D, SAME, and leaks `[code]`.** No mode check. `TeardownAsync` skips system endpoints
  (`Internal/RedisStreamEndpoint.cs:382-387`), and the transport has no orphan clean-up. Every Solo restart and
  every serverless cold start leaves behind a `wolverine.response.{service}.{guid-or-hash}` stream and consumer
  group, which Redis keeps forever.
- **E, FINE.** The service name is in the name.
- **F, SAME when opted out `[code]`.**
- **G, SAME `[code]`.** `Internal/RedisHealthCheck.cs:14-38` checks only `connection.IsConnected`.

### 3.9 Kafka

- **A, D: N/A.** There is no system reply topic. `tryBuildSystemEndpoints` (`Internals/KafkaTransport.cs:141-161`)
  sets only `GroupId` / `ClientId` and topic routing.
- **B/C, FINE.** An `AuthorizationException`, `TopicAuthorizationFailed` or `ClusterAuthorizationFailed` stops the
  consumer for good (`Internals/KafkaListener.cs:368-405`). It is then rebuilt with exponential back-off from 5 s
  to 2 min (`KafkaTopic.cs:62-91`, `KafkaListener.cs:439`). This is the model the other transports should copy.
- **E.** Replies fall back to an application topic read by the `ServiceName` consumer group (3.1), so on more
  than one node they land on a random node of the group `[code]`.
- **F, SAME `[code]`.** The fallback is used, or null when there is no Kafka listener.
- **G, FINE (GH-6227).** `Internals/KafkaHealthCheck.cs:22-45` reports Degraded while listeners wait for a rebuild
  after an authorization failure.

### 3.10 Pulsar

- **A, D: N/A.** There is no system reply topic.
- **B/C.** DotPulsar's default exception handler faults a consumer on authentication/authorization errors rather
  than retrying `[test]`. The state is mapped to `Disconnected` (`PulsarConnectionStateExtensions.cs:12-26`).
- **E.** Replies fall back to an application topic on subscription `"Wolverine"`, `Exclusive` by default
  (`PulsarEndpoint.cs:40-41`), so the node that holds the subscription gets every reply (3.1).
- **F, SAME `[code]`.**
- **G, SAME `[code]`.** `PulsarHealthCheck.cs:14-31` checks only `Client != null`. A faulted consumer is invisible
  to it.

### 3.11 SignalR, HTTP, gRPC, database queues and the database control transport

- **SignalR.** `ITransport.ReplyEndpoint() => this` (`Internals/SignalRTransport.cs:58`). The hub connection is the
  reply path. The client uses `WithAutomaticReconnect()` (`Client/SignalRClientEndpoint.cs:56`), which has built-in
  back-off. Nothing applies.
- **HTTP / gRPC.** `HttpEndpoint` and `GrpcEndpoint` implement `IInlineRequestReplyEndpoint`, and
  `InlineReplyMessageRoute` (`MessageRoute.cs:418-480`) reads the reply from the response, so F is already fine.
- **Database queues** (`Persistence/*/Transport`):
  - There is no system reply queue. `ExternalDbTransport.ReplyEndpoint()` returns null
    (`Persistence/Wolverine.RDBMS/Transport/ExternalDbTransport.cs:26-29`).
  - The PostgreSQL and SQL Server queue transports use the base fallback, so their reply queue is an application
    queue (3.1).
  - PostgreSQL and SQL Server listeners run on `BackgroundReceiveLoop`. MySQL, Oracle and SQLite pause between
    polls.
  - Database permission handling is outside the scope of #6756 and belongs to the relational durability-agent
    investigation.
- **Database control transport** (`DatabaseControlTransport.cs:75-78`, and its RavenDb, CosmosDb and Oracle
  twins). The reply endpoint is `{protocol}://{UniqueNodeId}`, a row address that is unique per process. Nothing
  applies.

## 4. Where one fix covers several transports

1. **F / #6792 generalised (core, all brokered transports).** In `MessageRoute.sendAndAwaitReplyAsync`
   (`MessageRoute.cs:356-379`), next to the GH-5016 serverless check:
   - when `Sender.ReplyUri == null`, throw at once, naming the transport and its fixes;
   - optionally, when the reply endpoint's listener exists but is not `Accepting` (it never started, was refused,
     or `EntityMissing`), throw or warn.

   This covers MQTT, RabbitMQ, ASB, SQS, SNS, Pub/Sub, Redis, Kafka, Pulsar and DB queues in one change. Each
   transport supplies only its own hint text, for example through a virtual
   `ITransport.DescribeHowToEnableReplies()` or a message table. #6792 should be re-scoped from "MQTT" to "core,
   with MQTT's message as the first hint".
2. **E / #6793 generalised.** Make a transport's reply endpoint name always unique per application and node. The
   cheapest consistent rule is the one ASB, SQS, Redis and NATS already follow: include `ServiceName`, or use the
   `UniqueNodeId` / GUID as Rabbit does. A small core helper such as
   `BrokerTransport.ReplyEndpointIdentity(runtime)` (Solo -> `UniqueNodeId`, else `ServiceName` + `AssignedNodeNumber`)
   would replace five hand-written copies of the #3189 logic. Applying it to MQTT and Pub/Sub changes their names,
   so per the no-breaking-change rule it needs an opt-in now and a default later. #6793 should cover Pub/Sub too,
   or get a sibling issue. The 3.1 fallback problem (reply endpoint = shared competing-consumer listener) is the
   same bug in another form; a core start-up warning would cover Kafka, Pulsar, DB queues and every opted-out
   transport.
3. **D (shared helper).** A protected `BrokerTransport.ShouldBuildSystemReplyEndpoint(runtime)` returning false
   for `Serverless` / `ServerlessWithOutbox`, used by ASB, SQS, Redis, Pub/Sub, NATS, MQTT and Rabbit. As a
   belt-and-braces step, `HostService.cs:1120` can pass a null reply-uri in the serverless modes, so no transport
   can stamp a dead reply address.
4. **G (core health).** A health check over `EndpointCollection`'s `EndpointHealthSnapshot`, or an extension of
   `WolverineListenerHealthCheck`, that reports Degraded when any listener, and especially a `System` /
   `IsUsedForReplies` one, is `Disconnected`, `EntityMissing` or `Faulted`. This covers RabbitMQ, ASB, SQS, Redis,
   Pub/Sub, Pulsar and NATS without touching each transport health check. NATS's refused SUB still needs
   transport-level detection.
5. **B/C (shared back-off).** Give `BackgroundReceiveLoop` an `IsNotAuthorized` classifier like `IsEntityMissing`,
   with an exponential back-off up to minutes (as Kafka uses), throttled logging (first, then every Nth) and a
   `ReceiveLoopStatus.NotAuthorized`. That covers SQS, Redis, Kafka (already done separately), PostgreSQL and SQL
   Server, and the ASB batched listener could adopt the same curve. Rabbit's channel-only rebuild needs its own
   delay, which can reuse `ConnectionMonitor.RebuildRetryDelays`.
6. **A (prefix).** Apply a prefix to every system reply endpoint name: reuse `IdentifierPrefix`, or add a
   per-transport `SystemQueuePrefix` like ASB/SQS. That means RabbitMQ, Redis, NATS and the Pub/Sub topic.

## 5. Proposed issues

All on milestone **7.3**, per the standing rule.

1. **Core: `InvokeAsync<T>` fails fast when the sending transport has no reply endpoint (generalise #6792)**
   (labels: `enhancement`, core). *Body:* `MessageRoute.sendAndAwaitReplyAsync` already throws at once in the
   serverless modes (GH-5016), but in Solo and Balanced a sender with a null `ReplyUri` sends the request and waits
   out the whole timeout. With a null reply-uri the receiver can never answer (`MessageContext` only replies when
   `ReplyUri != null`). Throw an `InvalidOperationException` naming the destination, the transport and its fix
   (enable system queues or the reply topic, set a prefix, mark a listener `UseForReplies()`). Optionally also
   throw or warn when the reply endpoint's listener is not `Accepting`. This covers MQTT (#6792), RabbitMQ, ASB,
   SQS, SNS, Pub/Sub, Redis, Kafka, Pulsar and database queues. Add a test per transport family and a docs note in
   the request/reply guide. *Suggest re-scoping #6792 to this rather than filing a duplicate.*
2. **AWS SNS: request/reply over an SNS topic never gets a reply-uri** (labels: `bug`, `aws`). *Body:* the SNS
   transport has no listeners and does not override `ReplyEndpoint()`, so every envelope published through it
   carries a null `ReplyUri`. `InvokeAsync<T>` to an SNS topic always times out, and `RespondToSender()` fails on
   the receiving side, even when the SQS transport has system queues enabled. SNS should use the SQS transport's
   dedicated reply endpoint when one exists, and otherwise fall under issue 1's fail-fast. Needs a LocalStack test.
3. **Serverless modes: skip the system reply endpoint in Azure Service Bus, SQS, Redis, GCP Pub/Sub and NATS
   (as GH-5053 did for RabbitMQ and #6757 for MQTT)** (labels: `bug`, `azure`, `aws`, `redis`, `gcp`, `nats`).
   *Body:* these transports' `tryBuildSystemEndpoints` / `ConnectAsync` never check `DurabilityMode`. Each cold
   start of a `Serverless` / `ServerlessWithOutbox` app therefore provisions a per-process response queue, stream
   or topic that nobody consumes, and stamps a reply-uri pointing at it. Redis never deletes these streams. Add a
   shared `BrokerTransport` helper and use it everywhere; optionally null the sender reply-uri in serverless modes
   in `HostService`. Tests: a serverless host declares no reply endpoint and stamps no reply-uri.
4. **NATS: allow turning off, or prefixing, the system reply subject** (labels: `enhancement`, `nats`). *Body:*
   the NATS transport always subscribes `wolverine.response.{service}.{node}` (and per-request wire subjects
   under it), with no way to disable or relocate it. Accounts with a subscribe allow-list refuse it. Because SUBs
   are never acknowledged, the refusal is visible only in NATS.Net's log, and the listener reports itself started.
   Add `DisableSystemRequestReplySubject()` and `ReplySubjectPrefix(...)`, matching RabbitMQ and MQTT, with docs.
   Add a nats-server ACL test confirming the connection survives a SUB permission violation, and surface the
   `-ERR` in the health check.
5. **Redis: reply stream fails start-up without AutoProvision, has no key prefix, and leaks per process**
   (labels: `bug`, `redis`). *Body:*
   - The per-node reply stream is on by default. With AutoProvision off nothing creates it, and
     `RedisStreamListener.InitializeAsync` throws because the stream or consumer group is missing, so the host does
     not start.
   - The name `wolverine.response.{service}.{node}` cannot be prefixed to fit an ACL key pattern.
   - System streams are skipped by teardown, and the transport has no orphan clean-up, so every Solo restart or
     cold start leaves a stream and consumer group behind.

   Create the reply stream on start (it is Wolverine-owned, as Rabbit's auto-delete reply queue is), add a
   prefix, and add an expiry or orphan sweep. Needs tests with AutoProvision off and with a Redis ACL user.
6. **GCP Pub/Sub: response topic name collides across applications in Balanced mode (sibling of #6793)**
   (labels: `bug`, `gcp`). *Body:* with `EnableSystemEndpoints()`, Balanced nodes use `wlvrn.responses.{node}` with
   no service name, so node 1 of every application in a project shares one topic **and** one subscription and
   competes for the other application's replies. Use the service name, as ASB, SQS, Redis and NATS (GH-4279) do,
   behind an opt-in to avoid a breaking rename. Also apply `IdentifierPrefix` to the topic name, not only the
   subscription. Needs a two-application emulator test.
7. **Core: warn when a transport's reply endpoint is a shared application listener** (labels: `enhancement`,
   core). *Body:* without a dedicated reply endpoint, `TransportBase.ReplyEndpoint()` falls back to the first
   listener. That listener is consumed competitively across nodes (Kafka consumer group, Pulsar exclusive
   subscription, database queue, shared Rabbit/ASB/SQS queues). Replies then land on a random node, where
   `ResponseHandler.Complete` falls through, and `InvokeAsync<T>` times out intermittently. Log a start-up warning,
   or with issue 1 refuse request/reply, in Balanced mode when the reply endpoint is not `IsUsedForReplies`. Docs
   for Kafka, Pulsar and DB queues should say that request/reply needs a dedicated reply endpoint.
8. **Core health checks: report listeners that are disconnected, refused or missing their entity** (labels:
   `enhancement`, core, health-checks). *Body:* per-listener `ConnectionState` and `ReceiveLoopStatus` are collected
   in `EndpointHealthSnapshot`, but no ASP.NET health check reads them. `WolverineListenerHealthCheck` fails only
   when every listener is stopped, and most transport checks look only at a connection: RabbitMQ, Redis, NATS,
   Pulsar (client non-null), ASB (a namespace probe), SQS (one queue), Pub/Sub (no check at all). A refused or
   missing reply queue, subscription or stream is therefore invisible. Report Degraded when any listener, and
   especially a System / reply listener, is `Disconnected`, `EntityMissing` or `Faulted`. Add a Pub/Sub transport
   health check while there.
9. **Azure Service Bus: the health check needs Manage rights and misses refused system queues** (labels: `bug`,
   `azure`). *Body:* `AzureServiceBusHealthCheck` probes `GetNamespacePropertiesAsync`, which needs Manage. An
   application on a least-privilege Listen/Send identity should read as permanently Unhealthy while it works; this
   is the ASB form of SQS's GH-6638. The probe also cannot see a response or retry queue that was never created
   because the identity lacks Manage (system queues are on by default). Probe an entity the app actually uses, and
   say so when a system queue is missing (the listener already logs the hint once a second). Needs a test against a
   namespace or the emulator with a Listen/Send-only connection string.
10. **RabbitMQ: refused declaration of the reply queue or any auto-delete queue may re-declare in a tight
    channel loop; add a prefix** (labels: `bug`, `rabbitmq`). *Body:* a 403 on `queue.declare` closes the channel.
    `RabbitMqListener.HandleUnexpectedChannelShutdown` then immediately runs `ReconnectedAsync`, which re-declares
    and closes the channel again, with no delay between attempts. Unlike MQTT only that channel churns, but it is
    still a log and broker-load storm. The reply queue is auto-delete, so it is declared even with AutoProvision
    off, and its name `wolverine.response.{guid}` ignores `IdentifierPrefix`. Add back-off to the channel-only
    rebuild (reuse `ConnectionMonitor.RebuildRetryDelays`), apply a prefix option to the reply and control queue
    names, and report refused channels in `RabbitMqHealthCheck`. Needs a broker test with a vhost user whose
    configure regex excludes `wolverine.*`.
11. **`BackgroundReceiveLoop`: classify authorization failures with long back-off and throttled logging**
    (labels: `enhancement`, core). *Body:* a permanent permission error in SQS, Redis or the PostgreSQL / SQL Server
    queue listeners is logged at Error every second forever, because the loop's back-off caps at 1 s and only "entity
    missing" is throttled. Add `IsNotAuthorized` with exponential back-off up to a few minutes (Kafka's 5 s..2 min
    curve), log on the first failure and every Nth, add `ReceiveLoopStatus.NotAuthorized`, and adopt it in the ASB
    batched listener's hand-written loop.

## 6. Needs a broker test vs certain from code

- **Certain from code:**
  - every A, D, E and F cell;
  - SNS has no reply-uri;
  - the Redis start-up failure without AutoProvision, and the reply-stream leak;
  - the Pub/Sub cross-application collision;
  - the shared-fallback mechanism (3.1);
  - which health checks look at what;
  - the 1 s back-off cap.
- **Needs a broker test:**
  - whether RabbitMQ really spins on a channel-level 403 (B/C);
  - that NATS keeps the connection on a SUB permission violation, and what NATS.Net reports;
  - DotPulsar's behaviour on authorization errors;
  - that StackExchange.Redis keeps the multiplexer on `NOPERM`;
  - that the ASB health check reads Unhealthy on a Listen/Send-only identity;
  - Pub/Sub reply topic / subscription expiry;
  - how often replies land on the wrong node in 3.1.
