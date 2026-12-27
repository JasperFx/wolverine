# Instrumentation and Metrics

Wolverine logs through the standard .NET `ILogger` abstraction, and there's nothing special you need to do
to enable that logging other than using one of the standard approaches for bootstrapping a .NET application
using `IHostBuilder`. Wolverine is logging all messages sent, received, and executed inline.

::: info
Inside of message handling, Wolverine is using `ILogger<T>` where `T` is the **message type**. So if you want
to selectively filter logging levels in your application, rely on the message type rather than the handler type.
:::

## Configuring Message Logging Levels

Wolverine automatically logs the execution start and stop of all message handling with `LogLevel.Debug`. Likewise, Wolverine
logs the successful completion of all messages (including the capture of cascading messages and all middleware) with `LogLevel.Debug`.
That success log was `LogLevel.Information` before 6.21 (GH-3490); call `opts.Policies.MessageSuccessLogLevel(LogLevel.Information)`
if you want it back. You can override either log level for your whole system like so:

<!-- snippet: sample_turning_down_message_logging -->
<a id='snippet-sample_turning_down_message_logging'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Turn off all logging of the message execution starting and finishing
        // The default is Debug
        opts.Policies.MessageExecutionLogLevel(LogLevel.None);

        // Turn off Wolverine's built in logging of all successful
        // message processing. The default is Debug
        opts.Policies.MessageSuccessLogLevel(LogLevel.None);
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/LoggingUsage.cs#L25-L39' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_turning_down_message_logging' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The sample up above turns down the logging on a global, application level. If you have some kind of command message where
you don't want logging for that particular message type, but do for all other message types, you can override the log
level for only that specific message type like so:

<!-- snippet: sample_customized_handler_using_configure -->
<a id='snippet-sample_customized_handler_using_configure'></a>
```cs
public class CustomizedHandler
{
    public void Handle(SpecialMessage message)
    {
        // actually handle the SpecialMessage
    }

    public static void Configure(HandlerChain chain)
    {
        chain.Middleware.Add(new CustomFrame());

        // Turning off all execution tracking logging
        // from Wolverine for just this message type
        // Error logging will still be enabled on failures
        chain.SuccessLogLevel = LogLevel.None;
        chain.ProcessingLogLevel = LogLevel.None;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Configuration/can_customize_handler_chain_through_Configure_call_on_HandlerType.cs#L25-L45' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_customized_handler_using_configure' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Methods on message handler types with the signature:

```csharp
public static void Configure(HandlerChain chain)
```

will be called by Wolverine to apply message type specific overrides to Wolverine's message handling.

### Failed attempts

Every failed attempt to handle a message is logged at `Error` by default, including one that an error handling rule <!-- Jeremy to review -->
then retries. Lower it for the whole application with `opts.Policies.MessageFailureLogLevel(LogLevel.Warning)`, or for
one handler with `chain.FailureLogLevel` or `[WolverineLogging(FailureLogLevel = LogLevel.Warning)]`.

<Badge type="tip" text="7.0" /> The `Envelope {Name}#{Id} was rescheduled to queue` line Wolverine writes for every <!-- Jeremy to review -->
`Requeue()`, `ScheduleRetry()` and `DeferAsync()` follows the same level. Before 7.0 it was always logged at `Error`
(GH-5661).

## Full Tracing for InvokeAsync <Badge type="tip" text="5.25" />

By default, messages processed via `InvokeAsync()` (Wolverine's in-process mediator) use lightweight tracking
without emitting the same structured log messages that transport-received messages produce. If you need full
observability for inline invocations -- for example, when using Wolverine purely as a mediator within an HTTP
application -- you can opt into full tracing:

```csharp
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Emit the same structured log messages for InvokeAsync()
        // as Wolverine does for transport-received messages
        opts.InvokeTracing = InvokeTracingMode.Full;
    }).StartAsync();
```

When `InvokeTracingMode.Full` is enabled, `InvokeAsync()` will emit:
- **Execution started** -- logged at the configured `MessageExecutionLogLevel` (default `Debug`)
- **Message succeeded** -- logged at the configured `MessageSuccessLogLevel` (default `Debug`)
- **Message failed** -- logged at `Error` level with the exception
- **Execution finished** -- logged at the configured `MessageExecutionLogLevel`

These are the same log messages and event IDs that Wolverine already uses for messages received from
external transports like RabbitMQ, Kafka, or Azure Service Bus. This makes it easy to use a single
log query to observe all message processing regardless of how messages enter the system.

## Configuring Health Check Tracing

Wolverine's node agent controller performs health checks periodically (every 10 seconds by default) to maintain node assignments and cluster state. By default, these health checks emit Open Telemetry traces named `wolverine_node_assignments`, which can result in high trace volumes in observability platforms.

You can control this tracing behavior through the `DurabilitySettings`:

<!-- snippet: sample_configuring_health_check_tracing -->
<a id='snippet-sample_configuring_health_check_tracing'></a>
```cs
// Disable the "wolverine_node_assignments" traces entirely
opts.Durability.NodeAssignmentHealthCheckTracingEnabled = false;

// Or, sample those traces to only once every 10 minutes
// opts.Durability.NodeAssignmentHealthCheckTraceSamplingPeriod = TimeSpan.FromMinutes(10);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/OpenTelemetry/OtelWebApiWolverineMarten/Program.cs#L18-L24' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_health_check_tracing' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Controlling Message Specific Logging and Tracing

While Open Telemetry tracing can be disabled on an endpoint by endpoint basis, you may want to disable Open Telemetry
tracing for specific message types. You may also want to modify the log levels for message success and message execution
on a message type by message type basis. While you *can* also do that with custom handler chain policies, the easiest
way to do that is to use the `[WolverineLogging]` attribute on either the handler type or the handler method as shown 
below:

<!-- snippet: sample_using_wolverine_logging_attribute -->
<a id='snippet-sample_using_wolverine_logging_attribute'></a>
```cs
public record QuietMessage;

public record VerboseMessage;

public class QuietAndVerboseMessageHandler
{
    [WolverineLogging(
        telemetryEnabled:false,
        successLogLevel: LogLevel.None,
        executionLogLevel:LogLevel.Trace)]
    public void Handle(QuietMessage message)
    {
        Console.WriteLine("Hush!");
    }
    
    [WolverineLogging(
        // Enable Open Telemetry tracing
        TelemetryEnabled = true, 
        
        // Log on successful completion of this message
        SuccessLogLevel = LogLevel.Information, 
        
        // Log on execution being complete, but before Wolverine does its own book keeping
        ExecutionLogLevel = LogLevel.Information, 
        
        // Throw in yet another contextual logging statement
        // at the beginning of message execution
        MessageStartingLevel = LogLevel.Debug)]
    public void Handle(VerboseMessage message)
    {
        Console.WriteLine("Tell me about it!");
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/logging_configuration.cs#L78-L113' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_wolverine_logging_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


## Log Message Execution Start

Wolverine is absolutely meant for "grown up development," so there's a few options for logging and instrumentation. While Open Telemetry logging 
is built in and will always give you the activity span for message execution start and finish, you may want the start of each
message execution to be logged as well. Rather than force your development teams to write repetitive logging statements for every single
message handler method, you can ask Wolverine to do that for you:

<!-- snippet: sample_log_message_starting -->
<a id='snippet-sample_log_message_starting'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Opt into having Wolverine add a log message at the beginning
        // of the message execution
        opts.Policies.LogMessageStarting(LogLevel.Information);
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/LoggingUsage.cs#L11-L20' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_log_message_starting' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This will append log entries looking like this:

```text
[09:41:00 INF] Starting to process <MessageType> (<MessageId>)
```

With only the defaults, Wolverine is logging the type of message and the message id. As shown in the next section, you can also add
additional context to these log messages.

In conjunction with the "audited members" that are added to these logging statements, all the logging in Wolverine is using structural logging
for better searching within your logs. 

## Contextual Logging with Audited Members

::: tip
As of version 5.5, Wolverine will automatically audit any property that refers to a [saga identity](/guide/durability/sagas) or to an event stream
identity within the [aggregate handler workflow](/guide/durability/marten/event-sourcing) with Marten event sourcing.
:::

::: warning
Be cognizant of the information you're writing to log files or Open Telemetry data and whether or not that data
is some kind of protected data like personal data identifiers.
:::

Wolverine gives you the ability to mark public fields or properties on message types as "audited members" that will be
part of the logging messages at the beginning of message execution described in the preview section, and also in the Open Telemetry support described in the
next section.

To explicitly mark members as "audited", you *can* use attributes within your message types (and these are inherited) like so:

<!-- snippet: sample_using_audit_attribute -->
<a id='snippet-sample_using_audit_attribute'></a>
```cs
public class AuditedMessage
{
    [Audit]
    public string Name { get; set; } = null!;

    [Audit("AccountIdentifier")] public int AccountId;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Configuration/auditing_determination.cs#L114-L123' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_audit_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or if you are okay using a common message interface for common identification like "this message targets an account/organization/tenant/client"
like the `IAccountCommand` shown below:

<!-- snippet: sample_account_message_for_auditing -->
<a id='snippet-sample_account_message_for_auditing'></a>
```cs
// Marker interface
public interface IAccountMessage
{
    public int AccountId { get; }
}

// A possible command that uses our marker interface above
public record DebitAccount(int AccountId, decimal Amount) : IAccountMessage;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Configuration/auditing_determination.cs#L148-L158' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_account_message_for_auditing' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

You can specify audited members through this syntax:

<!-- snippet: sample_explicit_registration_of_audit_properties -->
<a id='snippet-sample_explicit_registration_of_audit_properties'></a>
```cs
// opts is WolverineOptions inside of a UseWolverine() call
opts.Policies.ForMessagesOfType<IAccountMessage>().Audit(x => x.AccountId);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Configuration/auditing_determination.cs#L73-L77' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_explicit_registration_of_audit_properties' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
**Each expression has to be a direct member access on the message type**, because Wolverine writes the member
straight into the generated code. Anything else -- a coalesce like `x => x.Name ?? string.Empty`, a method call,
or a nested member like `x => x.Inner.Name` -- is rejected with an `ArgumentOutOfRangeException` at configuration
time. Use a computed property on the message type marked with `[Audit]` instead.
:::

This will extend your log entries to like this:

```text
[09:41:00 INFO] Starting to process IAccountMessage ("018761ad-8ed2-4bc9-bde5-c3cbb643f9f3") with AccountId: "c446fa0b-7496-42a5-b6c8-dd53c65c96c8"
```

## Wire Tap <Badge type="tip" text="5.13" />

Wolverine supports the [Wire Tap](https://www.enterpriseintegrationpatterns.com/patterns/messaging/WireTap.html) pattern
from the Enterprise Integration Patterns book. A wire tap lets you record a copy of every message flowing through
configured endpoints for auditing, compliance, analytics, or monitoring purposes -- without affecting the primary
message processing pipeline.

### Defining a Wire Tap

Implement the `IWireTap` interface:

```csharp
public class AuditWireTap : IWireTap
{
    private readonly IAuditStore _store;

    public AuditWireTap(IAuditStore store)
    {
        _store = store;
    }

    public async ValueTask RecordSuccessAsync(Envelope envelope)
    {
        await _store.RecordAsync(new AuditEntry
        {
            MessageId = envelope.Id,
            MessageType = envelope.MessageType,
            Destination = envelope.Destination?.ToString(),
            Timestamp = DateTimeOffset.UtcNow,
            Succeeded = true
        });
    }

    public async ValueTask RecordFailureAsync(Envelope envelope, Exception exception)
    {
        await _store.RecordAsync(new AuditEntry
        {
            MessageId = envelope.Id,
            MessageType = envelope.MessageType,
            Destination = envelope.Destination?.ToString(),
            Timestamp = DateTimeOffset.UtcNow,
            Succeeded = false,
            ExceptionType = exception.GetType().Name,
            ExceptionMessage = exception.Message
        });
    }
}
```

::: warning
**Implementations must never allow exceptions to escape.** Wolverine wraps wire tap calls in a safety-net `try/catch`,
but if your wire tap throws, the exception will only be logged -- it will *not* retry or affect message processing.
Your implementation should handle all errors internally (e.g., log and swallow) to avoid polluting application logs
with wire tap noise.
:::

::: tip
For production wire taps that write to a database or external system, consider using `System.Threading.Channels`
(specifically the `BatchingChannel` from JasperFx's `JasperFx.Blocks` namespace, which Wolverine uses internally) to batch the recording operations. This keeps the wire tap
mechanics off the hot path of message handling, improving throughput while batching database writes for efficiency.
:::

### Registering a Wire Tap

Register your `IWireTap` in the IoC container. **Singleton lifetime is strongly recommended** since wire taps are
resolved once per endpoint at startup:

```csharp
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Register a singleton wire tap
        opts.Services.AddSingleton<IWireTap, AuditWireTap>();
    }).StartAsync();
```

### Enabling Wire Taps on Endpoints

Wire taps must be explicitly enabled on each endpoint -- there is no global "enable everywhere" switch. This is
intentional: you should deliberately choose which endpoints need auditing.

```csharp
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Services.AddSingleton<IWireTap, AuditWireTap>();

        // Enable on a specific listener
        opts.ListenToRabbitQueue("incoming").UseWireTap();

        // Enable on a specific sender
        opts.PublishAllMessages().ToRabbitExchange("outgoing").UseWireTap();

        // Enable on a specific local queue
        opts.LocalQueue("important").UseWireTap();

        // Enable across all external listeners (excludes local queues)
        opts.Policies.AllListeners(x => x.UseWireTap());

        // Enable across all local queues separately
        opts.Policies.AllLocalQueues(x => x.UseWireTap());

        // Enable across all sender endpoints
        opts.Policies.AllSenders(x => x.UseWireTap());
    }).StartAsync();
```

### Using Keyed Wire Taps

If different endpoints need different wire tap implementations (e.g., one endpoint writes to a compliance database
while another sends to a monitoring service), use keyed services:

```csharp
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Register multiple wire tap implementations
        opts.Services.AddSingleton<IWireTap, ComplianceWireTap>();
        opts.Services.AddKeyedSingleton<IWireTap>("monitoring", new MonitoringWireTap());

        // Default wire tap (uses the non-keyed registration)
        opts.ListenToRabbitQueue("orders").UseWireTap();

        // Specific wire tap by service key
        opts.ListenToRabbitQueue("payments").UseWireTap("monitoring");
    }).StartAsync();
```

### What Gets Recorded

- **`RecordSuccessAsync`** is called when:
  - A message has been successfully handled at a listening endpoint
  - A message has been successfully sent from a sending endpoint
- **`RecordFailureAsync`** is called when:
  - Message handling fails at a listening endpoint after exhausting all error handling policies (moved to dead letter queue)

### Auditing and Compliance Considerations

For systems with regulatory auditing requirements (SOC 2, HIPAA, PCI-DSS, GDPR):

- Wire taps provide a natural integration point for recording message flow for audit trails
- Combine with Wolverine's [contextual logging and audited members](#contextual-logging-with-audited-members) to include business identifiers in your audit records
- The `Envelope` passed to wire tap methods includes correlation IDs, tenant IDs, and message metadata useful for compliance reporting
- Consider separate wire tap implementations per compliance domain using keyed services

## Open Telemetry

Wolverine also supports the [Open Telemetry](https://opentelemetry.io/docs/instrumentation/net/) standard for distributed tracing. To enable
the collection of Open Telemetry data, you need to add Wolverine as a data source as shown in this
code sample:

<!-- snippet: sample_enabling_open_telemetry -->
<a id='snippet-sample_enabling_open_telemetry'></a>
```cs
// builder.Services is an IServiceCollection object
builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("OtelWebApi")) // <-- sets service name
    .WithTracing(tracing =>
    {
        tracing
            .AddAspNetCoreInstrumentation()

            // This is absolutely necessary to collect the Wolverine
            // open telemetry tracing information in your application
            .AddSource("Wolverine");
    })
    .UseOtlpExporter();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/OpenTelemetry/OtelWebApi/Program.cs#L37-L52' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_enabling_open_telemetry' title='Start of snippet'>anchor</a></sup>
<a id='snippet-sample_enabling_open_telemetry-1'></a>
```cs
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => { tracing.AddSource("Wolverine"); })
    .WithMetrics(metrics => { metrics.AddMeter("Wolverine"); })
    .UseOtlpExporter();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/OpenTelemetry/OtelWebApiWolverineMarten/Program.cs#L36-L42' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_enabling_open_telemetry-1' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
As of 7.0 the exported `Meter` is named exactly `Wolverine`, the same as the `ActivitySource` for traces, so
`AddMeter("Wolverine")` collects every Wolverine metric. The service is identified by the OpenTelemetry resource
(`OTEL_SERVICE_NAME`) and by the `source` tag on the message-level measurements (the [metrics table](#metrics) lists the few instruments without it), not by the meter name. Before 7.0 the meter
was named `Wolverine:{ServiceName}` and needed `AddMeter("Wolverine*")`; the wildcard still works, and also picks up
the separate `Wolverine.AI` and `Wolverine.CritterWatch` meters. See the [migration guide](/guide/migration#opentelemetry-meter-and-metric-names-breaking).
:::

::: tip
Wolverine 1.7 added the ability to disable Open Telemetry tracing on an endpoint by endpoint basis, and **finally** turned
off Otel tracing of internal Wolverine messages
:::

Open Telemetry tracing can be selectively disabled on an endpoint by endpoint basis with this API:

<!-- snippet: sample_disabling_open_telemetry_by_endpoint -->
<a id='snippet-sample_disabling_open_telemetry_by_endpoint'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts
            .PublishAllMessages()
            .ToPort(2222)

            // Disable Open Telemetry data collection on
            // all messages sent, received, or executed
            // from this endpoint
            .TelemetryEnabled(false);
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/DisablingOpenTelemetry.cs#L11-L25' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_disabling_open_telemetry_by_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Note that this `TelemetryEnabled()` method is available on all possible subscriber and listener types within Wolverine.
This flag applies to all messages sent, received, or executed at a particular endpoint.

Wolverine endeavors to publish OpenTelemetry spans or activities for meaningful actions within a Wolverine application. Here
are the specific span names, activity names, and tag names emitted by Wolverine:

<!-- snippet: sample_wolverine_open_telemetry_tracing_spans_and_activities -->
<a id='snippet-sample_wolverine_open_telemetry_tracing_spans_and_activities'></a>
```cs
/// <summary>
/// ActivityEvent marking when an incoming envelope is discarded
/// </summary>
public const string EnvelopeDiscarded = "wolverine.envelope.discarded";

/// <summary>
/// ActivityEvent marking when an incoming envelope is being moved to the error queue
/// </summary>
public const string MovedToErrorQueue = "wolverine.error.queued";

/// <summary>
/// ActivityEvent marking that a Fault&lt;T&gt; was successfully auto-published
/// for an envelope being moved to the error queue or discarded.
/// </summary>
public const string FaultPublished = "wolverine.fault.published";

/// <summary>
/// ActivityEvent marking that auto-publishing a Fault&lt;T&gt; failed —
/// the underlying error is logged and metered, never thrown.
/// </summary>
public const string FaultPublishFailed = "wolverine.fault.publish.failed";

/// <summary>
/// ActivityEvent marking that auto-publishing a Fault&lt;T&gt; was skipped because
/// no routes are configured for the fault message type. Operator must wire either
/// a remote subscriber (PublishMessage&lt;Fault&lt;T&gt;&gt;().To(...)) or a local handler.
/// </summary>
public const string FaultNoRoute = "wolverine.fault.no_route";

/// <summary>
/// ActivityEvent marking that auto-publishing was suppressed because the message being
/// processed is itself a Fault&lt;T&gt; — Wolverine never publishes Fault&lt;Fault&lt;T&gt;&gt;.
/// Almost always indicates a misconfigured recursive handler.
/// </summary>
public const string FaultRecursionSuppressed = "wolverine.fault.recursion_suppressed";

/// <summary>
/// ActivityEvent marking that a send-side dead-letter movement bypassed
/// auto-Fault publishing (the fault subsystem is receive-side only). Emitted
/// only when fault publishing is globally enabled — operators using per-type
/// PublishFault opt-in only will not see this event.
/// </summary>
public const string FaultBypassedSendSide = "wolverine.fault.bypassed.send_side";

/// <summary>
/// ActivityEvent marking that an unknown-message-type DLQ movement bypassed
/// auto-Fault publishing (no T to construct Fault&lt;T&gt; for). Emitted only
/// when fault publishing is globally enabled.
/// </summary>
public const string FaultBypassedUnknownType = "wolverine.fault.bypassed.unknown_type";

/// <summary>
/// ActivityEvent marking when an incoming envelope does not have a known message
/// handler and is being shunted to registered "NoHandler" actions
/// </summary>
public const string NoHandler = "wolverine.no.handler";

/// <summary>
/// ActivityEvent marking when a message failure is configured to pause the message listener
/// where the message was handled. This is tied to error handling policies
/// </summary>
public const string PausedListener = "wolverine.paused.listener";

/// <summary>
/// Span that is emitted when a listener circuit breaker determines that there are too many
/// failures and listening should be paused
/// </summary>
public const string CircuitBreakerTripped = "wolverine.circuit.breaker.triggered";

/// <summary>
/// Span emitted when a listening agent is started or restarted
/// </summary>
public const string StartingListener = "wolverine.starting.listener";

/// <summary>
/// Span emitted when a listening agent is stopping
/// </summary>
public const string StoppingListener = "wolverine.stopping.listener";

/// <summary>
/// Span emitted when a listening agent is being paused
/// </summary>
public const string PausingListener = "wolverine.pausing.listener";

/// <summary>
/// ActivityEvent marking that an incoming envelope is being requeued after a message
/// processing failure
/// </summary>
public const string EnvelopeRequeued = "wolverine.envelope.requeued";

/// <summary>
/// ActivityEvent marking that an incoming envelope is being retried after a message
/// processing failure
/// </summary>
public const string EnvelopeRetry = "wolverine.envelope.retried";

/// <summary>
/// ActivityEvent marking than an incoming envelope has been rescheduled for later
/// execution after a failure
/// </summary>
public const string ScheduledRetry = "wolverine.envelope.rescheduled";

/// <summary>
/// Tag name trying to explain why a sender or listener was stopped or paused
/// </summary>
public const string StopReason = "wolverine.stop.reason";

/// <summary>
/// The Wolverine Uri that identifies what sending or listening endpoint the activity
/// refers to
/// </summary>
public const string EndpointAddress = "wolverine.endpoint.address";

/// <summary>
/// A stop reason when back pressure policies call for a pause in processing in a single endpoint
/// </summary>
public const string TooBusy = "TooBusy";

/// <summary>
/// A span emitted when a sending agent for a specific endpoint is paused
/// </summary>
public const string SendingPaused = "wolverine.sending.pausing";

/// <summary>
/// A span emitted when a sending agent is resuming after having been paused
/// </summary>
public const string SendingResumed = "wolverine.sending.resumed";

/// <summary>
/// A stop reason when sending agents are paused after too many sender failures
/// </summary>
public const string TooManySenderFailures = "TooManySenderFailures";

/// <summary>
/// Activity tag for the saga identity value when processing a saga message
/// </summary>
public const string SagaId = "wolverine.saga.id";

/// <summary>
/// GH-6343. Activity tag for the identity of the actor a message is for, <c>actor://{name}/{id}</c>. On spans only,
/// never on a metric, so a trace can be found by actor
/// </summary>
public const string ActorId = "wolverine.actor.id";

/// <summary>
/// GH-6343. Activity tag for the alias of the actor type a message is for
/// </summary>
public const string ActorAlias = "wolverine.actor.alias";

/// <summary>
/// Activity tag set when an envelope being processed carries a
/// <see cref="Envelope.ScheduledTime"/> — i.e. it was previously
/// scheduled for delayed delivery (saga timeout, deferred command,
/// retry-with-delay, …) rather than dispatched immediately. Useful
/// for trace queries that want to distinguish "first-time delivery"
/// from "scheduled re-entry" in saga workflows where timeout
/// messages re-enter the saga after a wait.
/// </summary>
public const string MessageScheduled = "wolverine.message.scheduled";

/// <summary>
/// The name of the opts.Schedules recurring schedule that published this envelope, carried on
/// every activity for an occurrence (and consumed downstream by CritterWatch). Absent for
/// everything that is not a recurring-message occurrence.
/// </summary>
public const string ScheduleName = "wolverine.schedule.name";

/// <summary>
/// The occurrence instant of the recurring schedule that published this envelope — which
/// scheduled firing this span belongs to — as a round-trippable UTC timestamp. Absent for
/// everything that is not a recurring-message occurrence. Deliberately a trace tag only and
/// never a metrics tag: one distinct value per firing would make it unbounded cardinality.
/// </summary>
public const string ScheduleOccurrence = "wolverine.schedule.occurrence";

/// <summary>
/// Span emitted by the recurring message agent around the publish of each occurrence of an
/// opts.Schedules schedule, tagged with <see cref="ScheduleName"/> and <see cref="ScheduleOccurrence"/>.
/// It is the parent the occurrence's envelope points at, so every firing is its own bounded trace
/// rather than a child of whatever activity happened to be current when the agent started.
/// </summary>
public const string RecurringOccurrence = "wolverine.recurring.occurrence";

/// <summary>
/// Activity tag for the saga type full name when processing a saga message
/// </summary>
public const string SagaType = "wolverine.saga.type";

/// <summary>
/// Activity tag for the aggregate stream identity when processing an aggregate handler workflow
/// </summary>
public const string StreamId = "wolverine.stream.id";

/// <summary>
/// Activity tag for the natural key an aggregate handler workflow loads its aggregate by. The stream id isn't
/// known until the aggregate is loaded, so <see cref="StreamId" /> is set after the load. GH-5947.
/// </summary>
public const string StreamNaturalKey = "wolverine.stream.natural_key";

/// <summary>
/// Activity tag for the aggregate type full name when processing an aggregate handler workflow
/// </summary>
public const string StreamType = "wolverine.stream.type";

/// <summary>
/// Span name emitted when a streaming handler is executing via StreamAsync
/// </summary>
public const string StreamingExecution = "wolverine.streaming";

/// <summary>
/// ActivityEvent emitted when the handler phase of a streaming invocation completes
/// and iteration of the returned sequence is about to begin
/// </summary>
public const string StreamingStarted = "wolverine.stream.handler.started";

/// <summary>
/// ActivityEvent emitted when a streaming handler sequence is fully consumed or cancelled
/// </summary>
public const string StreamingCompleted = "wolverine.stream.handler.completed";

/// <summary>
/// ActivityEvent emitted by the codegen wrapper around the user handler MethodCall
/// immediately before the handler body runs. Opt-in via
/// <c>WolverineOptions.Tracking.HandlerExecutionDiagnosticsEnabled</c>.
/// </summary>
public const string HandlerStarted = "wolverine.handler.started";

/// <summary>
/// ActivityEvent emitted by the codegen wrapper around the user handler MethodCall
/// immediately after the handler body returns successfully. Opt-in via
/// <c>WolverineOptions.Tracking.HandlerExecutionDiagnosticsEnabled</c>.
/// </summary>
public const string HandlerFinished = "wolverine.handler.finished";

/// <summary>
/// ActivityEvent emitted by the codegen wrapper around the FlushOutgoingMessages
/// MethodCall immediately before the call. Opt-in via
/// <c>WolverineOptions.Tracking.OutboxDiagnosticsEnabled</c>.
/// </summary>
public const string OutboxFlushing = "wolverine.outbox.flushing";

/// <summary>
/// ActivityEvent emitted by the codegen wrapper around the FlushOutgoingMessages
/// MethodCall immediately after the call returns. Opt-in via
/// <c>WolverineOptions.Tracking.OutboxDiagnosticsEnabled</c>.
/// </summary>
public const string OutboxPublished = "wolverine.outbox.published";

/// <summary>
/// Activity tag (milliseconds): elapsed time from producer <see cref="Envelope.SentAt"/>
/// to consumer activity start. Opt-in via
/// <c>WolverineOptions.Tracking.HandlerExecutionDiagnosticsEnabled</c>.
/// </summary>
public const string EnvelopeTransportLagMs = "wolverine.envelope.transport_lag_ms";

/// <summary>
/// Activity tag (milliseconds): elapsed time from worker-queue handoff
/// (<see cref="Envelope.ReceivedAt"/>) to handler activity start. Opt-in via
/// <c>WolverineOptions.Tracking.HandlerExecutionDiagnosticsEnabled</c>.
/// </summary>
public const string EnvelopeReceiveDwellMs = "wolverine.envelope.receive_dwell_ms";

/// <summary>
/// Span name emitted around inbound envelope deserialization. Opt-in via
/// <c>WolverineOptions.Tracking.DeserializationSpanEnabled</c>.
/// </summary>
public const string Deserialize = "wolverine.deserialize";

/// <summary>
/// ActivityEvent marking that the first request with an idempotency key did its work, and its claim on the key
/// is kept for repeats to be answered from. GH-5613: or that a message or request with a
/// <c>[Deduplicated]</c> id was let through, and its claim is kept
/// </summary>
public const string DeduplicationClaimed = "wolverine.deduplication.claimed";

/// <summary>
/// GH-5613. ActivityEvent marking that a message or request was refused by <c>[Deduplicated]</c>, because its id
/// is already claimed
/// </summary>
public const string DeduplicationDuplicate = "wolverine.deduplication.duplicate";

/// <summary>
/// ActivityEvent marking that a repeat of a request was answered with the first request's stored response
/// </summary>
public const string DeduplicationReplayed = "wolverine.deduplication.replayed";

/// <summary>
/// ActivityEvent marking that an idempotency key was reused for a different request, which was refused
/// </summary>
public const string DeduplicationMismatched = "wolverine.deduplication.mismatched";

/// <summary>
/// ActivityEvent marking that a repeat was refused because the first request with its key is still running,
/// or its claim has no stored response to answer with
/// </summary>
public const string DeduplicationInProgress = "wolverine.deduplication.in_progress";

/// <summary>
/// GH-5401. Span tag with how a <c>[WaitForProjection]</c> wait ended: Reached, TimedOut, Paused or Rebuilding
/// </summary>
public const string ProjectionWaitStatus = "wolverine.projection.wait_status";

/// <summary>
/// ActivityEvent marking that a <c>CachingKeyProvider</c> created with <c>serveLastKnownKeyOnRefreshFailure</c>
/// could not refresh an expired encryption key, and served the key's last known bytes instead
/// </summary>
public const string EncryptionKeyLastKnownServed = "wolverine.encryption.key.last_known_served";

/// <summary>
/// Tag on <see cref="EncryptionKeyLastKnownServed"/> with the key-id whose last known bytes were served
/// </summary>
public const string EncryptionKeyId = "wolverine.encryption.key_id";

/// <summary>
/// GH-6054. ActivityEvent on the handler's activity when Wolverine's generated code loaded a Dynamic Consistency
/// Boundary, recording which events the decision was folded over
/// </summary>
public const string DcbBoundaryLoaded = "wolverine.dcb.boundary.loaded";

/// <summary>
/// GH-6054. ActivityEvent on the handler's activity when a Dynamic Consistency Boundary's save was refused with a
/// <c>DcbConcurrencyException</c>: another event inside the boundary was appended after it was loaded
/// </summary>
public const string DcbBoundaryConflict = "wolverine.dcb.boundary.conflict";

/// <summary>
/// GH-6054. The tags a DCB boundary was queried by, as <c>TagType=value</c> pairs joined by commas
/// </summary>
public const string DcbQueryTags = "wolverine.dcb.query.tags";

/// <summary>
/// GH-6054. The event type names a DCB boundary's query narrows to, joined by commas, when it narrows by type
/// </summary>
public const string DcbQueryEventTypes = "wolverine.dcb.query.event_types";

/// <summary>
/// GH-6054. How many events a DCB boundary folded
/// </summary>
public const string DcbBoundaryEventCount = "wolverine.dcb.boundary.event_count";

/// <summary>
/// GH-6054. The sequences of the events a DCB boundary folded, joined by commas, the first
/// <see cref="DcbBoundarySequenceCap" /> of them
/// </summary>
public const string DcbBoundarySequences = "wolverine.dcb.boundary.sequences";

/// <summary>
/// GH-6054. True when <see cref="DcbBoundarySequences" /> holds only the first <see cref="DcbBoundarySequenceCap" />
/// of the folded sequences
/// </summary>
public const string DcbBoundarySequencesTruncated = "wolverine.dcb.boundary.sequences_truncated";

/// <summary>
/// GH-6054. The highest sequence the store had seen when the DCB boundary was loaded (on a conflict: the one the
/// refused save was checked against)
/// </summary>
public const string DcbBoundaryLastSeenSequence = "wolverine.dcb.boundary.last_seen_sequence";

/// <summary>
/// GH-6054. The model type a DCB boundary was folded into
/// </summary>
public const string DcbAggregateType = "wolverine.dcb.aggregate_type";

/// <summary>
/// GH-6054. How many folded sequences <see cref="DcbBoundarySequences" /> carries at most
/// </summary>
public const int DcbBoundarySequenceCap = 100;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Wolverine/Runtime/WolverineTracing.cs#L31-L400' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_open_telemetry_tracing_spans_and_activities' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Opt-in Handler Execution Diagnostics <Badge type="tip" text="5.38" />

The default span surface above covers cluster-level events (listener pause, retries, scheduled redelivery, etc.). Wolverine ships a separate, **opt-in** layer of structured diagnostics aimed primarily at **performance optimization** -- handler latency tuning, spotting queue dwell or backpressure, profiling slow transactional commits, and debugging `await`-graph interleaving inside the handler. Each flag lives on `WolverineOptions.Tracking` and **defaults to `false`**, so apps that don't ask for the surface pay nothing for it.

```csharp
builder.UseWolverine(opts =>
{
    // wolverine.handler.started / wolverine.handler.finished ActivityEvents
    // around the user handler body, plus per-envelope timing tags.
    opts.Tracking.HandlerExecutionDiagnosticsEnabled = true;

    // wolverine.deserialize span around inbound envelope deserialization,
    // tagged with messaging.message_payload_size_bytes.
    opts.Tracking.DeserializationSpanEnabled = true;

    // wolverine.outbox.flushing / wolverine.outbox.published ActivityEvents
    // around the FlushOutgoingMessages call in the generated handler chain,
    // and (when Wolverine.Marten transactional middleware is in play)
    // marten.savechanges.start / marten.savechanges.finished ActivityEvents
    // around the Marten IDocumentSession.SaveChangesAsync call.
    opts.Tracking.OutboxDiagnosticsEnabled = true;

    // RecordCauseAndEffect call after the handler body that reports unique
    // (incoming, outgoing) message-type pairs to IWolverineObserver.
    opts.Tracking.EnableMessageCausationTracking = true;
});
```

Each flag is independent. The runtime checks each flag at code-generation time only -- when a flag is `false`, the corresponding annotations are not emitted into the generated handler at all, so there is **zero per-message runtime cost** for any feature you haven't enabled. That codegen-time gating is the whole point: in tight production hot paths you want a flag that costs literally nothing when it's off, not one guarded by a runtime `if`. The legacy `WolverineOptions.EnableMessageCausationTracking` property was removed in 7.0; use `Tracking.EnableMessageCausationTracking`.

### `HandlerExecutionDiagnosticsEnabled`

When set, two ActivityEvents and two activity tags are emitted around each handler invocation:

| Name | Kind | Meaning |
|---|---|---|
| `wolverine.handler.started` | ActivityEvent | Emitted immediately before the user handler body runs, after every middleware frame has completed. Lets you measure middleware overhead independently. |
| `wolverine.handler.finished` | ActivityEvent | Emitted immediately after the user handler body returns successfully. |
| `wolverine.envelope.transport_lag_ms` | tag (double, milliseconds) | `activity.StartTimeUtc - envelope.SentAt` -- the elapsed time from when the producer stamped the envelope's send timestamp to when the consumer's handler activity started. Skipped for negative values (clock drift). |
| `wolverine.envelope.receive_dwell_ms` | tag (double, milliseconds) | `activity.StartTimeUtc - envelope.ReceivedAt` -- the elapsed time from when the listener stamped the envelope as received (`Envelope.MarkReceived`) to when the handler activity started. Useful for spotting in-process worker-queue backpressure separately from upstream transport latency. Absent for envelopes that didn't traverse a receiver (inline `IMessageBus.InvokeAsync` calls). |

The two ActivityEvents are emitted by the JasperFx `MethodCall.ActivityEventBeforeCall` / `.ActivityEventAfterCall` codegen surface, so they wrap exactly the user handler `MethodCall` -- middleware frames before the handler body stay unmarked. The two timing tags are stamped by an `ApplyExecutionDiagnosticTagsFrame` that's prepended to the generated chain when the flag is set, so all the tag computation happens inline in the generated handler with no runtime branching in `Executor` or `HandlerPipeline`.

### `DeserializationSpanEnabled`

When set, Wolverine starts a `wolverine.deserialize` span (kind = `Internal`) around the inbound envelope deserialization that runs before the handler chain executes. The span carries:

| Tag | Meaning |
|---|---|
| `messaging.message_payload_size_bytes` | The size of the raw envelope `Data` array in bytes. |

The span's status is set to `Error` (with the exception type name as description) when deserialization throws -- useful for separating "transport delivered me garbage" from "my handler blew up" in trace dashboards. The span only starts when the flag is on, so apps that don't enable it see no extra spans.

### `OutboxDiagnosticsEnabled`

When set, Wolverine emits two ActivityEvents around the post-handler call to `IMessageContext.FlushOutgoingMessagesAsync` in the generated handler chain:

| Name | Meaning |
|---|---|
| `wolverine.outbox.flushing` | Emitted immediately before the outbox flush call. |
| `wolverine.outbox.published` | Emitted immediately after the outbox flush call returns successfully. |

This is provider-agnostic -- it fires regardless of which transactional middleware (Marten, EF Core, RDBMS, Polecat, etc.) added the `FlushOutgoingMessages` postprocessor frame. The annotation is emitted via the same JasperFx `MethodCall.ActivityEventBeforeCall` / `.ActivityEventAfterCall` codegen surface as the handler events, so when the flag is off the generated outbox-flush call has no extra emission.

When the chain pulls in **Wolverine.Marten** transactional middleware, `OutboxDiagnosticsEnabled` also brackets the Marten transactional commit:

| Name | Meaning |
|---|---|
| `marten.savechanges.start` | Emitted immediately before `IDocumentSession.SaveChangesAsync(CancellationToken)`. |
| `marten.savechanges.finished` | Emitted immediately after `SaveChangesAsync` returns successfully. |

Useful for separating "the database commit is slow" from "the broker publish is slow" when profiling a transactional handler -- the two pairs of events bracket the two distinct stages.

### `EnableMessageCausationTracking`

When set, Wolverine emits a `RecordCauseAndEffect(context, context.Runtime.Observer)` call into the generated handler **between** the handler body and the postprocessor frames. Each unique `(incoming → outgoing, handler)` triple is reported once to `IWolverineObserver.MessageCausedBy` for downstream topology visualization (CritterWatch enables this flag automatically). Latched on the framework side, so the call itself is cheap on the steady-state path; the codegen-time gate guarantees zero cost for users who don't enable it.

### `Envelope.ReceivedAt`

The `wolverine.envelope.receive_dwell_ms` tag depends on a new `Envelope.ReceivedAt` property that's stamped by `Envelope.MarkReceived` -- the single point all receivers (`BufferedReceiver`, `DurableReceiver`, etc.) call when a message is handed off from a listener to the worker pipeline. The property is `[JsonIgnore]` and only set by Wolverine itself; it stays `null` for envelopes that didn't traverse a receiver (inline `InvokeAsync` calls).

### Sample of the generated handler code

The "zero per-message runtime cost when off" property is easiest to see by inspecting the C# Wolverine actually generates. Take a trivial handler:

```csharp
public record TrackingDiagnosticsMessage(string Text);

public static class TrackingDiagnosticsHandler
{
    public static void Handle(TrackingDiagnosticsMessage message) { /* no-op */ }
}
```

With **all flags off** (the default), the generated `HandleAsync` body is the bare handler invocation -- no diagnostic plumbing is emitted at all:

```csharp
public override Task HandleAsync(MessageContext context, CancellationToken cancellation)
{
    var trackingDiagnosticsMessage = (TrackingDiagnosticsMessage)context.Envelope.Message;

    Activity.Current?.SetTag("message.handler", "TrackingDiagnosticsHandler");
    Activity.Current?.SetTag("handler.type",    "TrackingDiagnosticsHandler");

    TrackingDiagnosticsHandler.Handle(trackingDiagnosticsMessage);

    return Task.CompletedTask;
}
```

With `Tracking.HandlerExecutionDiagnosticsEnabled = true` and `Tracking.EnableMessageCausationTracking = true`, the generated body picks up an `ApplyExecutionDiagnosticTags` call at the top, ActivityEvents bracketing the handler body, and a `RecordCauseAndEffect` call between the handler and the postprocessor frames:

```csharp
public override Task HandleAsync(MessageContext context, CancellationToken cancellation)
{
    var trackingDiagnosticsMessage = (TrackingDiagnosticsMessage)context.Envelope.Message;

    WolverineTracing.ApplyExecutionDiagnosticTags(Activity.Current, context.Envelope);
    Activity.Current?.SetTag("message.handler", "TrackingDiagnosticsHandler");
    Activity.Current?.SetTag("handler.type",    "TrackingDiagnosticsHandler");

    Activity.Current?.AddEvent(new ActivityEvent("wolverine.handler.started"));
    TrackingDiagnosticsHandler.Handle(trackingDiagnosticsMessage);
    Activity.Current?.AddEvent(new ActivityEvent("wolverine.handler.finished"));

    RecordCauseAndEffect(context, context.Runtime.Observer);
    return Task.CompletedTask;
}
```

Compare the two and the design pattern is concrete: each opt-in flag adds a specific line to the generated method; turning it back off removes the line entirely. There's no runtime `if (options.Tracking.X)` check anywhere in the framework hot path -- the chain's `assembleFrames` reads each flag once at codegen time and decides which frames to emit.

If you want to inspect what your own handlers look like, set `WolverineOptions.CodeGeneration.SourceCodeWritingEnabled = true` and dump the generated code (or call `host.Services.GetRequiredService<HandlerGraph>().ChainFor<MyMessage>()!.SourceCode`); the same `tracking_diagnostics_opt_in` test suite in the Wolverine repo writes the generated source to xUnit output for every flag combination, so the contract is regression-tested rather than just illustrated here.

## Exceptions on Spans

When a handler throws, Wolverine marks that attempt's span with the `Error` status and records the standard
OpenTelemetry `exception` event on the same span, with `exception.type`, `exception.message` and
`exception.stacktrace`. Every attempt gets its own event, so a message that is retried and then succeeds still
shows why the earlier attempts failed, and so does a message that is discarded. Each exception is recorded once
per span. Nothing is recorded when no listener is collecting the span.

Exception messages can contain application data, and this sends them to every trace exporter you have
configured. To keep only the exception type name in the span status, turn it off:

```cs
builder.UseWolverine(opts =>
{
    opts.Tracking.RecordExceptionsOnSpans = false;
});
```

The setting also covers the `wolverine.deserialize` span described above.

## Starting a New Trace per Message

By default, the spans a message produces on the receiving side are children of the activity that sent it, so
everything a message causes lands in the sender's trace. When one handler fans out into many messages, that trace
grows with every message it sends, and the work for each message is hard to look at on its own.

Mark an outgoing message to have the receiving side start a new trace instead. The first span Wolverine starts for
that message is the root of a new trace, with a span link back to the activity that sent it, which is how the
OpenTelemetry messaging conventions correlate a producer with its consumers. Spans started later for the same
message, including retries, join the new trace. The correlation id is unchanged, so it still ties the whole flow
together.

```cs
await bus.SendAsync(new ProcessItem(id), new DeliveryOptions { StartsNewLinkedTrace = true });
```

The same flag is available on the envelope, so a metadata rule can set it:

```cs
public class NewTracePerItem : IEnvelopeRule
{
    public void Modify(Envelope envelope)
    {
        if (envelope.Message is ProcessItem)
        {
            envelope.StartsNewLinkedTrace = true;
        }
    }
}

opts.MetadataRules.Add(new NewTracePerItem());
```

The flag travels as the `starts-new-linked-trace` header, so it crosses external transports and the durable inbox
like any other header.

### Choosing the Message Types Once <Badge type="tip" text="7.0" />

Rather than remembering `DeliveryOptions` at every place that sends a message, you can decide once, by message
type, which messages start a new linked trace. The rule applies on every route, local and external, and to
messages cascaded from a handler. Wolverine works out the rules for each message type once, when it builds the
route, so there is no extra cost per message.

Register the message types in `opts.Tracing`, either by a type a message can be cast to, or with a predicate:

<!-- snippet: sample_start_new_linked_trace_for_message_types -->
<a id='snippet-sample_start_new_linked_trace_for_message_types'></a>
```cs
_host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Discovery.DisableConventionalDiscovery().IncludeType<LinkedTraceTriggerHandler>();

        // Every message that can be cast to ILinkedTraceEvent starts a new trace
        // linked to the activity that sent it
        opts.Tracing.StartNewLinkedTraceFor<ILinkedTraceEvent>();

        // Or choose the message types with a predicate
        opts.Tracing.StartNewLinkedTraceFor(type => type.Name.StartsWith("LinkedByPredicate"));
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/new_linked_trace_by_message_type.cs#L118-L131' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_start_new_linked_trace_for_message_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or let the message type opt in by itself with the `[StartsNewLinkedTrace]` attribute:

<!-- snippet: sample_starts_new_linked_trace_attribute -->
<a id='snippet-sample_starts_new_linked_trace_attribute'></a>
```cs
[StartsNewLinkedTrace]
public record LinkedByAttribute(Guid Id, bool OptedOut = false);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/new_linked_trace_by_message_type.cs#L231-L234' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_starts_new_linked_trace_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

or with the `IStartsNewLinkedTrace` marker interface, if you would rather use an interface than an attribute:

<!-- snippet: sample_starts_new_linked_trace_marker_interface -->
<a id='snippet-sample_starts_new_linked_trace_marker_interface'></a>
```cs
public record LinkedByMarker(Guid Id) : IStartsNewLinkedTrace;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/new_linked_trace_by_message_type.cs#L236-L238' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_starts_new_linked_trace_marker_interface' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

An explicit `DeliveryOptions.StartsNewLinkedTrace` on a send always wins. Setting it to `false` keeps one message
in the sender's trace even when its type has a rule:

<!-- snippet: sample_opt_out_of_linked_trace_rule -->
<a id='snippet-sample_opt_out_of_linked_trace_rule'></a>
```cs
// An explicit DeliveryOptions setting wins over the attribute, the marker and opts.Tracing
await bus.SendAsync(new LinkedByAttribute(Guid.NewGuid(), OptedOut: true),
    new DeliveryOptions { StartsNewLinkedTrace = false });
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/new_linked_trace_by_message_type.cs#L255-L259' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_opt_out_of_linked_trace_rule' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Leave `DeliveryOptions.StartsNewLinkedTrace` unset (it is `null` by default) to let the rules decide.

## Handler Type Tagging

Wolverine automatically tags Open Telemetry activity spans with the handler type name during message processing. This provides per-handler tracing visibility in observability backends like Jaeger, Zipkin, or Honeycomb without any additional configuration.

For both message handlers and Wolverine.HTTP endpoints, Wolverine emits the `handler.type` tag containing the full .NET type name of the handler class. For message handlers, the existing `message.handler` tag is also set with the same value for backward compatibility.

These tags are memoized as string literals in Wolverine's generated code, so there is no runtime cost for computing the handler type name on each request.

Example activity tags for a message handler:
```
handler.type = "MyApp.Handlers.OrderPlacedHandler"
message.handler = "MyApp.Handlers.OrderPlacedHandler"
```

A Wolverine.HTTP endpoint also tags the request span with the OpenTelemetry semantic convention tags
`http.route` (the route pattern) and `http.request.method`, so a host without the ASP.NET Core
instrumentation can still tell two endpoints of the same class apart. These are the same names and values
the ASP.NET Core instrumentation sets, so a host that has it sees no difference. Both are string literals in
the generated code as well.

Example activity tags for an HTTP endpoint:
```
handler.type = "MyApp.Endpoints.OrderEndpoint"
http.route = "/orders/{id}/notes"
http.request.method = "POST"
```

## Message Correlation

::: tip
Each individual message transport technology like Rabbit MQ, Azure Service Bus, or Amazon SQS has its own flavor of *Envelope Wrapper*, but Wolverine
uses its own `Envelope` structure internally and maps between its canonical representation and the transport specific envelope wrappers at runtime.
:::

As part of Wolverine's instrumentation, it tracks the causality between messages received and published by Wolverine. It also enables you to correlate Wolverine
activity back to inputs from outside of Wolverine like ASP.Net Core request ids. The key item here is Wolverine's `Envelope` class (see the [Envelope Wrapper](https://www.enterpriseintegrationpatterns.com/patterns/messaging/EnvelopeWrapper.html) pattern discussed in the venerable Enterprise Integration Patterns) that holds messages
the message and all the metadata for the message within Wolverine handling. 

| Property       | Type                | Source                                                           | Description                                                                              |
|----------------|---------------------|------------------------------------------------------------------|------------------------------------------------------------------------------------------|
| Id             | `Guid` (Sequential) | Assigned by Wolverine                                            | Identifies a specific Wolverine message                                                  |
| CorrelationId  | `string`            | See the following discussion                                     | Correlating identifier for the logical workflow or system action across multiple actions |
| ConversationId | `Guid`              | Assigned by Wolverine                                            | Id of the immediate message or workflow that caused this envelope to be sent             |
| SagaId         | `string`            | Assigned by Wolverine                                            | Identifies the current stateful saga that this message refers to, if part of a stateful saga |
| TenantId       | `string`            | Assigned by user on IMessageBus, but transmitted across messages | User defined tenant identifier for multi-tenancy strategies |

Correlation is a little bit complicated. The correlation id is originally owned at the `IMessageBus` or `IMessageContext` level. By default,
the `IMessageBus.CorrelationId` is set to be the [root id of the current System.Diagnostics.Activity](https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.activity.rootid#system-diagnostics-activity-rootid).
That's convenient, because it would hopefully, automatically tie your Wolverine behavior to outside activity like ASP.Net Core HTTP requests. 

If you are publishing messages within the context of a Wolverine handler -- either with `IMessageBus` / `IMessageContext` or through cascading messages -- the correlation id of any outgoing
messages will be the correlation id of the original message that is being currently handled. 

If there is no existing correlation id from either a current activity or a previous message, Wolverine will assign a new correlation id
as a `Guid` value converted to a string.


## Metrics

Wolverine is automatically tracking several performance related metrics through the [System.Diagnostics.Metrics](https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.metrics) types, 
which sets Wolverine users up for being able to export their system’s performance metrics to third party observability tools like Honeycomb or Datadog that support Open Telemetry metrics. The current set of metrics in Wolverine are shown below:

| Metric Name | Metric Type | Unit | Description |
|-------------|-------------|------|-------------|
| wolverine.messages.sent | [Counter](https://opentelemetry.io/docs/reference/specification/metrics/api/#counter) | `Messages` | Number of messages sent |
| wolverine.execution.time | [Histogram](https://opentelemetry.io/docs/reference/specification/metrics/api/#histogram) | `Milliseconds` | Execution time in milliseconds |
| wolverine.messages.succeeded | Counter | `Messages` | Number of messages successfully processed |
| wolverine.dead_letter_queue | Counter | `Messages` | Number of messages moved to dead letter queues |
| wolverine.effective.time | Histogram | `Milliseconds` | Effective time between a message being sent and being completely handled in milliseconds. Right now this works between Wolverine to Wolverine application sending and from NServiceBus applications sending to Wolverine applications through Wolverine’s NServiceBus interoperability. |
| wolverine.execution.failure | Counter | `Messages` | Number of message execution failures. Tagged by `exception.type`, the exception's full type name <Badge type="tip" text="7.1" /> |
| wolverine.messages.received | Counter | `Messages` | Number of messages received from external transports |
| wolverine.inbox.count | [Observable Gauge](https://opentelemetry.io/docs/specs/otel/metrics/api/#asynchronous-gauge) | `Messages` | Current number of persisted incoming (inbox) messages. Tagged by `source` and, when available, `database` |
| wolverine.outbox.count | Observable Gauge | `Messages` | Current number of persisted outgoing (outbox) messages. Tagged by `source` and, when available, `database` |
| wolverine.scheduled.count | Observable Gauge | `Messages` | Current number of persisted scheduled messages. Tagged by `source` and, when available, `database` |
| wolverine.sagas.open <Badge type="tip" text="7.0" /> | Observable Gauge | `Sagas` | Current number of open (stored, not completed) saga instances, per saga type, summed over the tenants counted against the database. Tagged by `source`, `database` and `wolverine.saga.type` only. See [Open Saga Counts](#open-saga-counts) |
| wolverine.actors.loaded <Badge type="tip" text="7.0" /> | Observable Gauge | `Actors` | Actors held in memory on this node. Tagged by `wolverine.actor.alias`, `wolverine.actor.topology` and `source` only. See [Actors: Metrics and Tracing](/guide/durability/actors#metrics-and-tracing) |
| wolverine.actors.activations <Badge type="tip" text="7.0" /> | Counter | `Actors` | Actors brought into memory on this node. Tagged by `wolverine.actor.alias` and `source` only |
| wolverine.actors.passivations <Badge type="tip" text="7.0" /> | Counter | `Actors` | Actors dropped from memory while staying registered. Tagged by `wolverine.actor.alias`, `wolverine.actor.passivation.reason` (`idle`, `requested`, or `limit` <Badge type="tip" text="7.5" />) and `source` only |
| wolverine.actors.completions <Badge type="tip" text="7.0" /> | Counter | `Actors` | Actors that completed, or were stopped. Tagged by `wolverine.actor.alias` and `source` only |
| wolverine.actors.load_failures <Badge type="tip" text="7.0" /> | Counter | `Actors` | Actors that could not be loaded from storage when their slot started. Tagged by `wolverine.actor.alias`, `exception.type` and `source` only |
| wolverine.actors.mailbox.depth <Badge type="tip" text="7.0" /> | Observable Gauge | `Messages` | Messages waiting in the actors' mailboxes of each slot this node owns. Tagged by `wolverine.actor.topology`, `wolverine.actor.slot` and `source` only |
| wolverine.actors.mailbox.wait <Badge type="tip" text="7.0" /> | Histogram | `Milliseconds` | How long a message waited in its actor's mailbox. Tagged by `wolverine.actor.alias` and `source` only |
| wolverine.actors.reminders.fired <Badge type="tip" text="7.0" /> | Counter | `Reminders` | Actor reminders delivered into their actor's mailbox. Tagged by `wolverine.actor.alias`, `wolverine.actor.reminder` and `source` only |
| wolverine.actors.reminders.lateness <Badge type="tip" text="7.0" /> | Histogram | `Milliseconds` | How long after it came due an actor reminder was delivered. Tagged by `wolverine.actor.alias`, `wolverine.actor.reminder` and `source` only |
| wolverine.actors.steps.running <Badge type="tip" text="7.0" /> | Observable Gauge | `Steps` | Long-running actor steps running on this node. Tagged by `wolverine.actor.alias` and `source` only |
| wolverine.actors.steps.ended <Badge type="tip" text="7.0" /> | Counter | `Steps` | Long-running actor steps that ended, by how they ended. Tagged by `wolverine.actor.alias`, `wolverine.actor.step.transition` and `source` only |
| wolverine.deduplication.outcomes | Counter | `Messages` | Number of messages handled by a `[Deduplicated]` handler, by outcome: `claimed` or `duplicate`. Tagged by `wolverine.deduplication.outcome`, `wolverine.message.type`, `wolverine.message.handler` and `source` only. See [Logical Message Deduplication](/guide/durability/idempotency#metrics-and-tracing) |
| wolverine.http.deduplication.outcomes | Counter | `Requests` | Number of requests to a `[Deduplicated]` or `[DeduplicatedWithResponse]` endpoint, by outcome: `claimed`, `replayed`, `mismatched`, `in_progress` or `duplicate`. Tagged by `wolverine.deduplication.outcome`, `http.route`, `http.request.method` and `source` only. See [Idempotency Keys](/guide/http/deduplication#metrics-and-tracing) |
| wolverine.grpc.deduplication.outcomes | Counter | `Calls` <Badge type="tip" text="7.1" /> | Number of calls to a `[Deduplicated]` gRPC method, by outcome: `claimed` or `duplicate`. Tagged by `wolverine.deduplication.outcome`, `rpc.service`, `rpc.method` and `source` only. See [gRPC deduplication](/guide/grpc/deduplication#metrics-and-tracing) |
| wolverine.fault_publish.failures | Counter | `Messages` | Number of automatic `Fault<T>` publishes that failed (logged and swallowed). Tagged by `wolverine.message.type` (the message type alias <Badge type="tip" text="7.1" />) and `exception.type` only |
| wolverine.database.connection.count | Observable Gauge | `Connections` | Connections currently open on a database server. Tagged by `source` and `server` only. See [Connection Budgets](/guide/durability/connection-budgets) |
| wolverine.database.connection.budget | Observable Gauge | `Connections` | Connection budget for a database server, omitted when unknown. Tagged by `source` and `server` only |
| wolverine.agents.unplaced <Badge type="tip" text="7.5" /> | Observable Gauge | `{agent}` | Agents that no node runs, reported by the leader only. Tagged by `source`, `wolverine.agent.scheme` and `wolverine.agent.unplaced_reason` only. See [Capacity-Aware Agent Assignment](/guide/durability/leadership-and-troubleshooting#when-nobody-has-headroom) |
| wolverine.leases.renewed | Counter | `Messages` | Number of broker leases renewed while an envelope waited in a [native ack](/guide/messaging/listeners#native-ack-endpoints) execution lane. Tagged by `message.destination` only |
| wolverine.leases.lost | Counter | `Messages` | Number of broker leases lost on an unsettled envelope. Tagged by `message.destination` and `lease.loss.stage` (`not-started` or `executing`) only |
| wolverine.lease.ceiling_reached | Counter | `Messages` | Number of envelopes that hit the maximum lease extension and stopped being renewed. Tagged by `message.destination` only |
| wolverine.duplicates.suppressed | Counter | `Messages` | Number of duplicate deliveries dropped by the [in-memory idempotency guard](/guide/messaging/listeners#in-memory-idempotency-guard). Tagged by `message.destination` only |
| wolverine.idempotency.early_rotation | Counter | `Rotations` <Badge type="tip" text="7.1" /> | Number of in-memory idempotency guard rotations forced by its `maxTracked` ceiling rather than by the window elapsing. Tagged by `message.destination` only |
| wolverine.recurring.occurrences_skipped | Counter | `Messages` | Number of occurrences of a `SkipWhileRunning()` [recurring schedule](/guide/messaging/recurring) skipped because the previous occurrence was still running. Tagged by `schedule.name` only |
| wolverine.sending.envelopes_dropped | Counter | `Messages` <Badge type="tip" text="7.5" /> | Number of messages a buffered (in memory) endpoint dropped, oldest first, from what it held for retry while its [sending circuit](/guide/messaging/sending-error-handling#sending-circuit-breaker) was open, past the endpoint's `MaximumEnvelopeRetryStorage`. Tagged by `message.destination` and `source` only |

All of these are published on the single `Wolverine` meter. Every tag listed for an observable gauge is on each
measurement the gauge reports, so it reaches an OpenTelemetry exporter as a series attribute. Before 7.0.1 the inbox,
outbox, scheduled and open saga gauges set `source` and `database` on the instrument instead, where the OpenTelemetry
exporters drop them ([#6451](https://github.com/JasperFx/wolverine/issues/6451)). `WolverineFx.AI` publishes its token counters on a separate `Wolverine.AI` meter; see [LLM Callouts: Observability](/guide/ai#observability). <!-- Jeremy to review -->

::: tip System traffic is not counted <Badge type="tip" text="6.25" />
Wolverine's own internal traffic -- node agent commands on the control queues, acknowledgements, and
CritterWatch monitoring messages -- is excluded from all of the message-level instruments above, as is any
endpoint marked with the `System` role or with `TelemetryEnabled = false`. An idle application therefore
reports zero message volume even when Wolverine's node coordination or CritterWatch monitoring is busy
underneath. Before 6.25 this internal chatter was counted, which could show up as a steady, phantom
message rate (~150/minute was reported) on an otherwise quiet system.
:::

### Standard Metrics Tags

Wolverine's message-level instruments above are tagged with these dimensions so you can slice the series in your
observability tooling (the rows above that say "only" list their complete tag set instead):

| Tag                   | Description                                                                            |
|-----------------------|----------------------------------------------------------------------------------------|
| `wolverine.message.type` | The message type name (`message.type` before 7.0, see the [migration guide](/guide/migration#opentelemetry-meter-and-metric-names-breaking)) |
| `message.destination` | The endpoint URI the message was sent to / received at (when known)                    |
| `tenant.id`           | The tenant id (when the message is tenant-scoped)                                       |
| `source`              | The Wolverine `ServiceName` of the application emitting the metric                      |
| `schedule.name`       | The `opts.Schedules` recurring schedule that published the occurrence (occurrences only) |

<!-- Jeremy to review -->
When an [actor](/guide/durability/actors) handles the message, `wolverine.execution.time`, `wolverine.messages.succeeded`,
`wolverine.execution.failure` and `wolverine.dead_letter_queue` also carry `wolverine.actor.alias` <Badge type="tip" text="7.0" />,
so latency and failures can be read per actor type and message type. The actor's own id is never a metric tag; it's on
the handling span as `wolverine.actor.id`. The actor runtime's own instruments are listed in the
[actors guide](/guide/durability/actors#metrics-and-tracing).

The `wolverine.execution.failure` instrument additionally carries an `exception.type` tag. Since 7.1 it's the
exception's full type name (`System.InvalidOperationException`), following OpenTelemetry's `exception.type`
convention and matching the other instruments that carry it; 7.0 and earlier used the short name. You can attach your
own per-message tags with [`Envelope.SetMetricsTag`](#additional-metrics-tags).

::: tip The `schedule.name` tag <Badge type="tip" text="6.38" />
Occurrences published by a [recurring schedule](/guide/messaging/recurring) carry their schedule's name, so the
success, failure and effective-time series can be sliced per cron job -- `sum by (schedule.name, ...)` answers
"which schedule is failing" without a separate instrument. It is read from the envelope header rather than set
locally, so the attribution survives the hop to whichever node actually handles the occurrence.

The occurrence *instant* is deliberately **not** a metrics tag -- it takes a distinct value on every firing,
which would make the series unbounded in cardinality. It rides the trace instead, as
`wolverine.schedule.occurrence`.
:::

::: tip The `source` tag <Badge type="tip" text="6.14.1" />
Before 6.14.1 the `source` (service-name) tag was only present on `wolverine.messages.sent` and
`wolverine.messages.received`. As of **6.14.1** it is added to **every** message-level instrument, so a shared metrics backend
that scrapes many services can slice each series per service -- `{source="my-service"}` /
`sum by (source, ...)` works uniformly across all Wolverine metrics.
:::

### Tagging ASP.NET Core's HTTP Metrics with the Service Name <Badge type="tip" text="7.0" />

ASP.NET Core's own `http.server.request.duration` histogram (meter `Microsoft.AspNetCore.Hosting`) is tagged with
`http.route`, `http.request.method` and `http.response.status_code`, but nothing that says which service served
the request. With Wolverine.Http you can opt in to adding the same `source` tag Wolverine's own instruments carry:

<!-- snippet: sample_tag_http_metrics_with_service_name -->
<a id='snippet-sample_tag_http_metrics_with_service_name'></a>
```cs
// Tag ASP.NET Core's http.server.request.duration with source = the Wolverine service name
builder.Services.TagHttpMetricsWithServiceName();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/tagging_http_metrics_with_the_service_name_6056.cs#L31-L36' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_tag_http_metrics_with_service_name' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

That covers every endpoint in the application, Wolverine.Http endpoints, Minimal API, MVC controllers and gRPC
alike, so the HTTP series can be queried the same way as Wolverine's, e.g.
`http_server_request_duration_seconds_count{source="TripService"}`. You still export the hosting meter yourself
with `AddMeter("Microsoft.AspNetCore.Hosting")` or `AddAspNetCoreInstrumentation()`. This is opt-in because a new
tag splits every existing series.

### Histogram Buckets <Badge type="tip" text="6.14.1" />

The `wolverine.execution.time` and `wolverine.effective.time` histograms record millisecond latencies, but the
default OpenTelemetry histogram buckets are tuned for seconds -- so quantile baselines computed from a
time-series database (Prometheus / VictoriaMetrics) over those instruments are coarse. Wolverine therefore
applies a millisecond-oriented set of explicit bucket boundaries (as instrument
[advice](https://opentelemetry.io/docs/specs/otel/metrics/api/#instrument-advisory-parameters)) by default. You
can override them, or opt back into the SDK defaults:

```csharp
builder.UseWolverine(opts =>
{
    // Supply your own ascending bucket boundaries, in milliseconds
    opts.Metrics.HistogramBucketBoundaries = new double[] { 5, 25, 100, 500, 2000, 10000 };

    // ...or fall back to the OpenTelemetry SDK / exporter defaults
    opts.Metrics.HistogramBucketBoundaries = null;
});
```

An explicit OpenTelemetry `View` for these instruments still overrides this advice when configured.

As a sample set up for publishing metrics, here's a proof of concept built with Honeycomb as the metrics collector:

```csharp
var host = Host.CreateDefaultBuilder(args)
    .UseWolverine((context, opts) =>
    {
        opts.ServiceName = "Metrics";
 
        // Open Telemetry *should* cover this anyway, but
        // if you want Wolverine to log a message for *beginning*
        // to execute a message, try this
        opts.Policies.LogMessageStarting(LogLevel.Debug);
         
        // For both Open Telemetry span tracing and the "log message starting..."
        // option above, add the AccountId as a tag for any command that implements
        // the IAccountCommand interface
        opts.Policies.ForMessagesOfType<IAccountCommand>().Audit(x => x.AccountId);
         
        // Setting up metrics and Open Telemetry activity tracing
        // to Honeycomb
        var honeycombOptions = context.Configuration.GetHoneycombOptions();
        honeycombOptions.MetricsDataset = "Wolverine:Metrics";
         
        opts.Services.AddOpenTelemetry()
            // enable metrics
            .WithMetrics(x =>
            {
                // Export metrics to Honeycomb
                x.AddHoneycomb(honeycombOptions);
            })
             
            // enable Otel span tracing
            .WithTracing(x =>
            {
                x.AddHoneycomb(honeycombOptions);
                x.AddSource("Wolverine");
            });
 
    })
    .UseResourceSetupOnStartup()
    .Build();
 
await host.RunAsync();
```

### Additional Metrics Tags

You can add additional tags to the performance metrics per message type for system specific correlation in tooling like Datadog, Grafana, or Honeycomb. From
an example use case that I personally work with, let's say that our system handles multiple message types that all refer to a specific client entity we're going
to call "Organization Code." For the sake of performance correlation and troubleshooting later, we would like to have an idea about how the system performance
varies between organizations. To do that, we will be adding the "Organization Code" as a tag to the performance metrics.

First, let's start by using a common interface called `IOrganizationRelated` interface that just provides a common way
of exposing the `OrganizationCode` for these message types handled by Wolverine. Next, the mechanism to adding the "Organization Code" to the metrics is to use the `Envelope.SetMetricsTag()` method
to tag the current message being processed. Going back to the `IOrganizationRelated` marker interface, we can add some middleware that acts on
`IOrganizationRelated` messages to add the metrics tag as shown below:

<!-- snippet: sample_organization_tagging_middleware -->
<a id='snippet-sample_organization_tagging_middleware'></a>
```cs
// Common interface on message types within our system
public interface IOrganizationRelated
{
    string OrganizationCode { get; }
}

// Middleware just to add a metrics tag for the organization code
public static class OrganizationTaggingMiddleware
{
    public static void Before(IOrganizationRelated command, Envelope envelope)
    {
        envelope.SetMetricsTag("org.code", command.OrganizationCode);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MetricsSamples.cs#L41-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_organization_tagging_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Finally, we'll add the new middleware to all message handlers where the message implements the `IOrganizationRelated` interface like so:

<!-- snippet: sample_using_organization_tagging_middleware -->
<a id='snippet-sample_using_organization_tagging_middleware'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Add this middleware to all handlers where the message can be cast to
        // IOrganizationRelated
        opts.Policies.ForMessagesOfType<IOrganizationRelated>().AddMiddleware(typeof(OrganizationTaggingMiddleware));
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MetricsSamples.cs#L10-L19' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_organization_tagging_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Tenant Id Tagging

<!-- snippet: sample_tenant_id_tagging -->
<a id='snippet-sample_tenant_id_tagging'></a>
```cs
public static async Task publish_operation(IMessageBus bus, string tenantId, string name)
{
    // All outgoing messages or executed messages from this
    // IMessageBus object will be tagged with the tenant id
    bus.TenantId = tenantId;
    await bus.PublishAsync(new SomeMessage(name));
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MetricsSamples.cs#L29-L38' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_tenant_id_tagging' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Queue Depth Gauge Tags <Badge type="tip" text="6.14.1" />

The inbox / outbox / scheduled queue-depth gauges (`wolverine.inbox.count`, `wolverine.outbox.count`,
`wolverine.scheduled.count`) are tagged so you can slice persisted message depth from a shared metrics backend:

| Tag        | Description                                                                                          |
|------------|------------------------------------------------------------------------------------------------------|
| `source`   | The Wolverine `ServiceName` of the application emitting the metric                                    |
| `database` | The name of the message database, when supplied by the store. RavenDB and Cosmos DB supply it from 7.3 <Badge type="tip" text="7.3" /> |

::: tip
Before **6.14.1**, the multi-database build emitted one gauge *per database* by appending the database name to the
instrument **name** (`wolverine-inbox-count.<database>`, as it was then spelled). That made the depth impossible to group across databases
in a TSDB. The database is now a `database` **tag** on the canonical `wolverine.inbox.count` instrument instead, so
`sum by (database) (wolverine_inbox_count)` works as expected. Update any dashboards that referenced the old
per-database instrument names.
:::

### Open Saga Counts <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->

The same durability metrics sweep that reads the inbox, outbox and scheduled counts also counts the open instances of
every saga type: the sagas that are stored and not yet completed. They are published two ways:

* The `wolverine.sagas.open` observable gauge (unit `Sagas`), one series per saga type, tagged by `source`, `database`
  (when the database has a name, as on the queue-depth gauges above) and `wolverine.saga.type`, the saga state type's
  full name. All three tags are bounded by your configuration. The tenant is **not** a tag; the counts of every tenant
  kept in a database are summed into that database's series.
* `IWolverineObserver.SagaCounts(Uri storeUri, IReadOnlyList<SagaCount> counts)`, a sibling of `PersistedCounts` for the
  same database. Each `SagaCount(string SagaType, string? TenantId, long Count)` carries the tenant, with `null` for the
  default tenant, so a monitoring tool listening to the observer (CritterWatch does) gets the counts per tenant by push,
  without a metrics backend.

Which node counts, and against which database, follows the envelope counts exactly:

* The node that owns a message database's durability agent counts against that database, so a cluster counts each
  database once, and the counts are read from storage, so they are right after a restart.
* The **main** message database carries the default tenant's counts for every saga storage in the application:
  lightweight saga tables, Marten, Polecat, Fisher, EF Core, RavenDB, CosmosDB and an ancillary store's sagas alike. The
  count is the saga storage's own, wherever it keeps the sagas; the `database` tag says which durability agent counted.
* The main message database also carries each tenant a saga storage keeps apart without a message database of its
  own, counted tenant by tenant: conjoined tenants on Marten, Polecat and a single Fisher file (read from the saga
  document table's tenant column, which is looked up and never created), and each tenant of Fisher's tenant files.
* Under database-per-tenant message storage, each **tenant database** carries the counts of the tenants kept in it,
  read from that tenant's own saga storage (the tenant's database, a Marten session for the tenant, or the `DbContext`
  Wolverine builds for the tenant).
* An ancillary store's own database carries none.

An exact count over a large saga table every few seconds may cost more than you want, so saga counts run on their own,
longer period:

```cs
opts.Durability.SagaCountPeriod = 5.Minutes();   // default: 1 minute
opts.Durability.SagaCountsEnabled = false;       // default: true; turns the saga counts off entirely
```

Saga counts ride the durability metrics sweep, so they also stop when `DurabilityMetricsEnabled` is false, and an
application with no message persistence (and so no durability agent) publishes none. A saga type its storage cannot
count (an event-sourced saga kept `Live`, or a CosmosDB saga sharing the container with other saga types) is left out
rather than reported as zero. Counting is a read and never creates a saga's table, collection or index: a saga type
whose storage does not exist yet (never started, or not migrated) is reported as zero open sagas, without an error in
the log. See [Counting Open Sagas](/guide/durability/sagas#counting-open-sagas) for the call
behind it.

