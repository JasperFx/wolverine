# Sending Error Handling

Wolverine's existing [error handling](/guide/handlers/error-handling) policies apply to failures that happen while *processing* incoming messages in handlers. But what about failures that happen while *sending* outgoing messages to external transports?

When an outgoing message fails to send -- maybe the message broker is temporarily unavailable, a message is too large for the transport, or a network error occurs -- Wolverine's default behavior is to retry and eventually trip a circuit breaker on the sending endpoint. Starting in Wolverine 5.x, you can now configure **sending failure policies** to take fine-grained action on these outgoing send failures, using the same fluent API you already know from handler error handling.

## Why Use Sending Failure Policies?

Without sending failure policies, all send failures follow the same path: retry a few times, then trip the circuit breaker, which pauses all sending on that endpoint. This is often fine, but sometimes you need more control:

* **Oversized messages**: If a message is too large for the transport's batch size, retrying will never succeed. You want to discard or dead-letter it immediately.
* **Permanent failures**: Some exceptions indicate the message can never be delivered (e.g., invalid routing, serialization issues). Retrying wastes resources.
* **Custom notification**: You may want to publish a compensating event when a send fails.
* **Selective pausing**: You may want to pause sending only for certain exception types, then automatically resume after a cooldown period.

## Configuring Global Sending Failure Policies

Use `WolverineOptions.SendingFailure` to configure policies that apply to all outgoing endpoints:

```csharp
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Discard messages that are too large for any transport batch
        opts.SendingFailure
            .OnException<MessageTooLargeException>()
            .Discard();

        // Retry sending up to 3 times, then move to dead letter storage
        opts.SendingFailure
            .OnException<TimeoutException>()
            .RetryTimes(3).Then.MoveToErrorQueue();

        // Schedule retries with exponential backoff
        opts.SendingFailure
            .OnException<IOException>()
            .ScheduleRetry(1.Seconds(), 5.Seconds(), 30.Seconds());
    }).StartAsync();
```

::: tip
If no sending failure policy matches the exception, Wolverine falls through to the existing retry and circuit breaker behavior. Your existing applications are completely unaffected unless you explicitly configure sending failure policies.
:::

## Per-Endpoint Sending Failure Policies

You can also configure sending failure policies on a per-endpoint basis using the `ConfigureSending()` method on any subscriber configuration. Per-endpoint rules take priority over global rules:

```csharp
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Global default: retry 3 times then dead letter
        opts.SendingFailure
            .OnException<Exception>()
            .RetryTimes(3).Then.MoveToErrorQueue();

        // Override for a specific endpoint: just discard on any failure
        opts.PublishAllMessages().ToRabbitQueue("low-priority")
            .ConfigureSending(sending =>
            {
                sending.OnException<Exception>().Discard();
            });
    }).StartAsync();
```

## Scheduling a Retry <Badge type="tip" text="7.5" />

<!-- Jeremy to review -->

With `ScheduleRetry(...)` a message that failed to send waits for the time you give and is then sent again. Other messages
to the same endpoint don't wait for it, so it can arrive after messages that were published later. After the last retry
the rule's next action takes the message, which is a move to the error queue unless you say otherwise.

The message waits in memory. What happens when the application stops or crashes in the meantime depends on the endpoint:

* **Durable endpoint:** the message stays in the outbox until it is sent, so it is sent after the restart, or by another
  node.
* **Buffered or inline endpoint:** a normal shutdown sends the message once more, without waiting for its time. If that
  fails, the message is lost, and it's in
  [the warning about unsent messages](/guide/runtime#what-a-shutdown-does-with-waiting-outgoing-messages). After a crash
  it's lost.

For a durable endpoint, keep all the delays of the rule together shorter than `opts.Durability.OutboxStaleTime`, one hour
by default. After that time Wolverine takes the message for forgotten and sends it from the outbox, so it could go out
twice.

A message whose `DeliverWithin` or `DeliverBy` has passed by then is discarded, and while sending is
[paused](#pausing-the-sender) a retry that comes due waits for the end of the pause.

Before 7.5 this rule didn't work for sending: a buffered or inline endpoint dropped the message, and a durable endpoint
tried it again right away.

## Checking the Rules with `describe` <Badge type="tip" text="7.2" />

`dotnet run -- describe` has a "Sending Failure Rules" section after "Error Handling". It lists the global rules, then
every sending endpoint that has its own rules from `ConfigureSending(...)`, as a tree: what the rule matches, then
what it does on each send attempt. For an endpoint configured like this:

```csharp
opts.PublishMessage<SubmittedCartData>()
    .ToKafkaTopic("published-carts")
    .ConfigureSending(sending => sending.OnException<Exception>()
        .RetryWithCooldown(100.Milliseconds(), 250.Milliseconds(), 500.Milliseconds())
        .Then.CustomAction(async (_, lifecycle, _) =>
        {
            // Record the failed publication, then take the message out of the outbox
            await lifecycle.CompleteAsync();
        }, "Record the cart's failed publication"));
```

the section looks like this:

```
── Sending Failure Rules ──────────────────────────────────────────
An endpoint's own rules (ConfigureSending()) are tried before the global sending failure rules.
A failure that no rule matches is retried, and trips the circuit breaker as usual.

Sending to kafka://topic/published-carts (published-carts)
└── Exception is System.Exception
    ├── Send attempt 1: Retry inline with a delay of 00:00:00.1000000
    ├── Send attempt 2: Retry inline with a delay of 00:00:00.2500000
    ├── Send attempt 3: Retry inline with a delay of 00:00:00.5000000
    ├── Send attempt 4: Record the cart's failed publication
    └── After that: Move to error queue
```

When global rules exist too, they are printed first, and each endpoint's title ends with "then the global sending
failure rules". The description given to `CustomAction(...)` is what appears here, so give it one that says what
happens.

## Available Actions

Sending failure policies support the same actions as handler error handling:

| Action               | Description                                                                                     |
|----------------------|-------------------------------------------------------------------------------------------------|
| Retry                | Immediately retry the send inline                                                                |
| Retry with Cooldown  | Wait a short time, then retry inline                                                             |
| Schedule Retry       | Schedule the message to be retried at a certain time                                             |
| Discard              | Log and discard the message without further send attempts                                        |
| Move to Error Queue  | Move the message to dead letter storage                                                          |
| Pause Sending        | Pause the sending agent for a duration, then automatically resume                                |
| Custom Action        | Execute arbitrary logic, including publishing compensating messages                               |

## Oversized Message Detection

Wolverine can detect messages that are too large to ever fit in a transport batch. When a message fails to be added to an *empty* batch (meaning even a single message exceeds the maximum batch size), Wolverine throws a [`MessageTooLargeException`](/errors/message-too-large-exception). You can handle this with a sending failure policy:

```csharp
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Immediately discard messages that are too large for the broker
        opts.SendingFailure
            .OnException<MessageTooLargeException>()
            .Discard();
    }).StartAsync();
```

This is currently supported for the Azure Service Bus transport, and will be extended to other transports over time.

## Pausing the Sender

Similar to pausing a listener, you can pause the sending agent when a certain failure condition is detected. Unlike a permanent latch, pausing automatically resumes sending after the specified duration:

```csharp
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // On a catastrophic broker failure, pause sending for 30 seconds
        opts.SendingFailure
            .OnException<BrokerUnreachableException>()
            .PauseSending(30.Seconds());

        // Or combine with another action: dead letter the message, then pause
        opts.SendingFailure
            .OnException<BrokerUnreachableException>()
            .MoveToErrorQueue().AndPauseSending(1.Minutes());
    }).StartAsync();
```

The message whose failed send starts the pause is held as well, and is sent when the pause is over
<Badge type="tip" text="7.5" />. Before 7.5 a rule with only `PauseSending(...)` dropped it. If it fails again after the
pause, the rule's next action takes it, which is a move to the error queue unless you say otherwise. An endpoint that
sends inline can't be paused, so there Wolverine tries the message again as if no rule had matched.
<!-- Jeremy to review -->

When paused, the sending agent drains any in-flight messages and latches its [sending circuit](#sending-circuit-breaker): failed sends are held back for retry instead of being sent again right away, and so are new messages published to the endpoint while it is paused <Badge type="tip" text="7.5" /> (see [Where the held messages live](#where-the-held-messages-live)). After the specified duration elapses, Wolverine automatically attempts to resume the sender. If the resume attempt fails (e.g., the broker is still unreachable), Wolverine falls back to its built-in circuit watcher which will keep retrying periodically.

## Sending Circuit Breaker <Badge type="tip" text="7.5" />

Every sending endpoint has a circuit breaker, whether or not you configure any sending failure policies. When
`FailuresBeforeCircuitBreaks` sends in a row fail (3 by default), the sending agent *latches*: the circuit is open,
and Wolverine starts a circuit watcher that pings the destination every `PingIntervalForCircuitResume` (1 second by
default) until a ping gets through. A transport that cannot ping its broker directly sends a small ping message
instead. You can tune both, and the cap below, per subscription:

```csharp
opts.PublishAllMessages().ToRabbitQueue("outgoing")
    .CircuitBreaking(cb =>
    {
        // Open the circuit after 5 failed sends in a row
        cb.FailuresBeforeCircuitBreaks = 5;

        // Then ping the broker every 10 seconds until it answers
        cb.PingIntervalForCircuitResume = 10.Seconds();

        // Hold at most 1,000 failed messages in memory on a buffered endpoint
        cb.MaximumEnvelopeRetryStorage = 1000;
    });
```

### Where the held messages live

A pause latches the sending agent just as an open circuit does. The only difference is what unlatches it: the end of
the pause, rather than a ping that gets through. While the agent is latched, messages that fail to send are held back
for retry. Where they are held depends on the endpoint's mode:

* **Buffered (in memory) endpoints** hold them in memory, up to `MaximumEnvelopeRetryStorage` (100 by default). New
  messages are held there too, behind the ones already waiting, in the order they were sent
  <Badge type="tip" text="7.5" />: a message a handler cascades, and a message published or sent through `IMessageBus`
  outside a handler, which before 7.5 went straight to the broker while the agent was latched (GH-7003). Held messages
  count against the same cap. Past
  that cap, the **oldest are dropped** to make room. Wolverine logs a warning naming the endpoint the first time that
  happens in an outage, and another with the total dropped when sending resumes, and it counts every dropped message
  in the `wolverine.sending.envelopes_dropped` metric, tagged with the endpoint (`message.destination`). If you see that
  metric move, raise the cap or make the endpoint durable.
* **Durable endpoints** keep their messages in the transactional outbox, so nothing is lost. Past
  `MaximumEnvelopeRetryStorage`, the overflow is released back to the outbox, and outbox recovery sends it later. A new
  message is written to the outbox first, as always.

### When the held messages go out

The held messages are sent again whenever the circuit closes, whatever closes it:

* a circuit watcher ping that gets through,
* the end of a [pause](#pausing-the-sender), or `ResumeSendingAsync()` in a test,
* on a buffered endpoint, a send that gets through: a batch the sender was already holding when the circuit opened. A new
  message published while the circuit is open no longer closes it, because it is held rather than sent
  <Badge type="tip" text="7.5" />.

Each held message is sent once. When the application shuts down while the circuit is open, the held messages are not
sent. A durable endpoint's stay in the outbox for recovery. A buffered endpoint's are lost, and Wolverine logs one
warning with their number, types and first ids. If sending is only paused, a buffered endpoint makes one last attempt
first. See
[what a shutdown does with waiting outgoing messages](/guide/runtime#what-a-shutdown-does-with-waiting-outgoing-messages).
<!-- Jeremy to review -->

## Custom Actions

You can define custom logic to execute when a send failure occurs. This is useful for publishing compensating events or logging to external systems:

```csharp
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.SendingFailure
            .OnException<Exception>()
            .CustomAction(async (runtime, lifecycle, ex) =>
            {
                // Publish a notification about the send failure
                await lifecycle.PublishAsync(new SendingFailed(
                    lifecycle.Envelope!.Id,
                    ex.Message
                ));
            }, "Notify on send failure");
    }).StartAsync();
```

## Logging <Badge type="tip" text="7.2" />

Each failed send attempt is logged once, at `Error`, with the exception: event id 201,
`Failed to send outgoing envelopes batch to {Destination}`. Before 7.2 the sending agent also logged
`Failure trying to send a message batch` with the same exception, so every attempt showed up twice.

When a sending failure rule takes a failed attempt, Wolverine logs, at `Information` with event id 211
(`TransportLoggerExtensions.SendingFailureRuleAppliedEventId`), which rule took it and what it does on that attempt, in
the rule's own words:

```
info: Wolverine.Persistence.Durability.DurableSendingAgent[211]
      Send attempt 4 of SubmittedCartData#0193f6a1-... to kafka://topic/published-carts failed. Sending failure rule on 'Exception is System.Exception': Record the cart's failed publication
```

That is one line per envelope each time a rule's continuation runs, so a retry logs `Retry inline ...` and a custom
action logs the description you gave it. A failure that no rule matches logs only the `Error` line, then goes on to the
usual retry and circuit breaker behavior.

## Send Attempts Tracking

Wolverine tracks sending attempts separately from handler processing attempts through the `Envelope.SendAttempts` property. This counter is incremented each time a sending failure policy is evaluated, and is used internally by the failure rule infrastructure to determine which action slot to execute (e.g., retry twice, then move to error queue on the third failure).

## Proving a Rule in a Specification <Badge type="tip" text="7.2" />

A sending failure rule runs only when a broker refuses a send, which is hard to arrange against a real broker. In a test
host whose external transports are stubbed (`opts.StubAllExternalTransports()` or
`services.DisableAllExternalWolverineTransports()`), [make the sends to the endpoint fail](/guide/testing#making-stubbed-sends-fail)
and the endpoint's own sending agent runs the rule exactly as it would in production. Each attempt is
[recorded](/guide/testing#counting-send-attempts), so the specification can count the retries and read the outbox
instead of timing the cooldowns or querying the outbox table by hand.

Take an endpoint that sends through the durable outbox, a choice this application made for that endpoint, retries
three times and then records the failure:

```csharp
opts.PublishMessage<CartPublished>()
    .ToKafkaTopic("published-carts")
    .UseDurableOutbox()
    .ConfigureSending(sending => sending.OnException<Exception>()
        .RetryWithCooldown(100.Milliseconds(), 250.Milliseconds(), 500.Milliseconds())
        .Then.CustomAction(async (_, lifecycle, _) =>
        {
            if (lifecycle.Envelope?.Message is CartPublished cart)
            {
                await lifecycle.PublishAsync(new RecordPublicationFailure(cart.CartId));
            }

            // Out of the outbox: nothing retries it from here
            await lifecycle.CompleteAsync();
        }, "Record the cart's failed publication"));
```

A [Bobcat specification](/guide/testing-with-bobcat#delivery) proves the whole path with
`ThenSendAttempts` and `ThenNoOutgoingEnvelopesFor`:

```csharp
private static readonly Uri OrderSystem = new("kafka://topic/published-carts");

[Fact]
public async Task a_cart_the_order_system_never_receives_has_its_publication_failed()
{
    Host.SimulateSendFailures(OrderSystem);
    try
    {
        await WhenReceived(new PublishCart(cartId));

        // The first send and the rule's three retries
        await ThenSendAttempts(OrderSystem, 4);

        // The rule's custom action took the envelope out of the outbox
        await ThenNoOutgoingEnvelopesFor(OrderSystem);
        await ThenOutboxIsEmpty();
    }
    finally
    {
        Host.RestoreSends(OrderSystem);
    }
}
```

Both steps wait for the retries, which outlive the act. Remove the `ConfigureSending(...)` and the spec fails on exactly
those steps: the sending agent keeps retrying, so the attempts don't stop at 4 and the envelope stays in the outbox.
Without Bobcat, read `host.SendAttempts(destination)` and `runtime.Storage.Admin.AllOutgoingAsync()` yourself.

### A rule that pauses the sender, in a test <Badge type="tip" text="7.2" /> {#a-rule-that-pauses-the-sender-in-a-test}

A rule that ends in [`PauseSending(...)`](#pausing-the-sender), or enough simulated failures to trip the endpoint's
circuit breaker, stops the sending agent to that destination, just as a real outage would. In a test suite that would
hold back every later test's sends to the destination for the rest of the pause, so restoring the sends resumes the
agent too:

| Call | What it does |
|---|---|
| `host.RestoreSends(destination)` | the stub accepts sends to `destination` again, a hung send finishes as accepted, and the sending agent to it is resumed at once if the simulated failures latched or paused it: the rest of the pause is called off, the agent is unlatched, and what it held back for retry is sent again in the background |
| `host.RestoreAllSends()` | the same for every stubbed endpoint |
| `await host.ResumeSendingAsync(destination?)` | resumes the agent to `destination` (every stubbed agent when none is given) that a simulated failure latched or paused, and waits until what it held back is handed back to it. Leaves what the destination does alone, so one still set to fail fails again. Also on `IWolverineRuntime`. Does nothing on a host whose transports are not stubbed |
| `await agent.ResumeSendingAsync()` | on a `SendingAgent` itself, for any destination: resume now rather than when the pause runs out |

```csharp
host.SimulateSendFailures(OrderSystem);
await host.MessageBus().PublishAsync(new CartPublished(cartId));

// ... the rule retries, then pauses sending to the order system for 30 seconds ...

// Accepting again, and sending again at once rather than in 30 seconds
host.RestoreSends(OrderSystem);
```

A Bobcat specification's `ResetAsync()` resumes every agent a simulated failure paused as well, so a specification that
forgets `RestoreSends` can't hold back the next one's sends. Before 7.2 nothing public resumed the agent: it stayed
paused for the rule's whole pause, and the only way out was casting it to `SendingAgent` and calling
`MarkSuccessAsync()`.

## How It Works

Sending failure policies are evaluated *before* the existing circuit breaker logic in the sending agent. The evaluation flow is:

1. An outgoing message fails to send, producing an exception
2. `Envelope.SendAttempts` is incremented
3. Sending failure policies are evaluated against the exception and envelope
4. If a matching policy is found, its continuation is executed (discard, dead letter, retry, custom action, etc.)
5. If no policy matches, the existing retry/circuit breaker behavior proceeds as before

This means sending failure policies are purely additive -- they only change behavior when explicitly configured and when a rule matches.
