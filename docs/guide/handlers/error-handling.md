# Error Handling

@[youtube](k5WdzL85kGs)

It's an imperfect world and almost inevitable that your Wolverine message handlers will occasionally throw exceptions as message handling fails.
Maybe because a piece of infrastructure is down, maybe you get transient network issues, or maybe a database is overloaded.

Wolverine comes with two flavors of error handling (so far). First, you can define error handling policies on message failures with fine-grained
control over how various exceptions on different message. In addition, Wolverine supports a per-endpoint [circuit breaker](https://martinfowler.com/bliki/CircuitBreaker.html) approach that will temporarily
pause message processing on a single listening endpoint in the case of a high rate of failures at that endpoint.

## Error Handling Rules

::: tip
The same rules apply to Wolverine.Http endpoints <Badge type="tip" text="7.2" />. Only the actions that mean something
for a request are used: retries, `Discard()` (let the exception propagate) and the HTTP responses. The other actions
are passed over. Rules in `MapWolverineEndpoints()` and on the endpoint itself take precedence over these. See
[Error Policies on HTTP Endpoints](/guide/http/exception-handling#error-policies-on-http-endpoints).
:::

::: warning
When using `IMessageBus.InvokeAsync()` to execute a message inline, only the "Retry" and "Retry With Cooldown" error policies
are applied to the execution **automatically**. In other words, Wolverine will attempt to use retries inside the call to `InvokeAsync()` as
configured. Custom actions can be explicitly enabled for execution inside of `InvokeAsync()` as shown in a section below.
:::

Error handling rules in Wolverine are defined by three things:

1. The scope of the rule. Really just per message type or global at this point.
2. Exception matching
3. One or more actions (retry the message? discard it? move it to an error queue?)

## What to do on an error?

| Action               | Description                                                                                                                              |
|----------------------|------------------------------------------------------------------------------------------------------------------------------------------|
| Retry                | Immediately retry the message *inline* without any pause                                                                                 |
| Retry with Cooldown  | Wait a short amount of time, then retry the message inline                                                                               |
| Requeue              | Put the message at the back of the line for the receiving endpoint                                                                       |
| Schedule Retry       | Schedule the message to be retried at a certain time                                                                                     |
| Discard              | Log, but otherwise discard the message and do not attempt to execute again                                                               |
| Move to Error Queue  | Move the message to a dedicated [dead letter queue](https://en.wikipedia.org/wiki/Dead_letter_queue) and do not attempt to execute again |
| Pause the Listener   | Stop all message processing on the current listener for a set duration of time                                                           |

While we think the options above will suffice for most scenarios, it's possible to create your own action through Wolverine's `IContinuation` interface.

So what to do in any particular scenario? Here's some initial guidance:

* If the exception is a common, transient error like timeout conditions or database connectivity errors, build in a limited set of retries and potentially
  use [exponential backoff](https://en.wikipedia.org/wiki/Exponential_backoff) to avoid overloading your system (sample of this below)
* If the exception tells you that the message is invalid or could never be processed, discard the message
* If an exception happens on multiple attempts, move the message to a "dead letter queue" where it might be possible to replay at some later time
* If an exception tells you than the system or part of the system itself is completely down, you may opt to pause the message listening altogether


## Moving Messages to an Error Queue

::: tip
The actual mechanics of the error or "dead letter queue" vary between messaging transport
:::

By default, a message will be moved to an error queue when it exhausts all its configured retry/requeue slots dependent upon
the exception filter. You can, however explicitly short circuit the retries and immediately send a message to the error queue like so:

<!-- snippet: sample_send_to_error_queue -->
<a id='snippet-sample_send_to_error_queue'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Don't retry, immediately send to the error queue
        opts.OnException<TimeoutException>().MoveToErrorQueue();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/Samples/error_handling.cs#L103-L111' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_send_to_error_queue' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


## Discarding Messages

If you can detect that an exception means that the message is invalid in your system and could never be processed, just tell Wolverine to discard it:

<!-- snippet: sample_discard_when_message_is_invalid -->
<a id='snippet-sample_discard_when_message_is_invalid'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Bad message, get this thing out of here!
        opts.OnException<InvalidMessageYouWillNeverBeAbleToProcessException>()
            .Discard();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/Samples/error_handling.cs#L131-L140' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_discard_when_message_is_invalid' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

You have to explicitly discard a message or it will eventually be sent to a dead letter queue when the message has exhausted its configured retries or requeues.

## Terminal Failures <Badge type="tip" text="7.0" />

Some failures can't be fixed by trying again. Mark the exception type with `[TerminalFailure]`, or have it implement
`ITerminalFailure`, and Wolverine skips the retries for it, in any handler:

```cs
[TerminalFailure]
public class PaymentAmountMismatchException(decimal expected, decimal received)
    : Exception($"Expected a payment of {expected}, but received {received}");

public class DiscontinuedException(string sku) : Exception($"{sku} is discontinued"), ITerminalFailure;
```

A retry, scheduled retry, requeue or "do this, then retry" rule that matches a terminal failure becomes a move to the
error queue, so the message is dead lettered, its `Fault<T>` is published, and a saga compensates it right away. A rule
that discards the message, or a custom action, still applies. `InvokeAsync()` doesn't retry a terminal failure either.


## Exponential Backoff

::: tip
This error handling strategy is effective for slowing down or throttling processing to give a distressed subsystem a chance to recover
:::

Exponential backoff error handling is easy with either the `RetryWithCooldown()` syntax shown below:

<!-- snippet: sample_exponential_backoff -->
<a id='snippet-sample_exponential_backoff'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Retry the message again, but wait for the specified time
        // The message will be dead lettered if it exhausts the delay
        // attempts
        opts
            .OnException<SqlException>()
            .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds());
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/Samples/error_handling.cs#L145-L157' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_exponential_backoff' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or through attributes on a single message:

<!-- snippet: sample_exponential_backoff_with_attributes -->
<a id='snippet-sample_exponential_backoff_with_attributes'></a>
```cs
[RetryNow(typeof(SqlException), 50, 100, 250)]
public class MessageWithBackoff
{
    // whatever members
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/Samples/error_handling.cs#L181-L188' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_exponential_backoff_with_attributes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


## Jitter

When many nodes retry at the same fixed delay after a shared downstream failure, they produce a "thundering herd" that pounds the recovering dependency in lockstep. Wolverine supports **additive jitter** on the three delay-based error policies: `RetryWithCooldown`, `ScheduleRetry` / `ScheduleRetryIndefinitely`, and `PauseThenRequeue`.

**Invariant:** jitter only *extends* the configured delay, never shortens it. The configured values remain the lower bound.

Three strategies are available. They are mutually exclusive per error rule.

Jitter is applied once per error rule -- all slots in the rule share the same strategy, including those added via `.Then`. Attempting to call a second `WithXxxJitter()` method on the same rule (even after `.Then`) throws `InvalidOperationException`.

### WithFullJitter

Effective delay ∈ `[d, 2·d]`.

```csharp
opts.OnException<DownstreamUnavailableException>()
    .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds())
    .WithFullJitter();
```

### WithBoundedJitter

Effective delay ∈ `[d, d × (1 + percent)]`. Useful when you deliberately picked the cooldown values and want to keep the spread narrow.

```csharp
opts.OnException<DownstreamUnavailableException>()
    .ScheduleRetry(1.Seconds(), 5.Seconds(), 30.Seconds())
    .WithBoundedJitter(0.25); // +0% to +25%
```

`percent` must be greater than zero; there is no upper bound.

### WithExponentialJitter

Effective delay ∈ `[d, d × (1 + 2·attempt)]`. The spread widens with every attempt, so persistent failures fan out more than transient ones. This is an attempt-scaled, stateless variant of the "decorrelated jitter" pattern -- it deliberately avoids persisting the previous actual delay per envelope.

```csharp
opts.OnException<DownstreamUnavailableException>()
    .PauseThenRequeue(5.Seconds())
    .WithExponentialJitter();
```


## Pausing Listening on Error Conditions

::: tip
This feature exists in Wolverine because of the exact scenario described as an example in this section. Wish we'd had Wolverine then...
:::

A common usage of asynchronous messaging frameworks is to make calls to an external API as a discrete step within a discrete message handler to isolate the
calls to that external API from the rest of your application and put those calls into its own, isolated retry loop in the case of failures. Great! But what if something happens
to that external API such that it's completely unable to accept any requests without manual intervention? You don't want to keep retrying messages that will just fail and
eventually land in a dead letter queue where they can't be easily retried without manual intervention.

Instead, let's just tell Wolverine to immediately pause all message processing in the incoming message listener when a certain exception is detected like so:

<!-- snippet: sample_pause_when_system_is_unusable -->
<a id='snippet-sample_pause_when_system_is_unusable'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // The failing message is requeued for later processing, then
        // the specific listener is paused for 10 minutes
        opts.OnException<SystemIsCompletelyUnusableException>()
            .Requeue().AndPauseProcessing(10.Minutes());
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/Samples/error_handling.cs#L116-L126' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_pause_when_system_is_unusable' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
`AndPauseProcessing()` pauses the listener the failed message came from: a listener on a message broker, or a
**durable** local queue. A local queue that isn't durable can't pause. The message still gets the rest of its policy
(the requeue above), but the queue keeps processing. Wolverine logs a warning at startup that names the local queues
that won't pause. Add `UseDurableInbox()` to a local queue that should, or `opts.Policies.UseDurableLocalQueues()`
for all of them.
:::

::: tip
<!-- Jeremy to review -->
<Badge type="tip" text="7.5" /> An inline or native-ack listener also pauses on its own when the message store is down
and can't take the retry or dead letter of a failed message. That message goes back to the broker, and the listener
starts again once the store answers. See [When the Store Can't Settle a Failed Message](/guide/durability/#store-cant-settle-a-failed-message).
:::

### When the listener can't start again <Badge type="tip" text="7.5" />

<!-- Jeremy to review -->
If the broker can't be reached at the moment a pause ends, Wolverine keeps trying to start the listener: after 2 seconds, then
with a growing delay of up to 30 seconds. It logs a warning each time, and the listener reports `Paused` until it's back. That
goes for a circuit breaker's pause too. Before 7.5 it tried once, and the listener stayed paused until you restarted it.

### Observing the pause <Badge type="tip" text="7.0" />

When `AndPauseProcessing()` (or a rate limit) pauses a listener, Wolverine tells `IWolverineObserver.ListenerPaused(endpoint, pauseTime, exception)`
with the exception that matched the rule (`null` for a rate limit), and then `IWolverineObserver.ListenerResumed(endpoint)` once that listener is
accepting messages again, whether the pause time ran out or something restarted the listener first. A pause from a circuit breaker
is reported through `CircuitBreakerTripped()` and `CircuitBreakerReset()` instead. Both members have default implementations, so existing
observers are unaffected.


## Scoping

::: tip
To be clear, the error rules are "fall through," meaning that the rules are evaluated in order.
:::

In order of precedence, exception handling rules can be defined at either the specific message type or
globally. As a third possibility, you can use a chain policy to specify exception handling rules with any kind of user defined logic -- usually against a subset of message types.

::: tip
The Wolverine team recommends using one style (attributes or fluent interface) or another, but not to mix and match styles too much
within the same application so as to make reasoning about the error handling too difficult.
:::

First off, you can define error handling rules for a specific message type by placing attributes on either the
handler method or the message type itself as shown below:

<!-- snippet: sample_configuring_error_handling_with_attributes -->
<a id='snippet-sample_configuring_error_handling_with_attributes'></a>
```cs
public class AttributeUsingHandler
{
    [ScheduleRetry(typeof(IOException), 5)]
    [RetryNow(typeof(SqlException), 50, 100, 250)]
    [RequeueOn(typeof(InvalidOperationException))]
    [MoveToErrorQueueOn(typeof(DivideByZeroException))]
    [MaximumAttempts(2)]
    public void Handle(InvoiceCreated created)
    {
        // handle the invoice created message
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/Samples/error_handling.cs#L242-L256' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_error_handling_with_attributes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

You can also use the fluent interface approach on a specific message type if you put a method with the signature `public static void Configure(HandlerChain chain)`
on the handler class itself as in this sample:

<!-- snippet: sample_configure_error_handling_per_chain_with_configure -->
<a id='snippet-sample_configure_error_handling_per_chain_with_configure'></a>
```cs
public class MyErrorCausingHandler
{
    // This method signature is meaningful
    public static void Configure(HandlerChain chain)
    {
        // Requeue on IOException for a maximum
        // of 3 attempts
        chain.OnException<IOException>()
            .Requeue();
    }

    public void Handle(InvoiceCreated created)
    {
        // handle the invoice created message
    }

    public void Handle(InvoiceApproved approved)
    {
        // handle the invoice approved message
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/Samples/error_handling.cs#L208-L231' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configure_error_handling_per_chain_with_configure' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To specify global error handling rules, use the fluent interface directly on `WolverineOptions.Handlers` as shown below:

<!-- snippet: sample_globalerrorhandlingconfiguration -->
<a id='snippet-sample_globalerrorhandlingconfiguration'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Policies.OnException<TimeoutException>().ScheduleRetry(5.Seconds());
        opts.Policies.OnException<SecurityException>().MoveToErrorQueue();

        // You can also apply an additional filter on the
        // exception type for finer grained policies
        opts.Policies
            .OnException<SocketException>(ex => ex.Message.Contains("not responding"))
            .ScheduleRetry(5.Seconds());
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/Samples/error_handling.cs#L30-L44' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_globalerrorhandlingconfiguration' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Lastly, you can use chain policies to add error handling policies to a selected subset of message handlers. First, here's
a sample policy that applies an error handling policy based on `SqlException` errors for all message types from a certain namespace:

<!-- snippet: sample_errorhandlingpolicy -->
<a id='snippet-sample_errorhandlingpolicy'></a>
```cs
// This error policy will apply to all message types in the namespace
// 'MyApp.Messages', and add a "requeue on SqlException" to all of these
// message handlers
public class ErrorHandlingPolicy : IHandlerPolicy
{
    public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
    {
        var matchingChains = chains
            .Where(x => x.MessageType.IsInNamespace("MyApp.Messages"));

        foreach (var chain in matchingChains) chain.OnException<SqlException>().Requeue(2);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/Samples/error_handling.cs#L191-L206' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_errorhandlingpolicy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Transient Database Failures <Badge type="tip" text="7.0" />

`OnException<NpgsqlException>()` or `OnException<SqlException>()` catches too much. The same exception type covers
a dropped connection, which is worth retrying, and a unique constraint violation or a syntax error, which is never
going to succeed no matter how many times you try. Each database integration has an opt-in rule that only matches
the transient failures, the ones that are about the moment and not about the message:

| Database | Package | Rule | Classifier | Weasel migration lock timeout |
|----------|---------|------|------------|-------------------------------|
| Marten | `WolverineFx.Marten` | `opts.Policies.OnTransientPostgresFailure()` | `TransientPostgresFailure.Is(Exception)` | Yes |
| PostgreSQL <Badge type="tip" text="7.5" /> | `WolverineFx.Postgresql` | `opts.Policies.OnTransientPostgresqlFailure()` | `TransientPostgresqlFailure.Is(Exception)` | Yes |
| SQL Server / Polecat | `WolverineFx.SqlServer` | `opts.Policies.OnTransientSqlServerFailure()` | `TransientSqlServerFailure.Is(Exception)` | Yes |
| MySQL | `WolverineFx.MySql` | `opts.Policies.OnTransientMySqlFailure()` | `TransientMySqlFailure.Is(Exception)` | Yes |
| SQLite / Fisher | `WolverineFx.Sqlite` | `opts.Policies.OnTransientSqliteFailure()` | `TransientSqliteFailure.Is(Exception)` | Yes |
| Oracle | `WolverineFx.Oracle` | `opts.Policies.OnTransientOracleFailure()` | `TransientOracleFailure.Is(Exception)` | Yes |
| RavenDB | `WolverineFx.RavenDb` | `opts.Policies.OnTransientRavenDbFailure()` | `TransientRavenDbFailure.Is(Exception)` | No (no Weasel) |
| Cosmos DB | `WolverineFx.CosmosDb` | `opts.Policies.OnTransientCosmosDbFailure()` | `TransientCosmosDbFailure.Is(Exception)` | No (no Weasel) |

Each one returns the usual `PolicyExpression`, so you pick the schedule, and does nothing until you give it an action:

```csharp
opts.Policies.OnTransientSqlServerFailure()
    .ScheduleRetry(1.Seconds(), 5.Seconds(), 30.Seconds())
    .WithExponentialJitter();
```

Roughly, "transient" means:

* **PostgreSQL** -- a `NpgsqlException` where `IsTransient` is true (unreachable server, failover, dropped connection,
  deadlock, serialization failure), the `ObjectDisposedException` on `NpgsqlTransaction` a handler sees after its
  connection broke mid-transaction, and Weasel's `MigrationLockTimeoutException` (see below). The Marten rule and the
  PostgreSQL rule match exactly the same failures. They have different names so that an application with both packages
  can call either one
* **SQL Server** -- deadlock victims, lock timeouts, client timeouts and the Azure SQL "busy, failing over or throttled"
  errors (the list is `TransientSqlServerFailure.ErrorNumbers`), broken or refused connections, the
  `ObjectDisposedException` on `SqlTransaction`, and Weasel's `MigrationLockTimeoutException`, which covers Polecat too.
  A broken or refused connection is recognized by its error class, 20 or 21, whatever its error number is
  <Badge type="tip" text="7.5" />. A server name that's wrong looks just like a server that's down, so that matches as well
* **MySQL** -- anything MySqlConnector reports as `IsTransient` (deadlocks, lock wait timeouts, connection failures),
  plus server shutdown, aborted or lost connections, command timeouts, the `ObjectDisposedException` on `MySqlTransaction`
  and Weasel's `MigrationLockTimeoutException`
* **SQLite** -- `SQLITE_BUSY` and `SQLITE_LOCKED`, including their extended codes, and Weasel's
  `MigrationLockTimeoutException`, which covers Fisher too
* **Oracle** -- anything ODP.NET reports as transient or recoverable, plus deadlocks (ORA-00060), busy resources
  (ORA-00054), serialization failures (ORA-08177), lost or refused connections (ORA-03113, ORA-03114, ORA-12170, ORA-12541 and friends)
  and Weasel's `MigrationLockTimeoutException`
* **RavenDB** -- every node down, a node unavailable, request timeouts, no cluster leader and a database that is still
  loading. A `ConcurrencyException` is **not** matched, because retrying the same change will not get a different answer
* **Cosmos DB** -- status 408, 429, 449 and 503, 410 (Gone) with a retryable sub status, and 404 with sub status 1002
  (read session not available). The Cosmos DB client
  already retries throttled requests on its own, honoring `RetryAfter`, so a 429 that reaches Wolverine has used those up

All of them look through `InnerException` at any depth, so the same failure wrapped by EF Core, Marten, Polecat or Fisher
still matches. Before 7.5, the Marten rule only looked inside a `MartenCommandException`, and missed what EF Core wrapped.
<Badge type="tip" text="7.5" /> The two PostgreSQL rules match an `AggregateException` only if every exception in it is
transient, because the others would fail the message again.

Rules are first match wins, so declare these before a broader rule that also matches the same exception type. The
classifiers are public if you want them in your own predicates.

### Weasel's migration lock timeout <Badge type="tip" text="7.0" />

Before Weasel applies the schema for a feature at runtime, or creates a tenant database, it takes an in-process lock so
that two threads in the same process don't both try. A thread that waits too long for it fails with
`Weasel.Core.Migrations.MigrationLockTimeoutException`, which carries the `Timeout` it waited and a `Description` of
what the other thread was doing. The other thread is usually waiting on a slow or paused database, and the same work
succeeds once it finishes, so all six relational rules above treat it as transient. The lock lives in Weasel's
`DatabaseBase`, which Marten, Polecat, Fisher and Wolverine's own message stores share.

`MigrationLockTimeoutException` derives from `System.TimeoutException`, but none of the rules match a plain
`TimeoutException`. That type is too broad to retry on, and before Weasel 10.0.2 only the message text set this
timeout apart. The lasting fix is to apply your migrations at startup (for example with `AddResourceSetupOnStartup()`
or `db-apply`), so runtime storage checks find the schema already in place and never wait for the lock.
<!-- Jeremy to review -->

::: warning
A retry is at-least-once, not "nothing happened." If the connection is lost while the transaction is being committed,
your application can't know whether the commit made it to the database before the connection went away. The retried
message may be running against work that the first attempt already committed, so handlers that write to the database
need to be idempotent or check for their own earlier work.
:::

## Exception Filtering

::: tip
While many of the examples in this page have shown simple policies based on the type `SqlException`, in real life
you would probably want to filter on specific error codes to fine tune your error handling for SQL failures that
are transient versus failures that imply the message could never be processed.
:::

The attributes are limited to exception type, but the fluent interface has quite a few options to filter exception further with additional
filters, inner exception tests, and compound filters:

<!-- snippet: sample_filtering_by_exception_type -->
<a id='snippet-sample_filtering_by_exception_type'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Policies
            .OnException<SqlException>()
            .Or<InvalidOperationException>(ex => ex.Message.Contains("Intermittent message of some kind"))
            .OrInner<BadImageFormatException>()

            // And apply the "continuation" action to take if the filters match
            .Requeue();

        // Use different actions for different exception types
        opts.Policies.OnException<InvalidOperationException>().RetryTimes(3);
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/Samples/error_handling.cs#L49-L65' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filtering_by_exception_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


## Custom Actions

::: tip
For the sake of granular error handling, it's recommended that your
custom error handler code limit itself to publishing additional messages
rather than trying to do work inline
:::

Wolverine will enable you to create custom exception handling actions as additional steps to take during message failures.
As an example, let's say that when your system is sent a `ShipOrder` message you'd like to send the original
sending service a corresponding `ShippingFailed` message when that `ShipOrder` message fails during processing.

The following code shows how to do this with an inline function:

<!-- snippet: sample_inline_exception_handling_action -->
<a id='snippet-sample_inline_exception_handling_action'></a>
```cs
theReceiver = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.ListenAtPort(receiverPort);
        opts.ServiceName = "Receiver";

        opts.Policies.OnException<ShippingFailedException>()
            .Discard().And(async (_, context, _) =>
            {
                if (context.Envelope?.Message is ShipOrder cmd)
                {
                    await context.RespondToSenderAsync(new ShippingFailed(cmd.OrderId));
                }
            });
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/ErrorHandling/custom_error_action_raises_new_message.cs#L31-L48' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_inline_exception_handling_action' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Optionally, you can implement a new type to handle this same custom logic by
subclassing the `Wolverine.ErrorHandling.UserDefinedContinuation` type like so:

<!-- snippet: sample_shippingorderfailurepolicy -->
<a id='snippet-sample_shippingorderfailurepolicy'></a>
```cs
public class ShippingOrderFailurePolicy : UserDefinedContinuation
{
    public ShippingOrderFailurePolicy() : base(
        $"Send a {nameof(ShippingFailed)} back to the sender on shipping order failures")
    {
    }

    public override async ValueTask ExecuteAsync(IEnvelopeLifecycle lifecycle, IWolverineRuntime runtime,
        DateTimeOffset now, Activity? activity)
    {
        if (lifecycle.Envelope?.Message is ShipOrder cmd)
        {
            await lifecycle
                .RespondToSenderAsync(new ShippingFailed(cmd.OrderId));
        }
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/ErrorHandling/custom_error_action_raises_new_message.cs#L76-L95' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_shippingorderfailurepolicy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

and register that secondary action like this:

<!-- snippet: sample_registering_custom_user_continuation_policy -->
<a id='snippet-sample_registering_custom_user_continuation_policy'></a>
```cs
theReceiver = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.ListenAtPort(receiverPort);
        opts.ServiceName = "Receiver";

        opts.Policies.OnException<ShippingFailedException>()
            .Discard().And<ShippingOrderFailurePolicy>();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/ErrorHandling/custom_error_action_raises_new_message.cs#L115-L126' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_registering_custom_user_continuation_policy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Sending Messages from an OnException Hook

There is a simpler option when the message you want to publish can be derived from the failing message
and the exception itself. An `OnException` method on the handler class -- the
[middleware convention](/guide/handlers/middleware) -- can just *return* the messages to send, and
Wolverine cascades them exactly as it would from the handler method:

<!-- snippet: sample_onexception_returning_outgoing_messages -->
<a id='snippet-sample_onexception_returning_outgoing_messages'></a>
```cs
public record DoThing(Guid Id);

public record ThingFailed(Guid Id, string Reason);

public class VendorRefusedException : Exception
{
    public VendorRefusedException(string message) : base(message)
    {
    }
}

public static class DoThingHandler
{
    public static void Handle(DoThing command)
    {
        throw new VendorRefusedException("vendor refused");
    }

    // Any OutgoingMessages returned from an OnException method is published exactly as it would be from
    // the handler method itself -- so the failure of DoThing becomes a ThingFailed message, and the
    // original exception is swallowed.
    public static OutgoingMessages OnException(VendorRefusedException exception, DoThing command)
    {
        var messages = new OutgoingMessages();
        messages.Add(new ThingFailed(command.Id, exception.Message));

        return messages;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/on_exception_outgoing_messages_4416.cs#L106-L138' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_onexception_returning_outgoing_messages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Sending `DoThing` to this handler publishes a `ThingFailed` message carrying the reason, and the original
exception is swallowed rather than retried or dead-lettered. Note:

* Returning `OutgoingMessages` lets one hook publish **several** messages; a single message type can be
  returned directly instead.
* This runs in the `catch` block around the handler, so it happens *before* any error-handling policy
  would otherwise retry, requeue or dead-letter the message.
* The same convention works on a middleware class listed in `[Middleware(...)]`, which is the way to
  share one failure policy across many handlers.

## Circuit Breaker

::: tip
At this point, the circuit breaker mechanics need to be applied on an endpoint by endpoint basis
:::

Wolverine also supports a [circuit breaker](https://martinfowler.com/bliki/CircuitBreaker.html)
strategy for handling errors. The purpose of a circuit breaker is to pause message handling
*for a single endpoint* if there are a significant percentage of message failures
in order to allow the system to catch up and possibly allow for a distressed subsystem
to recover and stabilize.

The usage of the Wolverine circuit breaker is shown below:

<!-- snippet: sample_circuit_breaker_usage -->
<a id='snippet-sample_circuit_breaker_usage'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Policies.OnException<InvalidOperationException>()
            .Discard();

        opts.ListenToRabbitQueue("incoming")
            .CircuitBreaker(cb =>
            {
                // Minimum number of messages encountered within the tracking period
                // before the circuit breaker will be evaluated
                cb.MinimumThreshold = 10;

                // The time to pause the message processing before trying to restart
                cb.PauseTime = 1.Minutes();

                // The tracking period for the evaluation. Statistics tracking
                cb.TrackingPeriod = 5.Minutes();

                // If the failure percentage is higher than this number, trip
                // the circuit and stop processing
                cb.FailurePercentageThreshold = 10;

                // Optional allow list
                cb.Include<NpgsqlException>(e => e.Message.Contains("Failure"));
                cb.Include<SocketException>();

                // Optional ignore list
                cb.Exclude<InvalidOperationException>();
            });
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/CircuitBreakingTests/Samples.cs#L16-L49' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_circuit_breaker_usage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Note that the exception includes and excludes are optional. If there are no explicit `Include()`
calls, the circuit breaker will assume that every exception should be considered a failure.
Likewise, if there are no `Exclude()` calls, the circuit breaker will not throw out any
exceptions. Also note that **it probably makes no sense to define both `Include()` and `Exclude()`
rules**.

A breaker's failure counts belong to its host, not to one test. They expire after `TrackingPeriod`, and a pause resets them.
When tests share a host, see [circuit breakers and error policies in tests](/guide/testing#circuit-breakers-and-error-policies-in-tests).

## Compensating for a Failed Commit <Badge type="tip" text="7.2" />

A handler, or a middleware type, can have an `OnCommitFailed` method. It runs when the handler's transactional commit
throws, for example on a lost `DcbConcurrencyException` race. It gets the exception and anything the handler created
before the commit, such as a value a `Before` method returned:

```csharp
public static class ReserveSeatHandler
{
    public static async Task<HoldReply> BeforeAsync(ReserveSeat command, IPaymentGateway gateway)
        => await gateway.AuthorizeHoldAsync(command.CardToken, command.Amount);

    public static SeatReserved Handle(ReserveSeat command, [DcbModel] SeatAvailability seats, HoldReply hold)
        => /* decide */;

    // Runs once, on the attempt the error policies will not retry
    public static async Task<HoldVoided> OnCommitFailedAsync(DcbConcurrencyException e, HoldReply hold,
        IPaymentGateway gateway)
    {
        await gateway.VoidHoldAsync(hold.AuthorizationId);
        return new HoldVoided(hold.AuthorizationId);
    }
}
```

* It runs **once**, on the final attempt. While the handler's error policies will still retry the message (an inline
  retry, a requeue or a scheduled retry), it stays out of the way.
* Nothing the failed unit of work cascaded is sent. What `OnCommitFailed` returns is cascaded, and `ISideEffect`
  values run.
* The message is then **complete**: it is neither retried nor dead lettered. To hand it back to the error policies,
  throw from the method.

The same convention works on HTTP endpoints. See
[OnCommitFailed](/guide/http/exception-handling#oncommitfailed) for the details shared by both.

### On Sagas and Actors <Badge type="tip" text="7.4.1" />

`OnCommitFailed` works the same way on a saga, an event-sourced saga and an actor, document or event-sourced. It runs
when saving the saga and committing fail, such as a lost revision check on a saga stored as a document, or a stream
version check on an event-sourced saga or actor. Where the storage writes the saga in the save itself, as the
lightweight database saga storage does, a failed save counts as the failed commit. Before 7.4.1, the method was never
called on a saga or an actor, and the message went on to the error policies.

<!-- snippet: sample_on_commit_failed_on_a_saga -->
<a id='snippet-sample_on_commit_failed_on_a_saga'></a>
```cs
public class RaceParcel : Saga, IRevisioned
{
    public Guid Id { get; set; }
    public int Attempts { get; set; }

    public static RaceParcel Start(StartRaceParcel command) => new() { Id = command.Id };

    public async Task Handle(DeliverRaceParcel command, IDocumentStore store)
    {
        Attempts++;

        // Another session saves the parcel first, so this message's save fails its revision check
        await using var other = store.LightweightSession();
        var copy = await other.LoadAsync<RaceParcel>(command.Id);
        copy!.Attempts += 100;
        other.UpdateRevision(copy, copy.Version + 1);
        await other.SaveChangesAsync();
    }

    // Runs when saving the saga fails, as it does on an ordinary handler
    public static void OnCommitFailed(ConcurrencyException e) => CommitRace.Compensated.Enqueue("document saga");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Marten/on_commit_failed_on_sagas_and_actors_6898.cs#L148-L173' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_on_commit_failed_on_a_saga' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

An actor whose commit failed is not kept in memory by its slot: its next message loads it again from storage.

## Custom Actions for InvokeAsync() <Badge type="tip" text="3.13" />

::: info
This usage was built for a [JasperFx Software](https://jasperfx.net) customer who is using Wolverine by calling `IMessageBus.InvokeAsync()`
directly underneath [Hot Chocolate mutations](https://chillicream.com/docs/hotchocolate/v13/defining-a-schema/mutations). In their case, if the 
mutation action failed more than X number of times, they wanted to send a different message that would try to jumpstart the long running
workflow that is somehow stalled.
:::

This is maybe a little specialized, but let's say you have a reason for calling `IMessageBus.InvokeAsync()` inline, and
that you want to carry out some kind of custom action if the message handler exceeds a certain number of retries (the only
error handling action that applies automatically to `InvokeAsync()`). You can now opt custom actions into applying to 
exceptions thrown by your message handlers during a call to `InvokeAsync()` by specifying an `InvokeResult` value of `Stop`
or `TryAgain` to a custom action. Here's a sample that uses a `CompensatingAction()` helper method for raising other messages
on failures:

<!-- snippet: sample_using_custom_actions_for_inline_processing -->
<a id='snippet-sample_using_custom_actions_for_inline_processing'></a>
```cs
public record ApproveInvoice(string InvoiceId);
public record RequireIntervention(string InvoiceId);

public static class InvoiceHandler
{
    public static void Configure(HandlerChain chain)
    {
        chain.OnAnyException().RetryTimes(3)
            .Then
            .CompensatingAction<ApproveInvoice>((message, ex, bus) => bus.PublishAsync(new RequireIntervention(message.InvoiceId)), 
                
                // By specifying a value here for InvokeResult, I'm making
                // this action apply to failures inside of IMessageBus.InvokeAsync()
                InvokeResult.Stop);
            
        // This is just a long hand way of doing the same thing as CompensatingAction
        // .CustomAction(async (runtime, lifecycle, _) =>
        // {
        //     if (lifecycle.Envelope.Message is ApproveInvoice message)
        //     {
        //         var bus = new MessageBus(runtime);
        //         await bus.PublishAsync(new RequireIntervention(message.InvoiceId));
        //     }
        //
        // }, "Send a compensating action", InvokeResult.Stop);
    }
    
    public static int SucceedOnAttempt = 0;
    
    public static void Handle(ApproveInvoice invoice, Envelope envelope)
    {
        if (envelope.Attempts >= SucceedOnAttempt) return;

        throw new Exception();
    }

    public static void Handle(RequireIntervention message)
    {
        Debug.WriteLine($"Got: {message}");
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/ErrorHandling/custom_action_for_inline_messages.cs#L48-L91' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_custom_actions_for_inline_processing' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Running custom actions indefinitely

In some scenarios you want your custom action to control the retry lifecycle across multiple attempts (e.g., reschedule with a delay until some external condition is met), instead of Wolverine moving the message to the error queue after the first attempt. For that, use `CustomActionIndefinitely(...)`.

`CustomActionIndefinitely` keeps invoking your custom action on subsequent attempts until your code explicitly stops the process. Inside the delegate you can for example:
- Reschedule the message (e.g., with backoff, or by some dynamic values based on exception's payload....) via `lifecycle.ReScheduleAsync(...)`
- Requeue if appropriate
- Or stop further processing by calling `lifecycle.CompleteAsync()` (optionally after logging or publishing a compensating message)

Example:

```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Policies
            .OnException<SpecialException>()
            .CustomActionIndefinitely(async (runtime, lifecycle, ex) =>
            {
                // Stop after 10 attempts
                if (lifecycle.Envelope.Attempts >= 10)
                {
                    // Decide to stop trying; you could also move to an error queue
                    await lifecycle.CompleteAsync();
                    return;
                }

                // Keep trying later with a delay. ScheduleDelayed() counts from the application's
                // TimeProvider, the clock the scheduled message poller compares with
                await lifecycle.ReScheduleAsync(lifecycle.Envelope.ScheduleDelayed(TimeSpan.FromSeconds(15)).ScheduledTime!.Value);
            }, "Handle SpecialException with conditional reschedule/stop");
    }).StartAsync();
```



Note that custom actions would *always* be applied to exceptions thrown in asynchronous message handling. 


### Do this, then retry

A common reason for a custom action is to do some recovery work -- warm a cache, refresh a token, reset a connection -- and then
try the message again. Doing that by hand is awkward because the same custom action runs for both a message received from a
queue, where the retry is `lifecycle.RetryExecutionNowAsync()`, and a message executed inline through `IMessageBus.InvokeAsync()`,
where `RetryExecutionNowAsync()` throws and the retry has to come from returning `InvokeResult.TryAgain`.

`DoThenRetry()` does both for you:

<!-- snippet: sample_do_then_retry -->
<a id='snippet-sample_do_then_retry'></a>
```cs
_host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Discovery.DisableConventionalDiscovery();
        opts.Discovery.IncludeType(typeof(PriceLookupHandler));
        opts.Services.AddSingleton(theCache);

        // When the price cache has gone cold, warm it back up and then try the
        // message again. This works the same way whether the message came from
        // a queue or is being executed inline through IMessageBus.InvokeAsync().
        // After 3 total attempts, the message is dead lettered if it came from a
        // queue, or the exception is thrown to the caller of InvokeAsync()
        opts.OnException<PriceCacheIsColdException>()
            .DoThenRetry(async (runtime, lifecycle, ex) =>
            {
                var cache = runtime.Services.GetRequiredService<PriceCache>();
                await cache.WarmAsync();
            }, maxAttempts: 3);
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/ErrorHandling/do_then_retry.cs#L20-L42' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_do_then_retry' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`maxAttempts` counts the original attempt, just like `Requeue(maxAttempts)`, so `maxAttempts: 3` runs the recovery action at most twice.
Once the attempts are used up, the message is handled the same way as when `RetryTimes()` runs out: it is moved to the dead letter
queue if it came from a queue, and the exception is thrown to the caller of `InvokeAsync()`. You can chain another policy after it
with `Then`, and `DoThenRetry()` is also available on an individual handler chain through `chain.OnException<T>()`.

## Fault Events

Wolverine ships an opt-in mechanism that auto-publishes a strongly-typed
`Fault<T>` envelope whenever a handler for `T` terminally fails. Use it
when distributed consumers want to react to failures programmatically,
or when a typed projection of "what failed and why" is more useful than
inspecting a generic dead-letter queue.

Fault events sit *after* your retry / requeue / DLQ rules above -- they
fire when a message has reached a terminal state per those rules, not
before.

### Quickstart

Opt-in globally:

```csharp
opts.PublishFaultEvents();
```

Subscribe with a normal Wolverine handler -- no special attribute, no
opt-in registration:

```csharp
public static class OrderPlacedFaultHandler
{
    public static void Handle(Fault<OrderPlaced> fault) =>
        Console.WriteLine($"Order {fault.Message.Id} failed: {fault.Exception.Message}");
}
```

Whenever `OrderPlacedHandler` fails terminally (retries exhausted, moved
to error queue, or -- if opted in -- discarded), Wolverine publishes a
`Fault<OrderPlaced>` envelope through the global routing graph.

### Anatomy of `Fault<T>`

```csharp
public record Fault<T>(
    T Message,
    ExceptionInfo Exception,
    int Attempts,
    DateTimeOffset FailedAt,
    string? CorrelationId,
    Guid ConversationId,
    string? TenantId,
    string? Source,
    IReadOnlyDictionary<string, string?> Headers
) where T : class;
```

- `Message` -- the original failing message, exactly as it was deserialized.
- `Exception` -- `ExceptionInfo` record with `Type`, `Message`, `StackTrace`, `InnerExceptions` and `TypeHierarchy` (see below). Inner-exception recursion is depth-capped at 32 to bound payload size.
- `Attempts` -- how many delivery attempts the failing envelope went through before the terminal decision.
- `FailedAt` -- the timestamp of the terminal decision (UTC).
- `CorrelationId`, `ConversationId`, `TenantId`, `Source` -- propagated from the failing envelope. **`Source` is the original sender's identity, not the fault publisher's.**
- `Headers` -- copied from the failing envelope with `wolverine.encryption.*` headers stripped (encryption is decided fresh on the outbound fault hop).

The static `FaultHeaders` class exposes the header names Wolverine uses for faults:

```csharp
public static class FaultHeaders
{
    // Set on every auto-published fault envelope
    public const string AutoPublished  = "wolverine.fault.auto";
    public const string OriginalId     = "wolverine.fault.original_id";
    public const string OriginalType   = "wolverine.fault.original_type";

    // Set on the outgoing message by the sender, not on the fault (7.0)
    public const string ReplyTo        = "wolverine.fault.reply-to";
    public const string ReplyToSender  = "sender";
}
```

`AutoPublished` is set to `"true"` on auto-published faults only.
Hand-published faults (`bus.PublishAsync(new Fault<T>(...))`) do not
carry this header -- useful for distinguishing the two in subscribers
and tests. `OriginalId` and `OriginalType` carry the failing envelope's
ID and Wolverine message-type name so trace consumers can correlate
without inspecting the fault body.

`ReplyTo` is different: it goes on the original message, not on the fault, and tells the receiving service where to
send that message's `Fault<T>` if it fails. `ReplyToSender` is the special value of that header that means "the
sender's reply address". See [Sending a fault back to the sender](#sending-a-fault-back-to-the-sender).

### Matching a fault by exception type <Badge type="tip" text="7.0" />

A fault that arrives from another service carries its exception as an `ExceptionInfo`, not as a live
`Exception`, so you cannot write `fault.Exception is InventoryException`. Starting with Wolverine 7.0,
`ExceptionInfo.TypeHierarchy` records the full names of the thrown type and its base types (most derived
first, stopping before `System.Exception`), and `ExceptionInfo.Is<T>()` / `Is(fullTypeName)` matches the
thrown type or any of its base types:

<!-- snippet: sample_matching_a_remote_exception_by_base_type -->
<a id='snippet-sample_matching_a_remote_exception_by_base_type'></a>
```cs
[Fact]
public void match_a_fault_by_its_exception_type_or_a_base_type()
{
    var info = ExceptionInfo.From(new OutOfStockException("sku-1"));

    // The thrown type, any base type, and System.Exception all match
    info.Is<OutOfStockException>().ShouldBeTrue();
    info.Is<InventoryException>().ShouldBeTrue();
    info.Is<Exception>().ShouldBeTrue();

    // By full type name, for a receiver that cannot reference the sender's exception types
    info.Is("CoreTests.ErrorHandling.Faults.InventoryException").ShouldBeTrue();

    // Unrelated types do not
    info.Is<InvalidOperationException>().ShouldBeFalse();
    info.Is<SomeOtherInventoryException>().ShouldBeFalse();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/ErrorHandling/Faults/ExceptionInfoTests.cs#L208-L228' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_matching_a_remote_exception_by_base_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A fault published by a Wolverine 6.x sender has an empty `TypeHierarchy`, and `Is()` then matches the
thrown type alone. The redaction flags below never remove the type hierarchy, because type names carry
no message payload.

### Delivery semantics and scope

A fault is published when:

- **Moved to error queue (DLQ)** -- every retry policy that ends in DLQ.
- **Discarded** -- only when fault events were turned on with `includeDiscarded: true` (on `PublishFaultEvents()` or a per-type `PublishFault()`).
- **Expired envelope** -- handler entry observes the envelope past its `DeliverBy`; counts as a terminal failure.

A fault is **not** published in these bypass paths:

- **Send-side failures** -- the broker rejects the outbound publish before it ever reached a handler.
- **Unknown message type at the receiver** -- Wolverine cannot synthesize a `T` to wrap.
- **Pre-handler crypto failures** -- `EncryptionPolicyViolationException`, `EncryptionKeyNotFoundException`, `MessageDecryptionException` short-circuit before the handler runs.
- **Fault-publish recursion** -- a failing `Fault<T>` handler will not trigger a `Fault<Fault<T>>`. The recursion guard logs at Debug and emits a `wolverine.fault.recursion_suppressed` activity event.

#### When the fault is written with its dead letter <Badge type="tip" text="7.0" />

Where a fault goes is worked out before the message is moved to the dead letter queue. When the message came in on a
**durable** endpoint and its dead letter goes to the message store, every fault for a destination with a **durable**
sending endpoint (a durable outbox, or a durable local queue) is written in the same transaction as the dead letter,
then sent. A crash right after the move leaves the fault in the outbox, and it is sent when the outbox is recovered.
If the move rolls back, the fault goes with it and the message stays in the inbox.

That needs a message store that can write both in one transaction: PostgreSQL (and Marten), SQL Server, MySQL,
SQLite and RavenDB. Everywhere else the fault is sent right after the move, best-effort, as before 7.0:

- inline and buffered receiving endpoints, which keep no inbox,
- dead letters kept by the broker (native dead letter queues),
- destinations without a durable sending endpoint,
- the Oracle and CosmosDB message stores.

A best-effort fault can be lost in the window between the dead letter commit and the send. It is logged at Error and
counted when the send itself fails.

### Subscribing to faults

Standard handler discovery applies -- write a method named `Handle` /
`HandleAsync` / `Consume` / `ConsumeAsync` taking `Fault<T>` for each
`T` you care about. Routing for the fault envelope uses the global
routing graph; persistence uses the same outbox/inbox you configured
for any other message.

A test-friendly subscriber distinguishes auto-published from
hand-published faults:

```csharp
public static class OrderPlacedFaultHandler
{
    public static void Handle(Fault<OrderPlaced> fault, Envelope envelope)
    {
        var auto = envelope.Headers.TryGetValue(FaultHeaders.AutoPublished, out var v)
            && v == "true";
        Console.WriteLine($"Order {fault.Message.Id} {(auto ? "auto-faulted" : "manually faulted")}");
    }
}
```

> **Naming convention.** Wolverine's conventional handler discovery
> requires class names ending in `Handler` or `Consumer` (or
> `[WolverineHandler]` on the class). A class named
> `OrderPlacedFaultSink` will not be discovered automatically.

### Sending a fault back to the sender <Badge type="tip" text="7.0" />

Fault events are routed like any other message, so the service that fails a message needs a routing rule to get
the fault back to whoever cares. Often that's just the service that sent the message in the first place. Starting
with Wolverine 7.0, the sender can ask for the fault itself when it sends the message:

<!-- snippet: sample_return_fault_to_sender -->
<a id='snippet-sample_return_fault_to_sender'></a>
```cs
// If CheckStock fails for good in inventory, send its Fault<CheckStock> back to this service
await bus.SendAsync(new CheckStock("widget"), new DeliveryOptions().ReturnFaultToSender());
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaFaults/FaultsGoBackToTheSender.cs#L22-L25' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_return_fault_to_sender' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

or name the address it wants the fault sent to:

<!-- snippet: sample_fault_to_an_address -->
<a id='snippet-sample_fault_to_an_address'></a>
```cs
// If CheckStock fails for good in inventory, send its Fault<CheckStock> to this address
await bus.SendAsync(new CheckStock("widget"), new DeliveryOptions().FaultTo(TheServices.OrdersUri));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaFaults/FaultsGoBackToTheSender.cs#L14-L17' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fault_to_an_address' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The full sample is [SagaFaults](https://github.com/JasperFx/CritterStackSamples/tree/main/SagaFaults) in the CritterStackSamples repository.

Either one puts a `wolverine.fault.reply-to` header (`FaultHeaders.ReplyTo`) on the outgoing envelope. When the
message is dead lettered on the receiving side, Wolverine sends its `Fault<T>` to that address:

- The receiver does not need `PublishFaultEvents()`. With fault events off, the fault goes only to the address the
  sender asked for.
- With fault events on, the fault goes to both the receiver's routes and the address the sender asked for, but only
  once to any one address. Two local queues count as the same address, since they reach the same handlers.
- It only happens when the message is moved to the dead letter queue, not when it's discarded.
- `ReturnFaultToSender()` uses the envelope's reply address, so the sender needs a listener the receiver can reach,
  and of course a handler for `Fault<T>`.
- The redaction settings of the receiver still apply to the exception in the fault.
- A receiver on an older version of Wolverine ignores the header, and routes the fault (or doesn't) like it always
  has.

A saga that handles `Fault<T>` asks for the fault of every `T` it sends automatically, unless its service already
routes `Fault<T>` to itself. An explicit `FaultTo()` or `ReturnFaultToSender()` always asks. See
[Sagas](/guide/durability/sagas#hearing-about-failed-steps).

### Per-type fault configuration

Override the global mode and redaction on a single message type:

```csharp
opts.Policies.ForMessagesOfType<OrderPlaced>()
    .PublishFault(includeExceptionMessage: true, includeStackTrace: false);

opts.Policies.ForMessagesOfType<HighVolumeChatter>()
    .DoNotPublishFault();
```

Override semantics:

- A per-type override is **fully specified** -- Mode and redaction never partially inherit from globals. Calling `PublishFault()` with no parameters sets `includeExceptionMessage = true, includeStackTrace = true` (the parameter defaults), even if `PublishFaultEvents(includeExceptionMessage: false)` was set globally. Always pass the redaction flags explicitly when overriding.
- Calls must happen before host startup. `WolverineRuntime.StartAsync` calls `FaultPublishingPolicy.Freeze()`; later attempts to add or change overrides throw `InvalidOperationException`.

### Fault redaction

Two flags on `PublishFaultEvents` (global) and matching parameters on
`PublishFault` (per-type):

```csharp
opts.PublishFaultEvents(
    includeExceptionMessage: false,
    includeStackTrace: false);
```

What gets redacted:

- `Fault<T>.Exception.Message` → `string.Empty`
- `Fault<T>.Exception.StackTrace` → `null`
- Recurses through `InnerException` and `AggregateException.InnerExceptions`.
- `ExceptionInfo.Type` is always preserved (type names are in source code anyway).
- Headers, `Source`, correlation/conversation/tenant IDs are never redacted.

> **Note:** redaction targets `Fault<T>.Exception` only. The original
> message instance `T` carried as `Fault<T>.Message` is unchanged -- that
> is what fault events are *for*. If `T` itself is sensitive, the
> per-type encryption pairing (next section) is the right tool.

### Fault encryption pairing

Calling `Policies.ForMessagesOfType<T>().Encrypt()` automatically
registers the encrypting serializer rule for `Fault<T>` and adds
`typeof(Fault<T>)` to the receive-side encryption requirement set. No
manual setup. Skipped for value-type `T` because `Fault<T>` requires
`T : class`.

See **[Message Encryption → Fault events](/guide/runtime/encryption#fault-events)**
for the byte-level mechanics, the `wolverine.encryption.*` header
strip, and the receive-side `RequireEncryption()` interaction. Note in
particular that `RequireEncryption()` is a **receive-side guard only** -- 
it does not constrain the outbound republish of an auto-published
`Fault<T>` triggered by failures on that listener.

### Fault observability

Three Activity events are added to the failing envelope's span:

- `wolverine.fault.published` -- when a fault is enqueued for routing.
- `wolverine.fault.no_route` -- when no route exists for `Fault<T>`. Tagged with `messaging.message_type`.
- `wolverine.fault.recursion_suppressed` -- when the recursion guard fires.

One counter:

- `wolverine.fault_publish.failures` -- `Counter<int>`, incremented per auto-published fault that failed to publish, tagged with the message type and the exception type.

On publish failure (the `MUST NOT throw` contract): the publisher
catches, logs at Error, sets the activity status to Error, and emits a
`wolverine.fault.publish.failed` activity event.

Outbound `Fault<T>` envelopes inherit `ConversationId`, `CorrelationId`,
and `TraceParent` from the failing envelope, so distributed traces stay
connected across the failure → fault hop.

### Testing fault events with `ITrackedSession`

The tracked-session API surfaces auto-published faults so test
assertions don't have to subscribe explicitly:

```csharp
var tracked = await host.TrackActivity()
    .DoNotAssertOnExceptionsDetected()
    .SendMessageAndWaitAsync(new OrderPlaced(...));

var faults = tracked.AutoFaultsPublished.OfType<Fault<OrderPlaced>>().ToArray();
faults.ShouldHaveSingleItem();
```

Hand-published `bus.PublishAsync(new Fault<T>(...))` calls do **not**
appear in `AutoFaultsPublished` -- only auto-header'd ones do. This lets
tests distinguish unintended auto-publishes from intentional manual
ones.

### Fault event pitfalls

- **`Fault<T>.ToString()` leaks `Message` plaintext.** Positional records auto-generate a `ToString` that includes every field. Logging `$"Got {fault}"` writes the wrapped `T` plaintext into your log sink. For sensitive `T`, use the encryption pairing AND avoid logging the fault directly.
- **`RequireEncryption()` does not constrain outbound faults.** Marking a listener `.RequireEncryption()` only rejects unencrypted *inbound* envelopes on that listener; it has no effect on whether a `Fault<T>` triggered by a failure on that listener is encrypted on its outbound hop. Use the per-type `Encrypt()` pairing for outbound protection.
- **Manual `bus.PublishAsync(new Fault<T>(...))` skips the auto-header.** That is by design -- assertions and `ITrackedSession.AutoFaultsPublished` distinguish auto from manual. Filtering on `FaultHeaders.AutoPublished` excludes manual publishes.
- **Recursion suppression is silent in metrics.** There's no counter for a suppressed recursive fault. Watch for the `wolverine.fault.recursion_suppressed` activity event if you suspect a Fault-handler is faulting.
- **Per-type override defaults are NOT global defaults.** `Policies.ForMessagesOfType<T>().PublishFault()` with no parameters uses the parameter defaults (`true` / `true`), independent of the global `PublishFaultEvents(...)` redaction settings. Always pass the redaction flags explicitly when overriding.

### See also

- [Message Encryption → Fault events](/guide/runtime/encryption#fault-events) -- byte-level encryption interaction.
- [`FaultEventsAndEncryption`](https://github.com/JasperFx/CritterStackSamples/tree/main/FaultEventsAndEncryption) -- runnable single-process sample in the CritterStackSamples repository.
