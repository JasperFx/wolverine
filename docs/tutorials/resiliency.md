# Building a Resilient System

Things fail. The database drops a connection, another team's API times out, a payment provider tells you to slow down,
and somebody sends you a message that can never work. A resilient system isn't one where none of that happens. It's
one where each of those failures has a planned response, and no message is lost while it plays out.

Wolverine's part in that is to keep the failure handling *out of your handlers*. You write the handler for the happy
path and let exceptions out of it. Policies decide what each exception means.

In this tutorial we'll take one handler that calls a payment gateway and make it resilient to four different kinds of
failure, with a test for each. Then we'll go through the rest of what Wolverine has for the failures a retry can't fix.

## The Handler

<!-- snippet: sample_resiliency_handler -->
<a id='snippet-sample_resiliency_handler'></a>
```cs
public static class ChargeCardHandler
{
    // Nothing in here about failure. The handler does the work, and lets
    // exceptions out. The error handling policies decide what happens next
    public static async Task<CardCharged> Handle(ChargeCard command, IPaymentGateway gateway)
    {
        await gateway.ChargeAsync(command.PaymentId, command.Amount);

        return new CardCharged(command.PaymentId);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Resiliency/Payments.cs#L26-L40' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_resiliency_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

There's no `try`/`catch`, no retry loop and no Polly policy in it, and there won't be.

## Four Kinds of Failure

Before writing any policy, sort the failures. Nearly every exception a handler can throw is one of these:

| Kind | Example | What to do |
|---|---|---|
| A blip | A timeout, a dropped connection, a deadlock | Try again in a moment |
| Busy | A rate limit, a lock held by something slow | Try again later, and do other work meanwhile |
| Hopeless | A declined card, a malformed message, a rule that says no | Stop. Trying again can't help |
| An outage | The other system is down | Stop everything that depends on it, and wait |

The mistake to avoid is treating them all the same. Retrying a declined card three times is wasted work. Dead
lettering a thousand good messages because a gateway was down for five minutes is a morning spent replaying them.

Here's a policy for each, in the application's Wolverine configuration:

<!-- snippet: sample_resiliency_policies -->
<a id='snippet-sample_resiliency_policies'></a>
```cs
// A blip. Try again right away, a little slower each time, in the same thread.
// After the third retry fails, the message goes to the dead letter queue
opts.OnException<GatewayTimeoutException>()
    .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds());

// We're being told to slow down. Put the message away and come back to it
// later, so the queue can get on with other messages in the meantime
opts.OnException<RateLimitedException>()
    .ScheduleRetry(1.Minutes(), 5.Minutes(), 30.Minutes());

// Trying again can't help. Don't waste the attempts
opts.OnException<CardDeclinedException>()
    .MoveToErrorQueue();

// Nothing is going to work for a while. Put this message back, and
// stop taking messages from this queue for ten minutes
opts.OnException<GatewayDownException>()
    .Requeue().AndPauseProcessing(10.Minutes());
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Resiliency/Payments.cs#L96-L117' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_resiliency_policies' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The four actions differ in where the message waits:

* **`RetryWithCooldown()`** keeps the message where it is and tries again after a short pause, in the same thread. Use
  it for pauses well under a second.
* **`ScheduleRetry()`** puts the message away and brings it back at the given time. Nothing is held up while it waits.
* **`MoveToErrorQueue()`** sends the message to the [dead letter queue](/tutorials/dead-letter-queues), where a person
  can look at it and replay it.
* **`Requeue().AndPauseProcessing()`** puts this message back in line and stops the listener it came from, so the
  messages behind it wait in their queue instead of failing one by one.

::: warning
A pause works on a listener for a message broker, and on a *durable* local queue. An in-memory local queue, which is
what you get by default, has nowhere to keep the messages while it's stopped, so `AndPauseProcessing()` does nothing
there. [When Something Is Down](#when-something-is-down) makes the payment queue durable.
:::

Every list of delays ends the same way. When a message has used up its retries, it's moved to the dead letter queue.
That's also what happens, after three attempts, to an exception no rule matches.

## Proving It

Error handling is code like any other, and it's the code most likely to run for the first time in production. These
policies are easy to test, because a [tracked session](/guide/testing#integration-testing-with-tracked-sessions) waits for the retries too.

The test double for the gateway fails a payment in whatever way, and as many times, as the test says. First, the blip:

<!-- snippet: sample_resiliency_test_retries -->
<a id='snippet-sample_resiliency_test_retries'></a>
```cs
[Fact]
public async Task a_timeout_is_retried_until_it_works()
{
    var paymentId = Guid.NewGuid();
    theGateway.FailWith<GatewayTimeoutException>(paymentId, times: 2);

    // The session knows about the two failures, and that isn't what this test is about
    var session = await theHost.TrackActivity()
        .DoNotAssertOnExceptionsDetected()
        .SendMessageAndWaitAsync(new ChargeCard(paymentId, 100m));

    // Two failures, and the third attempt went through
    theGateway.Attempts[paymentId].ShouldBe(3);
    session.Executed.SingleMessage<CardCharged>().PaymentId.ShouldBe(paymentId);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Resiliency/resiliency_tutorial.cs#L38-L56' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_resiliency_test_retries' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And when the timeouts never stop, the retries run out:

<!-- snippet: sample_resiliency_test_exhausted -->
<a id='snippet-sample_resiliency_test_exhausted'></a>
```cs
[Fact]
public async Task timeouts_that_never_stop_end_in_the_dead_letter_queue()
{
    var paymentId = Guid.NewGuid();
    theGateway.FailWith<GatewayTimeoutException>(paymentId, times: 10);

    var session = await theHost.TrackActivity()
        .DoNotAssertOnExceptionsDetected()
        .SendMessageAndWaitAsync(new ChargeCard(paymentId, 100m));

    // The first attempt and three retries
    theGateway.Attempts[paymentId].ShouldBe(4);
    session.MovedToErrorQueue.SingleMessage<ChargeCard>().PaymentId.ShouldBe(paymentId);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Resiliency/resiliency_tutorial.cs#L78-L95' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_resiliency_test_exhausted' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The hopeless case goes to the dead letter queue on the first failure:

<!-- snippet: sample_resiliency_test_dead_letter -->
<a id='snippet-sample_resiliency_test_dead_letter'></a>
```cs
[Fact]
public async Task a_declined_card_goes_straight_to_the_dead_letter_queue()
{
    var paymentId = Guid.NewGuid();
    theGateway.FailWith<CardDeclinedException>(paymentId, times: 1);

    var session = await theHost.TrackActivity()
        .DoNotAssertOnExceptionsDetected()
        .SendMessageAndWaitAsync(new ChargeCard(paymentId, 100m));

    // One attempt, and no more
    theGateway.Attempts[paymentId].ShouldBe(1);
    session.MovedToErrorQueue.SingleMessage<ChargeCard>().PaymentId.ShouldBe(paymentId);
    session.Executed.MessagesOf<CardCharged>().ShouldBeEmpty();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Resiliency/resiliency_tutorial.cs#L58-L76' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_resiliency_test_dead_letter' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And the busy case. The retries are minutes apart, so the test lets time pass:

<!-- snippet: sample_resiliency_test_scheduled_retry -->
<a id='snippet-sample_resiliency_test_scheduled_retry'></a>
```cs
[Fact]
public async Task a_rate_limited_payment_is_tried_again_later()
{
    var paymentId = Guid.NewGuid();
    theGateway.FailWith<RateLimitedException>(paymentId, times: 2);

    // The first attempt fails, and the retry is scheduled for a minute from now
    var session = await theHost.TrackActivity()
        .DoNotAssertOnExceptionsDetected()
        .SendMessageAndWaitAsync(new ChargeCard(paymentId, 100m));

    session.Executed.MessagesOf<CardCharged>().ShouldBeEmpty();

    // Ten minutes pass: the retry at one minute fails too, and the one
    // five minutes after that goes through
    session = await session.PlayScheduledMessagesAsync(advanceBy: 10.Minutes());

    theGateway.Attempts[paymentId].ShouldBe(3);
    session.Executed.SingleMessage<CardCharged>().PaymentId.ShouldBe(paymentId);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Resiliency/resiliency_tutorial.cs#L97-L120' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_resiliency_test_scheduled_retry' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [scheduled retries are scheduled messages](/guide/testing#scheduled-retries-are-scheduled-messages) for how that
works.

The outage is the odd one out. The message goes back in its queue and stays there, so there's nothing for a tracked
session to wait for. The test waits for the queue to stop instead:

<!-- snippet: sample_resiliency_test_pause -->
<a id='snippet-sample_resiliency_test_pause'></a>
```cs
[Fact]
public async Task an_outage_pauses_the_payment_queue()
{
    var paymentId = Guid.NewGuid();
    theGateway.FailWith<GatewayDownException>(paymentId, times: 1);

    // Start waiting before the message goes out, so a quick pause isn't missed
    var paused = theHost.GetRuntime().Tracker
        .WaitForListenerStatusAsync("payments", ListeningStatus.Paused, 10.Seconds());

    // No tracked session this time. The message goes back in the queue and
    // stays there, so there's no "finished" for a session to wait for
    await theHost.MessageBus().SendAsync(new ChargeCard(paymentId, 100m));

    await paused;

    // One attempt, and the queue has stopped rather than trying again
    theGateway.Attempts[paymentId].ShouldBe(1);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Resiliency/an_outage_pauses_the_queue.cs#L51-L73' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_resiliency_test_pause' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

That test runs against the durable payment queue from [When Something Is Down](#when-something-is-down), on a host of
its own, because a paused queue stays paused for whichever test comes next. See
[Circuit Breakers and Error Policies in Tests](/guide/testing#circuit-breakers-and-error-policies-in-tests).

## Finer Control

The policies above apply to every message in the application. The
[error handling guide](/guide/handlers/error-handling) covers the rest:

* **Scope.** Rules can be set for one message type, or one handler with a `Configure(HandlerChain)` method or
  attributes. The most specific rule wins. See [Scoping](/guide/handlers/error-handling#scoping).
* **Matching.** Match on the exception's type, on a condition, or on an inner exception. See
  [Exception Filtering](/guide/handlers/error-handling#exception-filtering).
* **Backoff.** When many messages fail at the same moment, identical delays make them all come back at the same
  moment. See [Exponential Backoff](/guide/handlers/error-handling#exponential-backoff) and
  [Jitter](/guide/handlers/error-handling#jitter).
* **Database blips.** Wolverine knows which exceptions from PostgreSQL, SQL Server and the other databases are
  transient. See [Transient Database Failures](/guide/handlers/error-handling#transient-database-failures).
* **Terminal failures.** An exception type can declare itself hopeless, so no rule has to. See
  [Terminal Failures](/guide/handlers/error-handling#terminal-failures).

## When Something Is Down

Start by giving the calls to each outside system a handler of their own, on a queue of their own. Then stopping that
queue stops only the work that depends on the system that's down, and the rest of the application carries on:

<!-- snippet: sample_resiliency_payment_queue -->
<a id='snippet-sample_resiliency_payment_queue'></a>
```cs
// Everything that calls the payment gateway goes through one queue of its own
opts.PublishMessage<ChargeCard>().ToLocalQueue("payments");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Resiliency/Payments.cs#L53-L58' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_resiliency_payment_queue' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`AndPauseProcessing()` needs an exception that *means* "down". Often there isn't one. All you see is that most
messages on a queue have started to fail. A [circuit breaker](/guide/handlers/error-handling#circuit-breaker) watches
for that, per listening endpoint:

<!-- snippet: sample_resiliency_durable_payment_queue -->
<a id='snippet-sample_resiliency_durable_payment_queue'></a>
```cs
opts.LocalQueue("payments")

    // A ChargeCard waiting in this queue is in the database, and survives a restart.
    // This needs message persistence, such as PersistMessagesWithPostgresql()
    .UseDurableInbox()

    // A local queue has to be durable to have a circuit breaker
    .CircuitBreaker(cb =>
    {
        // Trip when more than a quarter of the messages fail...
        cb.FailurePercentageThreshold = 25;

        // ...out of at least ten messages in the last five minutes
        cb.MinimumThreshold = 10;
        cb.TrackingPeriod = 5.Minutes();

        // Then stop for a minute before trying the queue again
        cb.PauseTime = 1.Minutes();

        // A declined card says nothing about the health of the gateway
        cb.Exclude<CardDeclinedException>();
    });
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Resiliency/Payments.cs#L63-L88' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_resiliency_durable_payment_queue' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

While the queue is stopped, by the breaker or by `AndPauseProcessing()`, its messages wait in the database, where
they're safe. When the pause is over Wolverine starts the queue again, and if the failures come back, it trips again.

A queue on a message broker works the same way with `opts.ListenToRabbitQueue("payments").CircuitBreaker(...)`, and
there the waiting messages stay in the broker.

## Not Losing Messages

Retries only help with messages you still have. The three places a message can be lost are all at the edges of a
transaction:

1. **Between saving your data and sending the message.** If the process dies there, the data says something happened
   and nobody was told. The [transactional outbox](/guide/durability/) writes the outgoing message in the same
   database transaction as your data.
2. **Between receiving a message and finishing it.** A message in an in-memory queue is gone if the process dies. A
   durable inbox writes it to the database first. That's the `UseDurableInbox()` on the payment queue above.
3. **Between sending and the broker accepting it.** Brokers go down too. Wolverine retries the send, and
   [sending failure rules](/guide/messaging/sending-error-handling) decide what happens when that keeps failing.

::: tip
Durability isn't free. The outbox and inbox cost a database write for each message, so decide queue by queue.
A message that moves money needs them. A "refresh this cache" message that will be sent again in a minute doesn't.
:::

## Doing It Twice Safely

Every retry on this page runs your handler again, and so does a broker that redelivers. A resilient handler has to be
safe to run twice with the same message. The [idempotency tutorial](/tutorials/idempotency) covers what Wolverine does
for you there, and what's left to you. Our `ChargeCard` handler is a good example: its retry is only safe if the
gateway is given the `PaymentId` and ignores a charge it has already made.

## After the Retries Run Out

A dead lettered message isn't lost. It's parked, with the exception that put it there:

* The [dead letter queue tutorial](/tutorials/dead-letter-queues) shows how to find, replay and discard them, by hand
  or through [CritterWatch](https://jasperfx.net/our-products/critterwatch/)
* [Fault events](/guide/handlers/error-handling#fault-events) publish a `Fault<T>` message when a `T` fails for good,
  so that other code can react: tell the customer, release the stock, or start a
  [saga's compensation](/guide/durability/saga-compensation)

## HTTP Requests <Badge type="tip" text="7.2" />

An HTTP request can't be scheduled for later or moved to a dead letter queue, because somebody is waiting for the
answer. As of Wolverine 7.2 the retry rules do apply to Wolverine.HTTP endpoints, so a blip in the database behind
an endpoint is retried before the caller sees an error. See [Error Policies on HTTP Endpoints](/guide/http/exception-handling#error-policies-on-http-endpoints).

## A Checklist

| Ask | Then |
|---|---|
| Which exceptions are blips? | `RetryWithCooldown()`, a few short delays |
| Which mean "later"? | `ScheduleRetry()`, with delays that grow |
| Which can never work? | `MoveToErrorQueue()` or `Discard()`, at once |
| What does an outage look like? | `AndPauseProcessing()`, or a circuit breaker on the queue |
| Is each outside system on a queue of its own? | So one outage doesn't stop everything |
| Which messages must never be lost? | Durable outbox and inbox for those |
| Is each handler safe to run twice? | Idempotency, or a deduplicated message |
| Who looks at the dead letters? | An alert, and a person who knows how to replay |
| Is any of it tested? | A tracked session for each policy |

## Further Reading

* [Error Handling](/guide/handlers/error-handling), the reference
* [Durable Messaging](/guide/durability/), for the outbox and inbox
* [Developing Error Handling Strategies for Asynchronous Messaging](https://jeremydmiller.com/2022/09/06/developing-error-handling-strategies-for-asynchronous-messaging/)
* [Build Resilient Systems with Wolverine's Transactional Outbox](https://jeremydmiller.com/2024/12/08/build-resilient-systems-with-wolverines-transactional-outbox/)
* [Transactional Outbox/Inbox with Wolverine and Why You Care](https://jeremydmiller.com/2022/12/15/transactional-outbox-inbox-with-wolverine-and-why-you-care/)
